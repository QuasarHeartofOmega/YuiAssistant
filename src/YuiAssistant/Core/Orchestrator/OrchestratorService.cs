using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using YuiAssistant.Interfaces;
using YuiAssistant.Models;

namespace YuiAssistant.Core.Orchestrator;

public class OrchestratorService : IOrchestratorService, IDisposable
{
    private sealed record WorkItem(Func<CancellationToken, Task> Body, TaskCompletionSource<object?> Source);

    private readonly IBrainService _chatBrain;
    private readonly IGameBrainService _gameBrain;
    private readonly ILogger<OrchestratorService> _logger;

    private readonly SemaphoreSlim _swapGate = new(1, 1);
    private readonly object _queueLock = new();
    private readonly PriorityQueue<WorkItem, int> _queue = new();
    private readonly CancellationTokenSource _cts = new();

    private BrainType? _loadedBrain;
    private Task? _worker;

    public BrainType ActiveBrain => _loadedBrain ?? BrainType.Game;

    public OrchestratorService(
        IBrainService chatBrain,
        IGameBrainService gameBrain,
        ILogger<OrchestratorService> logger)
    {
        _chatBrain = chatBrain;
        _gameBrain = gameBrain;
        _logger = logger;

        _worker = Task.Run(() => ProcessQueueAsync(_cts.Token));
    }

    public Task EnqueueAsync<T>(
        Func<CancellationToken, Task<T>> taskFunc,
        QueuePriority priority,
        CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);

        var item = new WorkItem(async ct =>
        {
            try
            {
                T result = await taskFunc(ct).ConfigureAwait(false);
                tcs.TrySetResult(result);
            }
            catch (OperationCanceledException)
            {
                tcs.TrySetCanceled(ct);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        }, tcs);

        int rank = priority switch
        {
            QueuePriority.Preemptive => 0,
            QueuePriority.Normal => 1,
            _ => 2
        };

        lock (_queueLock)
        {
            _queue.Enqueue(item, rank);
        }

        // PLAN.md п.11: без ContinueWith(t => t.Result) — отмена/ошибка пробрасываются
        // напрямую, а не оборачиваются в AggregateException.
        return AwaitResultAsync(tcs.Task);

        async Task<T> AwaitResultAsync(Task<object?> task) =>
            (T)(await task.ConfigureAwait(false))!;
    }

    public async Task SwapToChatAsync(CancellationToken cancellationToken)
    {
        await _swapGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_loadedBrain == BrainType.Chat)
                return;

            _logger.LogInformation("Swapping to ChatBrain (1.5B)...");

            if (_loadedBrain == BrainType.Game)
                await _gameBrain.UnloadAsync(cancellationToken).ConfigureAwait(false);

            _loadedBrain = null;

            await _chatBrain.InitializeAsync(cancellationToken).ConfigureAwait(false);
            _loadedBrain = BrainType.Chat;

            _logger.LogInformation("ChatBrain loaded successfully.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Ошибка переключения на ChatBrain.");
            throw;
        }
        finally
        {
            _swapGate.Release();
        }
    }

    public async Task SwapToGameAsync(CancellationToken cancellationToken)
    {
        await _swapGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_loadedBrain == BrainType.Game)
                return;

            _logger.LogInformation("Swapping to GameBrain (3B)...");

            if (_loadedBrain == BrainType.Chat)
                await _chatBrain.UnloadAsync(cancellationToken).ConfigureAwait(false);

            _loadedBrain = null;

            await _gameBrain.InitializeAsync(cancellationToken).ConfigureAwait(false);
            _loadedBrain = BrainType.Game;

            _logger.LogInformation("GameBrain loaded successfully.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Ошибка переключения на GameBrain.");
            throw;
        }
        finally
        {
            _swapGate.Release();
        }
    }

    private async Task ProcessQueueAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            WorkItem? item = null;

            lock (_queueLock)
            {
                if (_queue.Count > 0)
                    item = _queue.Dequeue();
            }

            if (item == null)
            {
                try { await Task.Delay(30, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                continue;
            }

            try
            {
                await item.Body(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Ошибка выполнения задачи SmartQueue.");
                item.Source.TrySetException(ex);
            }
        }
    }

    public void Dispose()
    {
        try
        {
            _cts.Cancel();

            lock (_queueLock)
            {
                while (_queue.Count > 0)
                {
                    var item = _queue.Dequeue();
                    item.Source.TrySetCanceled();
                }
            }

            _worker?.Wait(TimeSpan.FromSeconds(3));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Ошибка завершения Orchestrator.");
        }
        finally
        {
            _cts.Dispose();
            _swapGate.Dispose();
        }
    }
}