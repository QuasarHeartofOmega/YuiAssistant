using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace YuiAssistant.Core.Hardware;

/// <summary>Реальное устройство, перечисленное изнутри llama.cpp (ggml_backend_dev_*).</summary>
public sealed class NativeDeviceInfo
{
    public string Name { get; init; } = string.Empty;
    public string Backend { get; init; } = string.Empty;
    public long VramTotalMb { get; init; }
    public long VramFreeMb { get; init; }

    public override string ToString() =>
        $"{Name} [{Backend}] VRAM {VramFreeMb}/{VramTotalMb} MB";
}

/// <summary>
/// Безопасные P/Invoke-обёртки поверх уже загруженного llama.dll/ggml.dll
/// (порт GgmlNative из AITradingSystem): перехват нативного лога (llama_log_set),
/// явная регистрация backend-DLL, перечисление устройств и VRAM.
/// Все вызовы деградируют без краша, если экспорт отсутствует в конкретной сборке.
/// Вызывать ПОСЛЕ загрузки нативных библиотек (LlamaNativeLoader.TryProbeBackend).
/// </summary>
public static class GgmlNative
{
    private static readonly object Sync = new();
    private static ILogger? _logger;

    // Делегат хранится в статическом поле, чтобы его не собрал GC, пока native держит указатель.
    private static LlamaLogCallback? _logCallback;
    private static bool _logCaptureInstalled;

    // P1.4 п.5: после первой загрузки нативный лог фильтруется до WARNING (KV-дамп спам).
    private static bool _firstLoadCompleted;
    /// <summary>Разрешить фильтрацию нативного лога после первой загрузки (конфиг Hardware:SuppressNativeLogAfterLoad).</summary>
    public static bool SuppressVerboseAfterLoad { get; set; } = true;
    /// <summary>Отметить первую успешную загрузку модели — включить фильтрацию нативного спама.</summary>
    public static void MarkFirstLoadCompleted() => _firstLoadCompleted = true;

    /// <summary>
    /// P1.4 п.5: решение о логировании нативной строки. ggml levels: 0=NONE,1=INFO,2=WARN,3=ERROR,4=DEBUG,5=CONT.
    /// После первой загрузки (если SuppressVerboseAfterLoad) — только WARN/ERROR; NONE не логируется никогда.
    /// </summary>
    public static bool ShouldLogNative(int level, bool suppressVerbose, bool firstLoadCompleted)
    {
        if (level == 0) return false;
        if (suppressVerbose && firstLoadCompleted)
            return level == 2 || level == 3;
        return true;
    }

    // ---- Статистика, распарсенная из нативного лога ----
    private static int? _offloadedLayers;
    private static int? _totalLayers;
    private static bool _cpuFallbackDetected;
    private static bool _outOfMemoryDetected;

    private static readonly Regex OffloadRegex =
        new(@"offloaded\s+(\d+)/(\d+)\s+layers to GPU", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Фактический оффлоад из нативного лога (null, если строки не было).</summary>
    public static int? OffloadedLayers { get { lock (Sync) return _offloadedLayers; } }

    /// <summary>Всего слоёв модели по нативному логу.</summary>
    public static int? TotalLayers { get { lock (Sync) return _totalLayers; } }

    /// <summary>Нативный лог сообщил «using CPU instead».</summary>
    public static bool CpuFallbackDetected { get { lock (Sync) return _cpuFallbackDetected; } }

    /// <summary>Нативный лог сообщил об OOM (CUDA/Vulkan/буферы).</summary>
    public static bool OutOfMemoryDetected { get { lock (Sync) return _outOfMemoryDetected; } }

    /// <summary>Сброс статистики перед каждой загрузкой модели.</summary>
    public static void ResetLoadStats()
    {
        lock (Sync)
        {
            _offloadedLayers = null;
            _totalLayers = null;
            _cpuFallbackDetected = false;
            _outOfMemoryDetected = false;
        }
    }

    /// <summary>Короткая сводка для логов: «offload 28/29».</summary>
    public static string StatsSummary()
    {
        lock (Sync)
        {
            var parts = new List<string>();
            if (_offloadedLayers.HasValue && _totalLayers.HasValue)
                parts.Add($"offload {_offloadedLayers}/{_totalLayers}");
            if (_cpuFallbackDetected) parts.Add("CPU fallback!");
            if (_outOfMemoryDetected) parts.Add("OOM!");
            return parts.Count > 0 ? string.Join(", ", parts) : "нативных данных пока нет";
        }
    }

    /// <summary>
    /// Перехватывает нативный лог llama.cpp через llama_log_set и маршрутизирует в ILogger.
    /// Идемпотентно. Возвращает false, если экспорт не найден (деградация без краша).
    /// </summary>
    public static bool InstallLogCapture(ILogger? logger = null)
    {
        lock (Sync)
        {
            if (logger != null) _logger = logger;
            if (_logCaptureInstalled) return true;

            if (!TryResolve("llama_log_set", out var ptr))
            {
                _logger?.LogDebug("llama_log_set: экспорт не найден — нативный лог не перехватывается");
                return false;
            }

            try
            {
                var setter = Marshal.GetDelegateForFunctionPointer<LlamaLogSetFn>(ptr);
                _logCallback = OnNativeLog; // статическая ссылка — GC не соберёт
                setter(_logCallback, IntPtr.Zero);
                _logCaptureInstalled = true;
                return true;
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "llama_log_set не удалось установить");
                return false;
            }
        }
    }

