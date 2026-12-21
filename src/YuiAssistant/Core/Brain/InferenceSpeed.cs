using System;
using System.Globalization;

namespace YuiAssistant.Core.Brain;

/// <summary>
/// P0.2 п.9: раздельный замер скорости. Одна цифра «ток/с» скрывала, что именно медленно:
/// промпт-процессинг (до первого токена) или генерация. Для GameBrain именно prompt eval
/// определяет время решения, для чата — скорость генерации.
/// </summary>
public sealed class InferenceSpeed
{
    private readonly DateTime _startUtc;
    private DateTime? _firstTokenUtc;
    private int _tokens;

    public InferenceSpeed() => _startUtc = DateTime.UtcNow;

    /// <summary>Вызывается на каждый полученный токен (в порядке стрима).</summary>
    public void OnToken()
    {
        _firstTokenUtc ??= DateTime.UtcNow;
        _tokens++;
    }

    public Measurement Finish() => Measure(_startUtc, _firstTokenUtc, DateTime.UtcNow, _tokens);

    /// <summary>Чистый расчёт (юнит-тесты без реального инференса).</summary>
    public static Measurement Measure(DateTime startUtc, DateTime? firstTokenUtc, DateTime endUtc, int tokens)
    {
        var total = Math.Max(0d, (endUtc - startUtc).TotalSeconds);
        var promptMs = firstTokenUtc.HasValue ? Math.Max(0d, (firstTokenUtc.Value - startUtc).TotalMilliseconds) : total * 1000d;
        var genSeconds = firstTokenUtc.HasValue ? Math.Max(0d, (endUtc - firstTokenUtc.Value).TotalSeconds) : 0d;
        // Первый токен — результат промпт-процессинга; генерацией считаем остальные.
        var genTokens = firstTokenUtc.HasValue ? Math.Max(0, tokens - 1) : 0;
        var genTps = genSeconds > 0d && genTokens > 0 ? genTokens / genSeconds : 0d;
        var totalTps = total > 0d ? tokens / total : 0d;
        return new Measurement(tokens, total, promptMs, genSeconds, genTps, totalTps);
    }

    public readonly record struct Measurement(
        int Tokens, double TotalSeconds, double PromptEvalMs, double GenerationSeconds,
        double GenerationTokensPerSecond, double TotalTokensPerSecond)
    {
        public string Summary() =>
            string.Format(CultureInfo.InvariantCulture,
                "prompt_eval_ms={0:F0} generation_tok_s={1:F1} total_tok_s={2:F1} tokens={3}",
                PromptEvalMs, GenerationTokensPerSecond, TotalTokensPerSecond, Tokens);
    }
}
