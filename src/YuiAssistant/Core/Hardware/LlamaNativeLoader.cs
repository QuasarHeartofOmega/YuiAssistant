using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using YuiAssistant.Models;

namespace YuiAssistant.Core.Hardware;

/// <summary>
/// Загрузчик нативных библиотек llama.cpp (порт LlamaNativeLoader из AITradingSystem, упрощённый).
/// Раскладка каталогов (создаётся target'ом CopyLlamaNativeLibraries в .csproj):
///   {BaseDir}\          — CPU (avx2/avx512/avx/noavx)
///   {BaseDir}\cuda12\   — NVIDIA CUDA 12
///   {BaseDir}\vulkan\   — AMD/Intel/NVIDIA через Vulkan
///
/// Регистрирует DllImportResolver для сборки LLamaSharp ДО первого обращения к её API
/// (иначе статический конструктор NativeApi закэширует неудачный поиск на весь процесс).
/// Пробная загрузка (TryProbeBackend) выполняется через NativeLibrary, без P/Invoke LLamaSharp,
/// поэтому откат CUDA → Vulkan → CPU возможен, пока модель ещё не загружалась.
/// </summary>
public static class LlamaNativeLoader
{
    private static readonly object Sync = new();
    private static readonly Dictionary<string, IntPtr> LoadedHandles = new(StringComparer.OrdinalIgnoreCase);
    private static ILogger? _logger;
    private static bool _resolverRegistered;
    private static bool _marshalerResolved;

    /// <summary>Бэкенд, выбранный для загрузки (меняется только до первого P/Invoke LLamaSharp).</summary>
    public static AiBackend ActiveBackend { get; private set; } = AiBackend.Cpu;

    /// <summary>Каталог фактической загрузки нативных библиотек (null, если ничего ещё не загружено).</summary>
    public static string? LoadedFromDirectory { get; private set; }

    /// <summary>Регистрирует DllImportResolver для сборки LLamaSharp. Идемпотентно и потокобезопасно.</summary>
    public static void Initialize(ILogger? logger = null)
    {
        lock (Sync)
        {
            if (logger != null) _logger = logger;
            if (_resolverRegistered) return;

            try
            {
                var assembly = FindLlamaSharpAssembly();
                NativeLibrary.SetDllImportResolver(assembly, ImportResolver);
                _resolverRegistered = true;
                _logger?.LogDebug("DllImportResolver для LLamaSharp зарегистрирован");
            }
            catch (InvalidOperationException ex)
            {
                _resolverRegistered = true;
                _logger?.LogDebug(ex, "DllImportResolver для LLamaSharp уже зарегистрирован");
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Не удалось зарегистрировать DllImportResolver для LLamaSharp");
            }
        }
    }

    /// <summary>Есть ли на диске файлы выбранного бэкенда.</summary>
    public static bool HasBackendFiles(AiBackend backend)
    {
        foreach (var dir in GetCandidateDirectories(backend))
        {
            if (!Directory.Exists(dir)) continue;
            if (!File.Exists(Path.Combine(dir, "llama.dll"))) continue;
            if (!Directory.EnumerateFiles(dir, "ggml-cpu*.dll").Any()) continue;

            if (backend == AiBackend.Cuda12 &&
                (!File.Exists(Path.Combine(dir, "cudart64_12.dll")) ||
                 !File.Exists(Path.Combine(dir, "cublas64_12.dll"))))
                continue;

            if (backend == AiBackend.Vulkan &&
                !File.Exists(Path.Combine(dir, "ggml-vulkan.dll")))
                continue;

            if (backend == AiBackend.Cuda12 &&
                !File.Exists(Path.Combine(dir, "ggml-cuda.dll")))
                continue;

            return true;
        }

        return false;
    }

