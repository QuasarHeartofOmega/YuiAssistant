using System;
using System.Collections.Generic;
using System.Linq;
using LLama;
using LLama.Common;
using LLama.Native;
using Microsoft.Extensions.Logging;
using YuiAssistant.Core.Hardware;
using YuiAssistant.Models;

namespace YuiAssistant.Core.Brain;

/// <summary>
/// Загрузка весов с деградацией при OOM (порт LoadWithRetries из AITradingSystem):
/// до 2 повторов (слои ×0.7, ctx/2), затем явный CPU-фолбэк с причиной в логе.
/// Никаких «тихих» откатов. CPU-фолбэк работает на УЖЕ загруженной нативной библиотеке
/// (GpuLayerCount=0): ggml-cpu присутствует в любой сборке llama.cpp.
/// </summary>
public static class LlmLoadHelper
{
    public static (LLamaWeights Weights, LLamaContext Context, int EffectiveContextSize) LoadWithRetries(
        string modelPath,
        ModelLoadPlan plan,
        AppSettings settings,
        ILogger logger,
        string brainName)
    {
        var ctx = plan.ContextSize;
        var layers = plan.GpuLayerCount;
        var batch = settings.Llm.BatchSize;

        // P0.2 пп.1–3: тюнинг загрузки — FA, квантование KV, потоки по физическим ядрам.
        var physical = CpuCapabilityProbe.PhysicalCoreCount(logger);
        var threads = LlmTuningPolicy.ResolveThreads(settings.Hardware.Threads, physical, Environment.ProcessorCount);
        var faRequested = settings.Llm.FlashAttention;
        var kv = LlmTuningPolicy.ResolveKvCacheType(faRequested, settings.Llm.KvCacheQuant, out var kvType, out var kvNote);

        logger.LogInformation(
            "{Brain}: тюнинг P0.2 — threads={Threads} (physical={Physical}, logical={Logical}), flashAttention={Fa}, kv={Kv} ({KvNote})",
            brainName, threads, physical, Environment.ProcessorCount, faRequested, settings.Llm.KvCacheQuant, kvNote);

        var attempts = new List<(int Ctx, int Layers, bool Fa, string Reason)> { (ctx, layers, faRequested, "первая попытка") };

        if (layers > 0)
        {
            attempts.Add((Math.Max(1024, ctx / 2), Math.Max(1, (int)(layers * 0.7)), faRequested, "OOM-ретрай 1: слои ×0.7, ctx/2"));
            attempts.Add((1024, Math.Max(1, (int)(layers * 0.49)), faRequested, "OOM-ретрай 2: слои ×0.49, ctx=1024"));
            attempts.Add((Math.Max(1024, ctx / 2), 0, faRequested, "CPU-фолбэк: GpuLayerCount=0"));
        }

        // P0.2 п.1: на Vulkan FA может быть нестабильной — отдельные попытки без FA (и с f16 KV),
        // прежде чем сдаваться. Откат явный, с причиной в логе, а не «тихая» деградация.
        if (faRequested)
        {
            attempts.Add((ctx, layers, false, "FA-фолбэк: FlashAttention=false, KV=f16"));
            attempts.Add((Math.Max(1024, ctx / 2), 0, false, "FA-фолбэк + CPU: GpuLayerCount=0"));
        }

        Exception? last = null;

        foreach (var (attemptCtx, attemptLayers, attemptFa, reason) in attempts)
        {
            GgmlNative.ResetLoadStats();

            var parameters = new ModelParams(modelPath)
            {
                ContextSize = (uint)attemptCtx,
                BatchSize = (uint)batch,
                GpuLayerCount = attemptLayers,
                // P0.2 п.3: число физических ядер вместо половины логических.
                Threads = threads,
                // P0.2 п.1: FlashAttention (LLamaSharp 0.30: bool?).
                FlashAttention = attemptFa
            };

            // P0.2 п.2: квантование KV только при FA; иначе явный f16.
            if (attemptFa && kv)
            {
                parameters.TypeK = kvType;
                parameters.TypeV = kvType;
            }
            else
            {
                parameters.TypeK = GGMLType.GGML_TYPE_F16;
                parameters.TypeV = GGMLType.GGML_TYPE_F16;
            }

            logger.LogInformation(
                "{Brain}: загрузка ({Reason}), GpuLayerCount={Layers}, ctx={Ctx}, batch={Batch}, threads={Threads}, fa={Fa}, kv={Kv}",
                brainName, reason, attemptLayers, attemptCtx, batch, threads, attemptFa,
                attemptFa && kv ? kvType.ToString() : "f16");

            LLamaWeights? weights = null;
            try
            {
                weights = LLamaWeights.LoadFromFile(parameters);
                var context = weights.CreateContext(parameters);

                // Фолбэк на CPU — проблема, только если мы просили GPU (attemptLayers > 0).
                // При намеренной загрузке на CPU (attemptLayers == 0) это ожидаемо, не ошибка.
                var cpuFallbackIsFailure = attemptLayers > 0 && GgmlNative.CpuFallbackDetected;
                if (GgmlNative.OutOfMemoryDetected || cpuFallbackIsFailure)
                {
                    logger.LogWarning("{Brain}: нативный лог сообщил OOM/CPU-fallback ({Stats})",
                        brainName, GgmlNative.StatsSummary());
                    context.Dispose();
                    weights.Dispose();
                    last = new InvalidOperationException("Нативный лог: OOM при загрузке модели");
                    continue;
                }

                logger.LogInformation("{Brain}: загружен, {Stats}", brainName, GgmlNative.StatsSummary());

                // P1.4 п.5: первая успешная загрузка — дальше нативный лог только WARN/ERROR.
                GgmlNative.MarkFirstLoadCompleted();

                // P0.1 п.5: self-check фактического оффлоада (не плана) сразу после загрузки.
                var gpu = GpuProbe.Detect(logger);
                var blocks = GgufInspector.TryInspect(modelPath)?.BlockCount ?? 0;
                logger.LogInformation(
                    "SELF-CHECK {Brain}: backend={Backend}, offload={Layers}/{Blocks}, ctx={Ctx}, " +
                    "VRAM free/total={VFree}/{VTotal} MiB, tok/s=замер после первой генерации; {Diagnostics}",
                    brainName, LlamaNativeLoader.ActiveBackend, attemptLayers, blocks, attemptCtx,
                    gpu.VramFreeMb, gpu.VramTotalMb, LlamaNativeLoader.GetDiagnostics());
                return (weights, context, attemptCtx);
            }
            catch (Exception ex)
            {
                try { weights?.Dispose(); } catch { /* освобождаем как можем */ }
                last = ex;
                logger.LogWarning(ex, "{Brain}: попытка загрузки не удалась ({Reason})", brainName, reason);
            }
        }

        throw new InvalidOperationException(
            $"{brainName}: не удалось загрузить модель {modelPath} ни на GPU, ни на CPU", last);
    }
}
