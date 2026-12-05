using System;
using System.Threading;
using System.Threading.Tasks;
using YuiAssistant.Models;

namespace YuiAssistant.Interfaces;

public interface IOrchestratorService
{
    /// <summary>
    /// Добавление задачи в приоритетную очередь.
    /// </summary>
    Task EnqueueAsync<T>(Func<CancellationToken, Task<T>> taskFunc, QueuePriority priority, CancellationToken cancellationToken);

    /// <summary>
    /// Dual-Brain Lazy Swapper: Мгновенная выгрузка GameBrain и загрузка ChatBrain.
    /// </summary>
    Task SwapToChatAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Dual-Brain Lazy Swapper: Выгрузка ChatBrain и возврат GameBrain в VRAM.
    /// </summary>
    Task SwapToGameAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Текущий активный мозг.
    /// </summary>
    BrainType ActiveBrain { get; }
}