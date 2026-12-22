using System;
using System.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using YuiAssistant.Interfaces;
using YuiAssistant.Models;

namespace YuiAssistant.Core.Hardware;

/// <summary>План загрузки модели: сколько слоёв на GPU и какой контекст (после урезания под бюджет).</summary>
public sealed record ModelLoadPlan(int GpuLayerCount, int ContextSize, string? Note);

/// <summary>
/// Разведка железа + выбор нативного бэкенда + планировщик нагрузки
/// (порт связки GpuProbe / LlamaNativeLoader / AutoFitGpu из AITradingSystem).
///
/// Бюджет памяти (главное отличие от AITradingSystem): ассистент живёт рядом с играми,
/// поэтому занимает НЕ всю свободную память, а долю:
///   • система простаивает (свободно ≥ 70% VRAM/RAM) → берём 70% свободного (70/30);
///   • память уже занята игрой/системой               → берём 50% свободного (50/50).
/// Из доли дополнительно вычитается резерв (VramReserveMb / RamReserveMb).
/// </summary>
public class HardwareDetectionService : IHardwareDetectionService
{
    private readonly AppSettings _settings;
    private readonly ILogger<HardwareDetectionService> _logger;
    private bool _backendInitialized;

    public AiBackend ActiveBackend { get; private set; } = AiBackend.Cpu;
    public GpuDetectionResult Gpu { get; private set; } = new();

    public HardwareDetectionService(IOptions<AppSettings> settings, ILogger<HardwareDetectionService> logger)
    {
        _settings = settings.Value;
        _logger = logger;
    }

    public void InitializeBackend()
    {
        if (_backendInitialized) return;
        _backendInitialized = true;

        Gpu = GpuProbe.Detect(_logger);

        var requested = _settings.Hardware.ForceCpu
            ? AiBackend.Cpu
            : ParseBackend(_settings.Hardware.Backend);

        LlamaNativeLoader.Initialize(_logger);

        // Цепочка кандидатов с проверкой файлов и драйверов (CUDA → Vulkan → CPU).
        var selected = GpuProbe.SelectBackend(requested, Gpu, LlamaNativeLoader.HasBackendFiles, _logger,
            LlamaNativeLoader.DescribeBackendFiles);

        // Пробная загрузка ДО первого P/Invoke LLamaSharp; при неудаче — следующий кандидат.
        var chain = selected switch
        {
            AiBackend.Cuda12 => new[] { AiBackend.Cuda12, AiBackend.Vulkan, AiBackend.Cpu },
            AiBackend.Vulkan => new[] { AiBackend.Vulkan, AiBackend.Cpu },
            _ => new[] { AiBackend.Cpu }
        };

        foreach (var candidate in chain)
        {
            if (candidate != AiBackend.Cpu && !LlamaNativeLoader.HasBackendFiles(candidate))
                continue;

            if (!LlamaNativeLoader.TryProbeBackend(candidate, _logger))
                continue;

            var dir = LlamaNativeLoader.LoadedFromDirectory;
            if (dir != null)
                GgmlNative.TryLoadAllBackends(dir);

            // Строгая проверка: если GPU-рантайм не зарегистрировался
            // (llama_supports_gpu_offload()=false), бэкенд ОТКЛОНЯЕТСЯ — иначе модель
            // молча считалась бы на CPU под видом GPU. null = экспорт недоступен.
            if (candidate != AiBackend.Cpu && GgmlNative.SupportsGpuOffload() == false)
            {
                _logger.LogWarning(
                    "Бэкенд {Backend} отклонён: llama_supports_gpu_offload()=false — GPU-рантайм не зарегистрирован",
                    candidate);
                continue;
            }

            ActiveBackend = candidate;
            break;
        }

        // Перехват нативного лога — только после финального выбора бэкенда,
        // чтобы callback не ссылался на выгруженную DLL отклонённого кандидата.
        GgmlNative.InstallLogCapture(_logger);
        // P1.4 п.5: фильтрация нативного спама после первой загрузки управляется конфигом.
        GgmlNative.SuppressVerboseAfterLoad = _settings.Hardware.SuppressNativeLogAfterLoad;

        if (ActiveBackend != AiBackend.Cpu)
            GpuProbe.EnrichFromNative(_logger);

        _logger.LogInformation("Активный бэкенд: {Backend}; {Diagnostics}",
            ActiveBackend, LlamaNativeLoader.GetDiagnostics());

        // P0.2 пп.3–4: набор инструкций CPU vs скопированный ggml-cpu, физические ядра.
        _logger.LogInformation("{CpuSelfCheck}", CpuCapabilityProbe.Describe(_logger));

        // P0.1 п.5: строка self-check при старте — backend/VRAM/RAM/рантаймы сразу в логе,
        // offload и tok/s добавляются после загрузки модели и первой генерации (LlmLoadHelper/Brain).
        var ram = GpuProbe.GetRamStatus();
        _logger.LogInformation(
            "SELF-CHECK backend={Backend}, VRAM free/total={VFree}/{VTotal} MiB, RAM free/total={RFree}/{RTotal} MiB, " +
            "vulkan={Vulkan}, legacyAmd={Legacy}, offload=план на модель, tok/s=n/a до первой генерации; {Diagnostics}",
            ActiveBackend, Gpu.VramFreeMb, Gpu.VramTotalMb, ram.FreeMb, ram.TotalMb,
            Gpu.HasVulkanRuntime, Gpu.IsLegacyAmd, LlamaNativeLoader.GetDiagnostics());
    }

