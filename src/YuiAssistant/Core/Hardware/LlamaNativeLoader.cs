using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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

    /// <summary>
    /// P0.1: есть ли на диске файлы выбранного бэкенда — требования ПО БЭКЕНДУ
    /// (<see cref="LlamaBackendLayout"/>), а не «ggml-cpu для всех». Прежняя проверка
    /// требовала ggml-cpu*.dll и cudart/cublas, которых в GPU-пакетах 0.30.0 нет,
    /// поэтому HasBackendFiles(Vulkan/Cuda12) всегда возвращал false → всегда CPU.
    /// Файловый фильтр — лишь быстрый отсев; истина — пробная загрузка (TryProbeBackend).
    /// </summary>
    public static bool HasBackendFiles(AiBackend backend)
    {
        foreach (var dir in GetCandidateDirectories(backend))
        {
            if (LlamaBackendLayout.IsSatisfied(dir, backend, out _))
                return true;
        }

        return false;
    }

    /// <summary>P0.1: каталоги-кандидаты бэкенда (диагностика/тесты).</summary>
    public static IEnumerable<string> GetBackendCandidateDirectories(AiBackend backend) =>
        GetCandidateDirectories(backend);

    /// <summary>
    /// P0.1: диагностика вместо голого «не найдены» — листинг каталогов-кандидатов и
    /// конкретный отсутствующий файл. Экономит часы отладки на машинах пользователей.
    /// </summary>
    public static string DescribeBackendFiles(AiBackend backend)
    {
        var parts = new List<string>();
        foreach (var dir in GetCandidateDirectories(backend))
        {
            LlamaBackendLayout.IsSatisfied(dir, backend, out var missing);
            parts.Add($"{LlamaBackendLayout.Describe(dir)}; не хватает: {missing ?? "—"}");
        }
        return string.Join(" | ", parts);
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
                _logger?.LogWarning(
                    "Бэкенд {Backend}: нативные файлы не найдены. Требуется: {Required}. Фактически: {Layout}. " +
                    "Выполните dotnet restore и пересоберите с LlamaGpuBackends, включающим этот бэкенд (PLAN.md п.5).",
                    backend,
                    string.Join(", ", LlamaBackendLayout.RequiredFiles(backend).Concat(LlamaBackendLayout.RequiredPatterns(backend))),
                    DescribeBackendFiles(backend));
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
        // P0.1: состав и порядок зависимостей — по бэкенду (LlamaBackendLayout.PreloadOrder):
        // ggml-base → ggml → (ggml-cpu только для Cpu) → ggml-vulkan|ggml-cuda → llama.
        // Отсутствующий файл молча пропускаем: для GPU-наборов 0.30.0 это норма
        // (CPU вкомпилирован в ggml.dll, CUDA-рантайм слинкован статически).
        var deps = LlamaBackendLayout.PreloadOrder(ActiveBackend).ToList();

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

        // Основной каталог — раскладка target'а CopyLlamaNativeLibraries (csproj).
        // PLAN.md п.5: если копирование не сработало (restore не выполнялся,
        // LlamaGpuBackends урезан), пробуем RID-раскладку вывода и NuGet-кэш пакета.
        // CPU-набор в корне вывода для GPU-запроса НЕ используется — честный фолбэк.
        switch (backend)
        {
            case AiBackend.Cuda12:
                yield return Path.Combine(baseDir, "cuda12");
                foreach (var dir in BackendFallbackDirectories("llamasharp.backend.cuda12.windows", "cuda12"))
                    yield return dir;
                break;
            case AiBackend.Vulkan:
                yield return Path.Combine(baseDir, "vulkan");
                foreach (var dir in BackendFallbackDirectories("llamasharp.backend.vulkan.windows", "vulkan"))
                    yield return dir;
                break;
            default:
                yield return baseDir;
                break;
        }
    }

    /// <summary>Запасные каталоги GPU-бэкенда: RID-раскладка вывода и NuGet-кэш (PLAN.md п.5).</summary>
    private static IEnumerable<string> BackendFallbackDirectories(string packageName, string subDir)
    {
        yield return Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native");

        var packagesRoot = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        if (string.IsNullOrWhiteSpace(packagesRoot))
            packagesRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");

        var packageRoot = Path.Combine(packagesRoot, packageName);
        if (!Directory.Exists(packageRoot)) yield break;

        foreach (var versionDir in Directory.EnumerateDirectories(packageRoot)
                     .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
        {
            yield return Path.Combine(versionDir, "LLamaSharpRuntimes", "win-x64", "native", subDir);
            yield return Path.Combine(versionDir, "runtimes", "win-x64", "native");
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
