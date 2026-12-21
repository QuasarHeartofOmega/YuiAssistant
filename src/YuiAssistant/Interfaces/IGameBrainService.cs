using System;
using System.Threading;
using System.Threading.Tasks;
using YuiAssistant.Models;

namespace YuiAssistant.Interfaces;

/// <summary>
/// Сервис игровой логики (Qwen2.5-Coder-3B).
/// </summary>
public interface IGameBrainService : IDisposable
{
    Task InitializeAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Принимает структурированное зрение и состояние, возвращает JSON действия.
    /// </summary>
    Task<GameActionDto?> DecideActionAsync(
        GameVisionDto vision,
        SmartStateDto state,
        string currentGoal,
        CancellationToken cancellationToken);

    Task UnloadAsync(CancellationToken cancellationToken);

    /// <summary>P0.4: мозг готов к решению (инициализирован и не отравлен нативным сбоем).</summary>
    bool IsHealthy { get; }

    /// <summary>P0.4 п.4: soft-перезапуск контекста без потери цели/памяти (веса остаются).</summary>
    Task SoftRestartAsync(CancellationToken cancellationToken);

    double CurrentTokensPerSecond { get; }
}