    public ModelLoadPlan PlanModelLoad(string modelPath, int requestedContextSize, int batchSize)
    {
        InitializeBackend();

        var hw = _settings.Hardware;
        var ctx = requestedContextSize;

        if (ActiveBackend == AiBackend.Cpu)
            return FitRam(new ModelLoadPlan(0, ctx, null), null, ctx, batchSize);

        if (!hw.AutoFitGpu)
        {
            // Ручной режим: GpuLayerCount из конфига (-1 = все слои).
            var manual = hw.GpuLayerCount < 0 ? 999 : hw.GpuLayerCount;
            return new ModelLoadPlan(manual, ctx, "AutoFitGpu=false — GpuLayerCount взят из конфига");
        }

        var info = GgufInspector.TryInspect(modelPath);
        if (info == null || info.BlockCount <= 0)
        {
            var fallback = hw.GpuLayerCount < 0 ? 999 : Math.Max(0, hw.GpuLayerCount);
            return new ModelLoadPlan(fallback, ctx,
                "GGUF-метаданные недоступны (файл-заглушка?) — GpuLayerCount взят из конфига");
        }

        _logger.LogInformation("{Summary}", info.Summary());

        var freeVram = Gpu.VramFreeMb;
        if (freeVram <= 0)
        {
            var fallback = hw.GpuLayerCount < 0 ? 999 : Math.Max(0, hw.GpuLayerCount);
            return new ModelLoadPlan(fallback, ctx, "свободная VRAM неизвестна — GpuLayerCount взят из конфига");
        }

        // === Бюджет VRAM: 70/30 или 50/50 в зависимости от занятости памяти ===
        var vramShare = Share(Gpu.VramFreeMb, Gpu.VramTotalMb, hw);
        var vramBudgetMb = (long)(freeVram * vramShare) - hw.VramReserveMb;
        // PLAN.md п.6: legacy AMD (Polaris/Vega) — лимит одной аллокации ~1 ГБ, настраивается.
        var maxAlloc = Gpu.IsLegacyAmd ? hw.LegacyAmdMaxAllocMb : 0L;

        var layers = info.RecommendGpuLayers(vramBudgetMb, ctx, batchSize, maxAlloc);
        string? note = null;

        // Сначала урезаем контекст ради оффлоада (как в AITradingSystem).
        if (layers < hw.MinGpuLayers && ctx > 1024)
        {
            var reducedCtx = Math.Max(1024, ctx / 2);
            var reducedLayers = info.RecommendGpuLayers(vramBudgetMb, reducedCtx, batchSize, maxAlloc);
            if (reducedLayers > layers)
            {
                note = $"контекст урезан {ctx} → {reducedCtx} ради оффлоада";
                ctx = reducedCtx;
                layers = reducedLayers;
            }
        }

        if (layers < hw.MinGpuLayers)
        {
            // Частичный оффлоад 2–3 слоёв не окупается — честно уходим на CPU.
            var reason =
                $"в бюджет VRAM {vramBudgetMb} MiB (free={freeVram}, доля={vramShare:P0}, резерв={hw.VramReserveMb}) " +
                $"влезает {layers}/{info.BlockCount} слоёв (< MinGpuLayers={hw.MinGpuLayers}) — работаем на CPU";
            _logger.LogWarning("{Reason}", reason);
            return FitRam(new ModelLoadPlan(0, ctx, reason), info, ctx, batchSize);
        }

        var scope = layers >= info.BlockCount ? "полный" : "частичный";
        var detail =
            $"{scope} оффлоад {layers}/{info.BlockCount} слоёв, ctx={ctx}, " +
            $"VRAM free={freeVram} MiB, доля={vramShare:P0}, бюджет={vramBudgetMb} MiB, " +
            $"KV={info.KvCacheMb(ctx):F0} MiB, compute≈{info.ComputeBufferEstimate(batchSize, ctx):F0} MiB" +
            (Gpu.IsLegacyAmd ? $" (legacy AMD: лимит одной аллокации {maxAlloc} MiB, частичный оффлоад)" : "");

        return FitRam(new ModelLoadPlan(layers, ctx, note == null ? detail : note + "; " + detail), info, ctx, batchSize);
    }

