using System;
using System.Threading;
using System.Threading.Tasks;
using YuiAssistant.Models;

namespace YuiAssistant.Interfaces;

/// <summary>
/// P0.3: оркестратор v2 — две полосы (Chat/Game), авторезидентность и стабильные приоритеты.
/// Все обращения к мозгам идут только через него: прямой вызов мозга минует очередь и
/// даёт гонку с выгрузкой модели посреди генерации.
/// </summary>
public interface IOrchestratorService
{
    /// <summary>
    /// Постановка задачи в полосу мозга. Внутри приоритета — стабильный FIFO.
    /// В Game-полосе ожидается только последнее решение: новое вытесняет ещё не начатое.
    /// </summary>
    Task<T> EnqueueAsync<T>(Func<CancellationToken, Task<T>> taskFunc, QueuePriority priority,
        CancellationToken cancellationToken, BrainType lane = BrainType.Chat);

    /// <summary>Dual: обе модели уже резидентны (no-op). Swap: выгрузить Game, загрузить Chat.</summary>
    Task SwapToChatAsync(CancellationToken cancellationToken);

    /// <summary>Dual: обе модели уже резидентны (no-op). Swap: выгрузить Chat, загрузить Game.</summary>
    Task SwapToGameAsync(CancellationToken cancellationToken);

    /// <summary>Текущий активный мозг (в Dual — последний использовавшийся).</summary>
    BrainType ActiveBrain { get; }

    /// <summary>P0.3: фактический режим резидентности (Auto разрешается политикой в Dual/Swap).</summary>
    ResidencyMode Residency { get; }

    /// <summary>
    /// P0.3: переоценка резидентности — при старте игровой сессии, OOM-ретрае или
    /// освобождении памяти. Даунгрейд Dual→Swap и апгрейд Swap→Dual пишутся в лог.
    /// </summary>
    Task ReevaluateResidencyAsync(CancellationToken cancellationToken);
}
