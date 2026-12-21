using System;
using YuiAssistant.Models;

namespace YuiAssistant.Core.Hardware;

/// <summary>Футпринт одной модели без её загрузки: веса + KV(ctx) + compute-буферы.</summary>
public sealed record ModelFootprint(string Name, double WeightsMb, double KvMb, double ComputeMb, int Ctx, int Blocks)
{
    public double TotalMb => WeightsMb + KvMb + ComputeMb;
}

/// <summary>Решение авторезидентности: режим, контексты, частичный оффлоад Game и причина.</summary>
public sealed record ResidencyDecision(ResidencyMode Mode, int ChatCtx, int GameCtx, bool GamePartialOffload, string Reason);

/// <summary>
/// P0.3 п.1: авторезидентность. Памяти хватает → обе модели резидентны и работают параллельно
/// (Dual); жмёт → честный Swap. Оценка идёт по МЕТАДАННЫМ GGUF (GgufInspector), без загрузки.
///
/// Порядок попыток для GPU: полный ctx → урезание ctx (1536/1024) → Chat целиком на GPU +
/// Game частично (остальное в RAM) → Swap. На CPU Dual допустим только на машине, которая
/// вытянет два параллельных инференса (≥16 ГБ RAM и ≥8 физических ядер), иначе Swap.
/// Политика чистая: никакого I/O, тестируется без моделей и железа.
/// </summary>
public static class ResidentPolicy
{
    /// <summary>Лестница контекстов при нехватке памяти (от большего к меньшему).</summary>
    public static readonly int[] ContextLadder = { 2048, 1536, 1024 };

    /// <summary>Минимум RAM для Dual на CPU (две модели в RAM).</summary>
    public const long DualCpuMinRamMb = 16384;

    /// <summary>Минимум физических ядер для Dual на CPU (иначе делим ядра и теряем скорость).</summary>
    public const int DualCpuMinPhysicalCores = 8;

    /// <summary>Минимальная доля Game-модели на GPU, при которой частичный оффлоад имеет смысл.</summary>
    public const double MinGamePartialFraction = 0.25;

    public static ResidencyMode ParseMode(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "dual" => ResidencyMode.Dual,
            "swap" => ResidencyMode.Swap,
            _ => ResidencyMode.Auto
        };

    /// <summary>Футпринт модели по метаданным GGUF (веса + KV + compute).</summary>
    public static ModelFootprint Estimate(string name, GgufModelInfo info, int ctx, int batch) =>
        new(name, info.WeightBytesTotal / 1048576.0, info.KvCacheMb(ctx), info.ComputeBufferEstimate(batch, ctx), ctx, info.BlockCount);

    /// <summary>Бюджет памяти: доля свободного (70/30 простаивает, 50/50 занято) минус резерв.</summary>
    public static double BudgetMb(long freeMb, long totalMb, double shareIdle, double shareBusy,
        double idleThreshold, long reserveMb)
    {
        if (freeMb <= 0) return 0;
        var idle = totalMb <= 0 || freeMb >= totalMb * idleThreshold;
        var share = idle ? shareIdle : shareBusy;
        return Math.Max(0d, freeMb * share - reserveMb);
    }

    /// <summary>
    /// Решение о резидентности. resize(ctx) пересчитывает футпринты под меньший контекст
    /// (обычно через GgufInspector.KvCacheMb/ComputeBufferEstimate); null — контекст не меняем.
    /// </summary>
    public static ResidencyDecision Decide(
        ResidencyMode configured,
        ModelFootprint chat, ModelFootprint game,
        double vramBudgetMb, double ramBudgetMb,
        bool cpuBackend, int physicalCores, long ramTotalMb,
        Func<int, (ModelFootprint Chat, ModelFootprint Game)>? resize = null)
    {
        if (configured == ResidencyMode.Dual)
            return new ResidencyDecision(ResidencyMode.Dual, chat.Ctx, game.Ctx, false,
                "Residency=Dual задан оператором — обе модели резидентны без проверки бюджета");
        if (configured == ResidencyMode.Swap)
            return new ResidencyDecision(ResidencyMode.Swap, chat.Ctx, game.Ctx, false,
                "Residency=Swap задан оператором — одна модель в памяти, полосы сериализуются");

        if (cpuBackend)
        {
            var total = chat.TotalMb + game.TotalMb;
            if (ramTotalMb >= DualCpuMinRamMb && physicalCores >= DualCpuMinPhysicalCores && total <= ramBudgetMb)
                return new ResidencyDecision(ResidencyMode.Dual, chat.Ctx, game.Ctx, false,
                    $"CPU Dual: RAM {ramTotalMb} MiB ≥ {DualCpuMinRamMb}, физических ядер {physicalCores} ≥ {DualCpuMinPhysicalCores}, " +
                    $"футпринт {total:F0} MiB ≤ бюджет {ramBudgetMb:F0} MiB — инференс параллельно по половинам ядер");
            return new ResidencyDecision(ResidencyMode.Swap, chat.Ctx, game.Ctx, false,
                $"CPU Swap: RAM {ramTotalMb} MiB, физических ядер {physicalCores}, футпринт {total:F0} MiB против бюджета {ramBudgetMb:F0} MiB " +
                $"(нужно ≥{DualCpuMinRamMb} MiB RAM и ≥{DualCpuMinPhysicalCores} ядер) — две модели на CPU были бы медленнее свопа");
        }

        // GPU: сначала пробуем полный контекст, затем лестницу урезания.
        var candidates = new[] { (Chat: chat, Game: game) };
        if (resize != null)
        {
            var list = new System.Collections.Generic.List<(ModelFootprint Chat, ModelFootprint Game)> { (chat, game) };
            foreach (var ctx in ContextLadder)
            {
                if (ctx >= chat.Ctx) continue;
                var pair = resize(ctx);
                list.Add(pair);
            }
            candidates = list.ToArray();
        }

        foreach (var (c, g) in candidates)
        {
            var total = c.TotalMb + g.TotalMb;
            if (total <= vramBudgetMb)
                return new ResidencyDecision(ResidencyMode.Dual, c.Ctx, g.Ctx, false,
                    $"GPU Dual: футпринт {total:F0} MiB (chat {c.TotalMb:F0} + game {g.TotalMb:F0}) ≤ бюджет VRAM {vramBudgetMb:F0} MiB, ctx={c.Ctx}");
        }

        // Частичный оффлоад: Chat целиком на GPU, Game — насколько влезает, остальное в RAM.
        var gameOnGpuMb = vramBudgetMb - chat.TotalMb;
        var gameCpuMb = Math.Max(0d, game.TotalMb - Math.Max(0d, gameOnGpuMb));
        if (gameOnGpuMb >= game.TotalMb * MinGamePartialFraction && gameCpuMb <= ramBudgetMb)
            return new ResidencyDecision(ResidencyMode.Dual, chat.Ctx, game.Ctx, true,
                $"GPU Dual (частичный оффлоад): chat {chat.TotalMb:F0} MiB целиком на GPU, game {gameOnGpuMb:F0} MiB на GPU " +
                $"+ {gameCpuMb:F0} MiB в RAM (бюджет VRAM {vramBudgetMb:F0} MiB) — обе модели резидентны");

        return new ResidencyDecision(ResidencyMode.Swap, chat.Ctx, game.Ctx, false,
            $"GPU Swap: chat {chat.TotalMb:F0} + game {game.TotalMb:F0} MiB не влезают в бюджет VRAM {vramBudgetMb:F0} MiB " +
            $"даже с урезанием ctx и частичным оффлоадом (game на GPU осталось бы {gameOnGpuMb:F0} MiB)");
    }
}
