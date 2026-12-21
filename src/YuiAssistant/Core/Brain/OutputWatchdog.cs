using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace YuiAssistant.Core.Brain;

public readonly record struct OutputVerdict(bool Degenerate, string Reason)
{
    public static readonly OutputVerdict Ok = new(false, string.Empty);
}

/// <summary>
/// P0.4 п.5: watchdog вырожденного вывода. Ловит n-gram-повторы, латиницу в русском ответе,
/// эхо служебных маркеров и невалидный JSON.Такой вывод — повод для soft-перезапуска
/// с сохранением транскрипта, а не для «вечного poisoned».
/// </summary>
public static class OutputWatchdog
{
    private static readonly string[] ServiceMarkers =
    {
        "<|im_start|>", "<|im_end|>", "<|endoftext|>", "\nUser:", "\nЮи:", "\nПользователь:", "system\n"
    };

    public static OutputVerdict Inspect(string? text, bool expectJson = false)
    {
        if (string.IsNullOrWhiteSpace(text)) return new OutputVerdict(true, "empty");

        var trimmed = text.Trim();
        if (ServiceMarkers.Any(m => trimmed.Contains(m, StringComparison.OrdinalIgnoreCase)))
            return new OutputVerdict(true, "marker-echo");

        if (expectJson)
            return HasJsonObject(trimmed) ? OutputVerdict.Ok : new OutputVerdict(true, "invalid-json");

        if (IsRepeating(trimmed)) return new OutputVerdict(true, "ngram-repeat");

        // Латиница в русском ответе: команды/JSON/имена файлов исключаются вызывающей стороной.
        if (trimmed.Length >= 24 && LatinRatio(trimmed) > 0.6 && !HasJsonObject(trimmed))
            return new OutputVerdict(true, "latin-in-russian");

        return OutputVerdict.Ok;
    }

    /// <summary>Повтор словесной n-граммы не менее threshold раз подряд/всего.</summary>
    public static bool IsRepeating(string text, int ngram = 3, int threshold = 4)
    {
        var words = Regex.Split(text.ToLowerInvariant(), @"\s+").Where(w => w.Length > 0).ToArray();
        if (words.Length < ngram * threshold) return false;

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i + ngram <= words.Length; i++)
        {
            var key = string.Join(' ', words.Skip(i).Take(ngram));
            counts[key] = counts.TryGetValue(key, out var c) ? c + 1 : 1;
            if (counts[key] >= threshold) return true;
        }
        return false;
    }

    /// <summary>Доля латинских букв среди всех букв текста.</summary>
    public static double LatinRatio(string text)
    {
        var letters = text.Where(char.IsLetter).ToArray();
        if (letters.Length == 0) return 0;
        var latin = letters.Count(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z');
        return (double)latin / letters.Length;
    }

    public static bool HasJsonObject(string text)
    {
        foreach (Match m in Regex.Matches(text, @"\{[^{}]*\}", RegexOptions.Singleline))
        {
            try
            {
                using var doc = JsonDocument.Parse(m.Value);
                if (doc.RootElement.ValueKind == JsonValueKind.Object) return true;
            }
            catch (JsonException) { /* не JSON */ }
        }
        return false;
    }
}
