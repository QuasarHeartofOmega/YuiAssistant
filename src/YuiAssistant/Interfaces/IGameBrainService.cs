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

    double CurrentTokensPerSecond { get; }
}