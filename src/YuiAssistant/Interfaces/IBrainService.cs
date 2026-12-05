using System.Threading;
using System.Threading.Tasks;

namespace YuiAssistant.Interfaces;

public interface IBrainService
{
    Task InitializeAsync(CancellationToken cancellationToken);
    /// <param name="systemPrompt">Дополнительный системный контекст (например, факты из
    /// долговременной памяти) — добавляется к базовому промпту ассистента.
    /// Пустая строка — без дополнений.</param>
    Task<string> GenerateResponseAsync(string systemPrompt, string userPrompt, double temperature, CancellationToken cancellationToken);
    /// <summary>
    /// PLAN.md п.3 (LLM-экстракция): одноразовая генерация во временном контексте —
    /// не трогает историю диалога и KV-кэш основной сессии. Сериализуется с обычным
    /// инференсом через общий гейт.
    /// </summary>
    Task<string> GenerateIsolatedAsync(string systemPrompt, string userPrompt, int maxTokens, double temperature, CancellationToken cancellationToken);

    Task UnloadAsync(CancellationToken cancellationToken);
    double CurrentTokensPerSecond { get; }
    void Dispose();
}