    /// <summary>
    /// Сброс состояния перехвата лога: после освобождения/смены нативной библиотеки
    /// старый llama_log_set относится к выгруженной DLL — перехват нужно установить заново.
    /// </summary>
    public static void ResetLogCapture()
    {
        lock (Sync)
        {
            _logCaptureInstalled = false;
            _logCallback = null;
        }
    }

    /// <summary>
    /// Явная регистрация всех backend-DLL из каталога (ggml_backend_load_all_from_path).
    /// Нужно при раскладке GGML_BACKEND_DL, когда llama сама не находит ggml-cuda/ggml-vulkan.
    /// </summary>
    public static bool TryLoadAllBackends(string directory)
    {
        if (!TryResolve("ggml_backend_load_all_from_path", out var ptr))
            return false;

        try
        {
            var fn = Marshal.GetDelegateForFunctionPointer<LoadAllFromPathFn>(ptr);
            fn(directory);
            _logger?.LogDebug("ggml: явная регистрация бэкендов из {Dir}", directory);
            return true;
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "ggml_backend_load_all_from_path({Dir}) ошибка", directory);
            return false;
        }
    }

    /// <summary>llama_supports_gpu_offload(); null, если экспорт недоступен.</summary>
    public static bool? SupportsGpuOffload()
    {
        if (!TryResolve("llama_supports_gpu_offload", out var ptr))
            return null;

        try
        {
            var fn = Marshal.GetDelegateForFunctionPointer<SupportsGpuOffloadFn>(ptr);
            return fn();
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "llama_supports_gpu_offload ошибка");
            return null;
        }
    }

    /// <summary>
    /// Перечисление реальных устройств и VRAM (free/total) изнутри llama —
    /// точнее nvidia-smi, т.к. учитывает то, что видит сам ggml.
    /// Пустой список, если экспорты ggml_backend_dev_* недоступны.
    /// </summary>
    public static List<NativeDeviceInfo> GetDevices()
    {
        var result = new List<NativeDeviceInfo>();

        if (!TryResolve("ggml_backend_dev_count", out var countPtr) ||
            !TryResolve("ggml_backend_dev_get", out var getPtr) ||
            !TryResolve("ggml_backend_dev_name", out var namePtr))
            return result;

        try
        {
            var count = Marshal.GetDelegateForFunctionPointer<DevCountFn>(countPtr)();
            var get = Marshal.GetDelegateForFunctionPointer<DevGetFn>(getPtr);
            var name = Marshal.GetDelegateForFunctionPointer<DevNameFn>(namePtr);

            DevBackendFn? backendOf = null;
            RegNameFn? regName = null;
            DevMemoryFn? memory = null;

            if (TryResolve("ggml_backend_dev_backend", out var backendPtr))
                backendOf = Marshal.GetDelegateForFunctionPointer<DevBackendFn>(backendPtr);
            if (TryResolve("ggml_backend_reg_name", out var regNamePtr))
                regName = Marshal.GetDelegateForFunctionPointer<RegNameFn>(regNamePtr);
            if (TryResolve("ggml_backend_dev_memory", out var memPtr))
                memory = Marshal.GetDelegateForFunctionPointer<DevMemoryFn>(memPtr);

            for (nuint i = 0; i < count && i < 64; i++)
            {
                var dev = get(i);
                if (dev == IntPtr.Zero) continue;

                var devName = Marshal.PtrToStringUTF8(name(dev)) ?? $"device{i}";

                var backendName = string.Empty;
                if (backendOf != null && regName != null)
                {
                    var reg = backendOf(dev);
                    if (reg != IntPtr.Zero)
                        backendName = Marshal.PtrToStringUTF8(regName(reg)) ?? string.Empty;
                }

                long freeMb = 0, totalMb = 0;
                if (memory != null)
                {
                    memory(dev, out var free, out var total);
                    freeMb = (long)(free / (1024 * 1024));
                    totalMb = (long)(total / (1024 * 1024));
                }

                result.Add(new NativeDeviceInfo
                {
                    Name = devName,
                    Backend = backendName,
                    VramFreeMb = freeMb,
                    VramTotalMb = totalMb
                });
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "ggml_backend_dev_* ошибка перечисления");
        }

        return result;
    }

    // ------------------------------------------------------------------
    // Внутреннее
    // ------------------------------------------------------------------

    private static bool TryResolve(string export, out IntPtr ptr)
    {
        // Экспорты ggml живут в ggml.dll / ggml-base.dll / llama.dll в зависимости от сборки.
        foreach (var lib in new[] { "llama", "ggml", "ggml-base" })
        {
            if (LlamaNativeLoader.TryGetExport(lib, export, out ptr) && ptr != IntPtr.Zero)
                return true;
        }

        ptr = IntPtr.Zero;
        return false;
    }

    private static void OnNativeLog(int level, IntPtr text, IntPtr userData)
    {
        try
        {
            var line = Marshal.PtrToStringUTF8(text);
            if (string.IsNullOrEmpty(line)) return;
            line = line.TrimEnd('\n', '\r');
            if (line.Length == 0) return;

            ParseLine(line);

            // P1.4 п.5: после первой загрузки — только WARN/ERROR (убрать KV-дамп спам).
            // ParseLine выше выполняется всегда: статистика OOM/offload парсится из INFO независимо.
            if (!ShouldLogNative(level, SuppressVerboseAfterLoad, _firstLoadCompleted)) return;

            // ggml levels: 0=NONE, 1=INFO, 2=WARN, 3=ERROR, 4=DEBUG, 5=CONT.
            var logger = _logger;
            if (logger == null) return;

            switch (level)
            {
                case 3: logger.LogError("[native] {Line}", line); break;
                case 2: logger.LogWarning("[native] {Line}", line); break;
                case 4: logger.LogDebug("[native] {Line}", line); break;
                default: logger.LogInformation("[native] {Line}", line); break;
            }
        }
        catch
        {
            // Нативный callback не должен бросать исключения в native-код.
        }
    }

    private static void ParseLine(string line)
    {
        lock (Sync)
        {
            var offload = OffloadRegex.Match(line);
            if (offload.Success)
            {
                _offloadedLayers = int.Parse(offload.Groups[1].Value, CultureInfo.InvariantCulture);
                _totalLayers = int.Parse(offload.Groups[2].Value, CultureInfo.InvariantCulture);
            }

            // «using CPU instead» встречается и в безобидном сообщении про буфер:
            //   «... cannot be used with preferred buffer type CPU_REPACK, using CPU instead».
            // Это оптимизация типа буфера, а НЕ фолбэк GPU→CPU — исключаем такие строки,
            // иначе успешная загрузка на CPU ошибочно считается провалом.
            if (line.Contains("using CPU instead", StringComparison.OrdinalIgnoreCase) &&
                !line.Contains("buffer type", StringComparison.OrdinalIgnoreCase))
                _cpuFallbackDetected = true;

            if (line.Contains("out of memory", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("ErrorOutOfDeviceMemory", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("failed to allocate", StringComparison.OrdinalIgnoreCase))
                _outOfMemoryDetected = true;
        }
    }

    // ------------------------------------------------------------------
    // Нативные сигнатуры (cdecl)
    // ------------------------------------------------------------------

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void LlamaLogCallback(int level, IntPtr text, IntPtr userData);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void LlamaLogSetFn(LlamaLogCallback callback, IntPtr userData);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void LoadAllFromPathFn([MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private delegate bool SupportsGpuOffloadFn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nuint DevCountFn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr DevGetFn(nuint index);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr DevNameFn(IntPtr dev);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr DevBackendFn(IntPtr dev);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr RegNameFn(IntPtr reg);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void DevMemoryFn(IntPtr dev, out nuint free, out nuint total);
}