    /// <summary>
    /// Пробная загрузка нативных библиотек бэкенда БЕЗ обращения к API LLamaSharp.
    /// true = llama.dll загрузилась (драйверы/зависимости на месте).
    /// </summary>
    public static bool TryProbeBackend(AiBackend backend, ILogger? logger = null)
    {
        lock (Sync)
        {
            if (logger != null) _logger = logger;

            if (_marshalerResolved && backend != ActiveBackend)
            {
                _logger?.LogWarning(
                    "Смена бэкенда невозможна: LLamaSharp уже закэшировал нативные указатели ({Backend})", ActiveBackend);
                return false;
            }

            // Смена кандидата до первого P/Invoke: освобождаем пробные хэндлы прежнего набора,
            // иначе Windows вернёт уже загруженный модуль с тем же именем из чужого каталога.
            if (!_marshalerResolved && LoadedHandles.Count > 0 && backend != ActiveBackend)
                FreeLoadedHandlesUnsafe();

            ActiveBackend = backend;

            if (!HasBackendFiles(backend))
            {
                _logger?.LogWarning("Бэкенд {Backend}: нативные файлы не найдены на диске", backend);
                return false;
            }

            var handle = ResolveCore("llama");
            if (handle != IntPtr.Zero)
            {
                _logger?.LogInformation("Бэкенд {Backend} прошёл пробную загрузку ({Dir})", backend, LoadedFromDirectory);
                return true;
            }

            _logger?.LogWarning(
                "Бэкенд {Backend} не загрузился (драйвер GPU/рантайм/зависимости/VC++ Redistributable)", backend);

            // Проба не удалась — освобождаем частично загруженный набор (безопасно до первого P/Invoke).
            if (!_marshalerResolved)
                FreeLoadedHandlesUnsafe();
            return false;
        }
    }

    /// <summary>Освобождение пробных хэндлов. ТОЛЬКО до первого P/Invoke LLamaSharp и под Sync.</summary>
    private static void FreeLoadedHandlesUnsafe()
    {
        foreach (var handle in LoadedHandles.Values)
        {
            try { NativeLibrary.Free(handle); } catch { /* деградируем молча */ }
        }
        LoadedHandles.Clear();
        LoadedFromDirectory = null;
        GgmlNative.ResetLogCapture();
    }

