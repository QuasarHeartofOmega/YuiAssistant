using System;
using System.Text.RegularExpressions;

namespace YuiAssistant.Core.Brain;

/// <summary>
/// Управление режимом рассуждений (thinking) — по примеру AITradingSystem.
/// Переключатели /no_think и /think понимает только Qwen3; Qwen2.5 их не знает
/// и эхом возвращает в конце ответа (PLAN.md, п.1). Поэтому маркер добавляется
/// в системный промпт ТОЛЬКО для моделей, которые его поддерживают (определяется
/// по архитектуре из GGUF-метаданных), а из ответа маркеры вырезаются всегда.
/// </summary>
public static class ThinkingPolicy
{
    private static readonly Regex ThinkBlockRegex =
        new(@"<think>.*?</think>", RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);

    private static readonly Regex ThinkMarkerRegex =
        new(@"(?<!\S)/(?:no_)?think\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// Поддерживает ли модель переключатели /think и /no_think.
    /// Да — только семейство Qwen3 (архитектуры qwen3, qwen3moe, …).
    /// Qwen2.5 (архитектура qwen2) маркер не понимает и возвращает его эхом.
    /// </summary>
    public static bool SupportsThinkingToggle(string? architecture) =>
        !string.IsNullOrWhiteSpace(architecture) &&
        architecture.StartsWith("qwen3", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Добавляет в системный промпт переключатель /no_think или /think,
    /// но только если модель его поддерживает (см. SupportsThinkingToggle).
    /// </summary>
    public static string ApplyToSystemPrompt(string systemPrompt, bool enableThinking, bool supportsToggle = true)
    {
        if (!supportsToggle)
            return systemPrompt;

        var marker = enableThinking ? "/think" : "/no_think";
        if (systemPrompt.Contains(marker, StringComparison.OrdinalIgnoreCase))
            return systemPrompt;

        return systemPrompt.TrimEnd() + "\n" + marker;
    }

    /// <summary>
    /// Вырезает раздумья из ответа: закрытые блоки &lt;think&gt;…&lt;/think&gt;,
    /// незакрытый блок до конца текста, а также одиночные маркеры /think и /no_think
    /// (эхо Qwen2.5), чтобы они не попадали ни в чат, ни в TTS.
    /// </summary>
    public static string StripThinking(string response)
    {
        if (string.IsNullOrEmpty(response))
            return response;

        var result = response;

        if (result.Contains("<think", StringComparison.OrdinalIgnoreCase))
        {
            result = ThinkBlockRegex.Replace(result, string.Empty);

            // Незакрытый <think>… (генерация оборвалась внутри раздумий) — отрезаем хвост.
            var open = result.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
            if (open >= 0)
                result = result[..open];
        }

        // Маркеры /no_think и /think как отдельные слова (в т.ч. хвост ответа Qwen2.5).
        result = ThinkMarkerRegex.Replace(result, string.Empty);

        return result.Trim();
    }
}
