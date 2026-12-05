using System;
using System.Text.RegularExpressions;

namespace YuiAssistant.Core.Brain;

/// <summary>
/// Управление режимом рассуждений (thinking) модели — по примеру AITradingSystem.
/// По умолчанию thinking ВЫКЛЮЧЕН: в системный промпт добавляется мягкий переключатель
/// /no_think (Qwen3-style; модели Qwen2.5 его игнорируют), а из ответа вырезаются
/// блоки &lt;think&gt;…&lt;/think&gt; — включая незакрытый «хвост», если генерация оборвалась.
/// Это убирает длинные раздумья и заметно ускоряет первый осмысленный токен ответа.
/// </summary>
public static class ThinkingPolicy
{
    private static readonly Regex ThinkBlockRegex =
        new(@"<think>.*?</think>", RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);

    /// <summary>Добавляет в системный промпт переключатель /no_think или /think.</summary>
    public static string ApplyToSystemPrompt(string systemPrompt, bool enableThinking)
    {
        var marker = enableThinking ? "/think" : "/no_think";
        if (systemPrompt.Contains(marker, StringComparison.OrdinalIgnoreCase))
            return systemPrompt;

        return systemPrompt.TrimEnd() + "\n" + marker;
    }

    /// <summary>
    /// Вырезает раздумья из ответа: закрытые блоки &lt;think&gt;…&lt;/think&gt;,
    /// незакрытый блок до конца текста, одиночные теги.
    /// </summary>
    public static string StripThinking(string response)
    {
        if (string.IsNullOrEmpty(response) ||
            !response.Contains("<think", StringComparison.OrdinalIgnoreCase))
            return response;

        var result = ThinkBlockRegex.Replace(response, string.Empty);

        // Незакрытый <think>… (генерация оборвалась внутри раздумий) — отрезаем хвост.
        var open = result.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
        if (open >= 0)
            result = result[..open];

        return result.Trim();
    }
}