    /// <summary>
    /// Проверка CPU-части плана на соответствие бюджету RAM (та же логика 70/30–50/50).
    /// Если не влезает — урезаем контекст; если и это не помогает — предупреждаем.
    /// </summary>
    private ModelLoadPlan FitRam(ModelLoadPlan plan, GgufModelInfo? info, int ctx, int batchSize)
    {
        var hw = _settings.Hardware;
        var ram = GpuProbe.GetRamStatus();
        if (ram.FreeMb <= 0 || info == null)
            return plan;

        var ramShare = Share(ram.FreeMb, ram.TotalMb, hw);
        var ramBudgetMb = (long)(ram.FreeMb * ramShare) - hw.RamReserveMb;
        var cpuMb = info.CpuResidentEstimateMb(plan.GpuLayerCount, ctx, batchSize);

        if (cpuMb <= ramBudgetMb)
        {
            _logger.LogInformation(
                "RAM-бюджет: CPU-часть ≈{CpuMb:F0} MiB ≤ {Budget} MiB (free={Free}, доля={Share:P0}, резерв={Reserve})",
                cpuMb, ramBudgetMb, ram.FreeMb, ramShare, hw.RamReserveMb);
            return plan;
        }

        // Урезаем контекст, пока CPU-часть (KV) не влезет в бюджет RAM.
        var reducedCtx = ctx;
        while (reducedCtx > 1024 && cpuMb > ramBudgetMb)
        {
            reducedCtx /= 2;
            cpuMb = info.CpuResidentEstimateMb(plan.GpuLayerCount, reducedCtx, batchSize);
        }

        if (cpuMb <= ramBudgetMb)
        {
            var note = $"контекст урезан {ctx} → {reducedCtx} под бюджет RAM {ramBudgetMb} MiB";
            _logger.LogWarning("{Note}", note);
            return plan with { ContextSize = reducedCtx, Note = Append(plan.Note, note) };
        }

        var warning =
            $"CPU-часть модели ≈{cpuMb:F0} MiB больше бюджета RAM {ramBudgetMb} MiB " +
            $"(free={ram.FreeMb} MiB, доля={ramShare:P0}) — возможна нехватка памяти, закройте тяжёлые приложения";
        _logger.LogWarning("{Warning}", warning);
        return plan with { Note = Append(plan.Note, warning) };
    }

    /// <summary>
    /// Доля свободной памяти, которую разрешено занять: 70/30 при простаивающей системе,
    /// 50/50 когда память уже занята (игры, браузер и т.п.).
    /// </summary>
    private static double Share(long freeMb, long totalMb, HardwareSettings hw)
    {
        var idle = totalMb <= 0 || freeMb >= totalMb * hw.IdleThreshold;
        return idle ? hw.MemoryShareIdle : hw.MemoryShareBusy;
    }

    private static string Append(string? note, string extra) =>
        string.IsNullOrEmpty(note) ? extra : note + "; " + extra;

    private static AiBackend ParseBackend(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "cpu" => AiBackend.Cpu,
            "cuda" or "cuda12" or "cuda11" => AiBackend.Cuda12,
            "vulkan" => AiBackend.Vulkan,
            _ => AiBackend.Auto
        };
}
