using System;
using System.Collections.Generic;
using System.Linq;
using LLama.Native;

namespace YuiAssistant.Core.Brain;

/// <summary>
/// P0.2: чистые политики тюнинга инференса (тестируются без модели/GPU).
/// п.2 — квантование KV, п.3 — потоки по физическим ядрам, п.9 — ранний стоп JSON-режима.
/// </summary>
public static class LlmTuningPolicy
{
    /// <summary>
    /// Верхняя граница потоков для 1.5–3B: больше 8 обычно деградирует из-за синхронизации.
    /// Нижняя — 1 (слабый ПК не должен получать «минимум 4»).
    /// </summary>
    public const int MaxThreads = 8;

    /// <summary>
    /// п.3: явный Threads из конфига важнее всего; иначе число ФИЗИЧЕСКИХ ядер
    /// (не половина логических), с потолком <see cref="MaxThreads"/>.
    /// </summary>
    public static int ResolveThreads(int configuredThreads, int physicalCores, int logicalCores)
    {
        if (configuredThreads > 0) return configuredThreads;
        var basis = physicalCores > 0 ? physicalCores : Math.Max(1, logicalCores / 2);
        return Math.Clamp(basis, 1, MaxThreads);
    }

    /// <summary>
    /// п.2: тип KV-кэша. Квантованный V-кэш требует FlashAttention, поэтому при FA=false
    /// возвращаем false (caller ставит f16). Неизвестное имя — f16 с пояснением.
    /// </summary>
    public static bool ResolveKvCacheType(bool flashAttention, string? quant, out GGMLType type, out string note)
    {
        var name = (quant ?? "f16").Trim().ToLowerInvariant();
        if (name is "" or "none" or "f16")
        {
            type = GGMLType.GGML_TYPE_F16;
            note = "KV f16 (квантование выключено)";
            return false;
        }

        if (!flashAttention)
        {
            type = GGMLType.GGML_TYPE_F16;
            note = $"KV {name} отклонён: квантованный V-кэш требует FlashAttention=true";
            return false;
        }

        var member = "GGML_TYPE_" + name.ToUpperInvariant();
        if (Enum.TryParse<GGMLType>(member, out var parsed) && Enum.IsDefined(typeof(GGMLType), parsed))
        {
            type = parsed;
            note = $"KV {name} (FlashAttention включена)";
            return true;
        }

        type = GGMLType.GGML_TYPE_F16;
        note = $"KV {name} неизвестен — откат на f16";
        return false;
    }

    /// <summary>п.9: стоп-последовательности JSON-режима — ранний выход по пустой строке.</summary>
    public static List<string> JsonAntiPrompts(IEnumerable<string>? stopSequences) =>
        (stopSequences ?? Array.Empty<string>()).Concat(new[] { "\n\n" }).Distinct().ToList();
}