    /// <summary>
    /// Адрес экспорта из уже загруженной нативной библиотеки ("llama", "ggml", "ggml-base").
    /// Используется GgmlNative. Не бросает исключений.
    /// </summary>
    public static bool TryGetExport(string library, string export, out IntPtr ptr)
    {
        ptr = IntPtr.Zero;
        var baseName = NormalizeLibraryName(library);
        if (baseName == null) return false;

        lock (Sync)
        {
            try
            {
                if (!LoadedHandles.TryGetValue(baseName, out var handle) || handle == IntPtr.Zero)
                {
                    handle = ResolveCore(baseName);
                    if (handle == IntPtr.Zero) return false;
                }

                return NativeLibrary.TryGetExport(handle, export, out ptr);
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "TryGetExport({Lib}, {Export}) не удался", baseName, export);
                return false;
            }
        }
    }

    /// <summary>Короткая сводка для логов.</summary>
    public static string GetDiagnostics() =>
        $"backend={ActiveBackend}, loadedFrom={LoadedFromDirectory ?? "ещё не загружена"}, marshalerUsed={_marshalerResolved}";

    // ------------------------------------------------------------------
    // Внутреннее
    // ------------------------------------------------------------------

    private static Assembly FindLlamaSharpAssembly()
    {
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (string.Equals(asm.GetName().Name, "LLamaSharp", StringComparison.OrdinalIgnoreCase))
                return asm;
        }

        return Assembly.Load(new AssemblyName("LLamaSharp"));
    }

    /// <summary>
    /// Вход для DllImportResolver LLamaSharp. Успешный резолв здесь означает, что маршаллер
    /// закэширует указатели — после этого смена бэкенда запрещена.
    /// </summary>
    private static IntPtr ImportResolver(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        var handle = ResolveCore(libraryName);
        if (handle != IntPtr.Zero)
            _marshalerResolved = true;
        return handle;
    }

    private static IntPtr ResolveCore(string libraryName)
    {
        var baseName = NormalizeLibraryName(libraryName);
        if (baseName == null)
            return IntPtr.Zero;

        lock (Sync)
        {
            if (LoadedHandles.TryGetValue(baseName, out var cached) && cached != IntPtr.Zero)
                return cached;

            var fileName = baseName + ".dll";

            foreach (var dir in GetCandidateDirectories(ActiveBackend))
            {
                var fullPath = Path.Combine(dir, fileName);
                if (!File.Exists(fullPath))
                    continue;

                if (baseName == "llama")
                    PreloadDependencies(dir);

                if (NativeLibrary.TryLoad(fullPath, out var handle) && handle != IntPtr.Zero)
                {
                    LoadedHandles[baseName] = handle;
                    LoadedFromDirectory = dir;
                    _logger?.LogInformation("Нативная библиотека {Name} загружена из {Path}", baseName, fullPath);
                    return handle;
                }

                _logger?.LogWarning(
                    "Не удалось загрузить {Path}. Частые причины: нет Microsoft Visual C++ Redistributable x64, " +
                    "нет драйвера GPU/CUDA-рантайма, либо сборка не под этот CPU.", fullPath);
            }

            return IntPtr.Zero;
        }
    }

    private static void PreloadDependencies(string directory)
    {
        // Порядок важен: ggml-base <- ggml <- ggml-cpu <- backend <- llama.
        var deps = new List<string> { "ggml-base", "ggml", "ggml-cpu" };

        switch (ActiveBackend)
        {
            case AiBackend.Cuda12:
                deps.AddRange(new[] { "cudart64_12", "cublasLt64_12", "cublas64_12", "ggml-cuda" });
                break;
            case AiBackend.Vulkan:
                deps.Add("ggml-vulkan");
                break;
        }

        foreach (var dep in deps)
        {
            if (LoadedHandles.ContainsKey(dep))
                continue;

            // ggml-cpu может иметь суффиксы набора инструкций (ggml-cpu-haswell.dll и т.п.).
            var candidates = Directory.Exists(directory)
                ? Directory.EnumerateFiles(directory, dep + "*.dll").ToList()
                : new List<string>();
            var exact = Path.Combine(directory, dep + ".dll");
            if (File.Exists(exact))
            {
                candidates.Remove(exact);
                candidates.Insert(0, exact);
            }

            foreach (var path in candidates)
            {
                if (NativeLibrary.TryLoad(path, out var handle) && handle != IntPtr.Zero)
                {
                    LoadedHandles[dep] = handle;
                    _logger?.LogDebug("Предзагружена зависимость {Dep} из {Path}", dep, path);
                    break;
                }
            }
        }
    }

    private static IEnumerable<string> GetCandidateDirectories(AiBackend backend)
    {
        var baseDir = AppContext.BaseDirectory;

        // Строго: GPU-бэкенд ищется только в своём каталоге, CPU — в корне вывода.
        // Никакого «тихого» переезда GPU-запроса на CPU-набор.
        switch (backend)
        {
            case AiBackend.Cuda12:
                yield return Path.Combine(baseDir, "cuda12");
                break;
            case AiBackend.Vulkan:
                yield return Path.Combine(baseDir, "vulkan");
                break;
            default:
                yield return baseDir;
                break;
        }
    }

    private static string? NormalizeLibraryName(string libraryName)
    {
        // LLamaSharp импортирует "llama"; возможны варианты "libllama", "llama.dll",
        // а также ggml/ggml-base для прямых вызовов.
        var name = Path.GetFileNameWithoutExtension(libraryName).ToLowerInvariant();
        if (name.StartsWith("lib")) name = name[3..];

        return name switch
        {
            "llama" => "llama",
            "ggml" => "ggml",
            "ggml-base" => "ggml-base",
            "ggml-cpu" => "ggml-cpu",
            "ggml-cuda" => "ggml-cuda",
            "ggml-vulkan" => "ggml-vulkan",
            _ => null
        };
    }
}
r;
    }

    private static string? NormalizeLibraryName(string libraryName)
    {
        // LLamaSharp импортирует "llama"; возможны варианты "libllama", "llama.dll",
        // а также ggml/ggml-base для прямых вызовов.
        var name = Path.GetFileNameWithoutExtension(libraryName).ToLowerInvariant();
        if (name.StartsWith("lib")) name = name[3..];

        return name switch
        {
            "llama" => "llama",
            "ggml" => "ggml",
            "ggml-base" => "ggml-base",
            "ggml-cpu" => "ggml-cpu",
            "ggml-cuda" => "ggml-cuda",
            "ggml-vulkan" => "ggml-vulkan",
            _ => null
        };
    }
}
