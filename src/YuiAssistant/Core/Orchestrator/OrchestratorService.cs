using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using YuiAssistant.Core.Context;
using YuiAssistant.Core.Hardware;
using YuiAssistant.Interfaces;
using YuiAssistant.Models;

namespace YuiAssistant.Core.Orchestrator;

/// <summary>
/// P0.3: оркестратор v2.
///  • две полосы (ChatLane/GameLane) со своими семафорами: в Dual работают ОДНОВРЕМЕННО,
///    в Swap сериализуются глобальным гейтом с выгрузкой/загрузкой моделей;
///  • System.Threading.Channels вместо PriorityQueue + polling Task.Delay(30):
///    стабильный FIFO внутри приоритета, три уровня (Preemptive/Normal/Low);
///  • coalescing игровых решений: новое /state вытесняет ещё не начатое, устаревшие по TTL
///    не уходят в мод;
///  • авторезидентность через ResidentPolicy (оценка по метаданным GGUF, без загрузки);
///  • в Swap голосовой Preemptive отменяет игровой инференс, в Dual — не вытесняет игру.
/// </summary>
public class OrchestratorService : IOrchestratorService, IDisposable
{
    private sealed class WorkItem
    {
        public Func<CancellationToken, Task> Body = null!;
        public TaskCompletionSource<object?> Source = null!;
        public QueuePriority Priority;
        public readonly DateTime EnqueuedAtUtc = DateTime.UtcNow;
        public int Superseded;
    }

    private sealed class Lane
    {
        /// <summary>0 = Preemptive, 1 = Normal, 2 = Low. Channel даёт стабильный FIFO.</summary>
        public readonly Channel<WorkItem>[] Queues =
        {
            Channel.CreateUnbounded<WorkItem>(),
            Channel.CreateUnbounded<WorkItem>(),
            Channel.CreateUnbounded<WorkItem>()
        };

        public readonly SemaphoreSlim Gate = new(1, 1);
        public WorkItem? PendingGame;
    }

    private readonly IBrainService _chatBrain;
    private readonly IGameBrainService _gameBrain;
    private readonly IHardwareDetectionService _hardware;
    private readonly AppSettings _settings;
    private readonly ILogger<OrchestratorService> _logger;
    private readonly ContextBus _bus;

    private readonly Dictionary<BrainType, Lane> _lanes = new()
    {
        [BrainType.Chat] = new Lane(),
        [BrainType.Game] = new Lane()
    };

    private readonly SemaphoreSlim _swapGate = new(1, 1);
    private readonly SemaphoreSlim _residencyGate = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Task> _workers = new();
    private readonly object _stateLock = new();

    private BrainType? _loadedBrain;
    private ResidencyMode _residency = ResidencyMode.Swap;
    private bool _residencyResolved;
    private CancellationTokenSource? _activeGameCts;

    public BrainType ActiveBrain => _loadedBrain ?? BrainType.Game;
    public ResidencyMode Residency => _residency;

    public OrchestratorService(
        IBrainService chatBrain,
        IGameBrainService gameBrain,
        IHardwareDetectionService hardware,
        IOptions<AppSettings> settings,
        ContextBus bus,
        ILogger<OrchestratorService> logger)
    {
        _chatBrain = chatBrain;
        _gameBrain = gameBrain;
        _hardware = hardware;
        _settings = settings.Value;
        _bus = bus;
        _logger = logger;

        _workers.Add(Task.Run(() => RunLaneAsync(BrainType.Chat, _cts.Token)));
        _workers.Add(Task.Run(() => RunLaneAsync(BrainType.Game, _cts.Token)));
    }

    public Task<T> EnqueueAsync<T>(Func<CancellationToken, Task<T>> taskFunc, QueuePriority priority,
        CancellationToken cancellationToken, BrainType lane = BrainType.Chat)
    {
        var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = new WorkItem
        {
            Priority = priority,
            Source = tcs,
            Body = async ct =>
            {
                try { tcs.TrySetResult(await taskFunc(ct).ConfigureAwait(false)); }
                catch (OperationCanceledException) { tcs.TrySetCanceled(ct); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            }
        };

        var l = _lanes[lane];
        lock (_stateLock)
        {
            // P0.3 п.3: coalescing — в игровой полосе ждёт только последнее решение.
            if (lane == BrainType.Game)
            {
                if (l.PendingGame is { } old && Interlocked.CompareExchange(ref old.Superseded, 1, 0) == 0)
                {
                    old.Source.TrySetCanceled();
                    _logger.LogDebug("GameLane: предыдущее решение вытеснено более свежим /state");
                }
                l.PendingGame = item;
            }
        }

        var rank = priority switch { QueuePriority.Preemptive => 0, QueuePriority.Normal => 1, _ => 2 };
        l.Queues[rank].Writer.TryWrite(item);

        // P0.3 п.5: в Swap голос вытесняет игру отменой; в Dual обе полосы живут независимо.
        if (lane == BrainType.Chat && priority == QueuePriority.Preemptive && _residency == ResidencyMode.Swap)
        {
            var active = _activeGameCts;
            if (active != null)
            {
                _logger.LogInformation("Swap: голосовой запрос отменяет игровой инференс");
                try { active.Cancel(); } catch (ObjectDisposedException) { /* уже завершён */ }
            }
        }

        return AwaitResultAsync(tcs.Task);

        async Task<T> AwaitResultAsync(Task<object?> task) => (T)(await task.ConfigureAwait(false))!;
    }

    public async Task SwapToChatAsync(CancellationToken cancellationToken) => await SwapAsync(BrainType.Chat, cancellationToken).ConfigureAwait(false);

    public async Task SwapToGameAsync(CancellationToken cancellationToken) => await SwapAsync(BrainType.Game, cancellationToken).ConfigureAwait(false);

    private async Task SwapAsync(BrainType target, CancellationToken ct)
    {
        await EnsureResidencyAsync(ct).ConfigureAwait(false);
        if (_residency == ResidencyMode.Dual) return; // обе модели уже резидентны

        await _swapGate.WaitAsync(ct).ConfigureAwait(false);
        try { await EnsureBrainUnsafeAsync(target, ct).ConfigureAwait(false); }
        finally { _swapGate.Release(); }
    }

    public async Task ReevaluateResidencyAsync(CancellationToken cancellationToken)
    {
        await _residencyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var previous = _residency;
            var hadDecision = _residencyResolved;
            _residencyResolved = false;
            await ResolveResidencyUnsafeAsync(cancellationToken).ConfigureAwait(false);
            if (hadDecision && previous != _residency)
                _logger.LogWarning("Residency изменён: {Old} → {New} (переоценка бюджета памяти)", previous, _residency);
        }
        finally { _residencyGate.Release(); }
    }

    private async Task EnsureResidencyAsync(CancellationToken ct)
    {
        if (_residencyResolved) return;
        await _residencyGate.WaitAsync(ct).ConfigureAwait(false);
        try { await ResolveResidencyUnsafeAsync(ct).ConfigureAwait(false); }
        finally { _residencyGate.Release(); }
    }

    private async Task ResolveResidencyUnsafeAsync(CancellationToken ct)
    {
        if (_residencyResolved) return;

        var hw = _settings.Hardware;
        var llm = _settings.Llm;
        var configured = ResidentPolicy.ParseMode(hw.Residency);
        var chatInfo = GgufInspector.TryInspect(ResolvePath(llm.ChatModelPath));
        var gameInfo = GgufInspector.TryInspect(ResolvePath(llm.GameModelPath));

        if (chatInfo == null || gameInfo == null)
        {
            _residency = configured == ResidencyMode.Dual ? ResidencyMode.Dual : ResidencyMode.Swap;
            _logger.LogWarning("Residency={Mode}: метаданные GGUF недоступны (модель-заглушка?) — консервативный режим", _residency);
        }
        else
        {
            var gpu = _hardware.Gpu;
            var ram = GpuProbe.GetRamStatus();
            var vramBudget = ResidentPolicy.BudgetMb(gpu.VramFreeMb, gpu.VramTotalMb, hw.MemoryShareIdle, hw.MemoryShareBusy, hw.IdleThreshold, hw.VramReserveMb);
            var ramBudget = ResidentPolicy.BudgetMb(ram.FreeMb, ram.TotalMb, hw.MemoryShareIdle, hw.MemoryShareBusy, hw.IdleThreshold, hw.RamReserveMb);
            var cpu = _hardware.ActiveBackend == AiBackend.Cpu;

            var decision = ResidentPolicy.Decide(configured,
                ResidentPolicy.Estimate("chat", chatInfo, llm.ContextSize, llm.BatchSize),
                ResidentPolicy.Estimate("game", gameInfo, llm.ContextSize, llm.BatchSize),
                vramBudget, ramBudget, cpu, CpuCapabilityProbe.PhysicalCoreCount(_logger), ram.TotalMb,
                ctx => (ResidentPolicy.Estimate("chat", chatInfo, ctx, llm.BatchSize),
                        ResidentPolicy.Estimate("game", gameInfo, ctx, llm.BatchSize)));

            _residency = decision.Mode;
            _logger.LogInformation("Residency={Mode} (ctx chat={ChatCtx} game={GameCtx}, partial={Partial}): {Reason}",
                decision.Mode, decision.ChatCtx, decision.GameCtx, decision.GamePartialOffload, decision.Reason);
        }

        if (_residency == ResidencyMode.Dual)
        {
            await _chatBrain.InitializeAsync(ct).ConfigureAwait(false);
            await _gameBrain.InitializeAsync(ct).ConfigureAwait(false);
            lock (_stateLock) { _loadedBrain = BrainType.Game; }
            _logger.LogInformation("Dual: обе модели резидентны, полосы Chat/Game работают параллельно");
        }

        _residencyResolved = true;
        _bus.SetResidency(_residency);
    }

    private static string ResolvePath(string path) =>
        Path.IsPathRooted(path) ? path : Path.Combine(AppContext.BaseDirectory, path);

    /// <summary>Загрузка нужного мозга БЕЗ глобального гейта (вызывается под ним).</summary>
    private async Task EnsureBrainUnsafeAsync(BrainType target, CancellationToken ct)
    {
        // P0.4 п.1: своп в уже «загруженный», но отравленный мозг не должен оставлять его больным.
        var healthy = target == BrainType.Chat ? _chatBrain.IsHealthy : _gameBrain.IsHealthy;
        if (_loadedBrain == target && healthy) return;
        if (_loadedBrain == BrainType.Game) await _gameBrain.UnloadAsync(ct).ConfigureAwait(false);
        else if (_loadedBrain == BrainType.Chat) await _chatBrain.UnloadAsync(ct).ConfigureAwait(false);
        lock (_stateLock) { _loadedBrain = null; }

        if (target == BrainType.Chat)
        {
            if (_chatBrain.IsHealthy) await _chatBrain.InitializeAsync(ct).ConfigureAwait(false);
            else await _chatBrain.SoftRestartAsync(ct).ConfigureAwait(false);
        }
        else
        {
            if (_gameBrain.IsHealthy) await _gameBrain.InitializeAsync(ct).ConfigureAwait(false);
            else await _gameBrain.SoftRestartAsync(ct).ConfigureAwait(false);
        }

        lock (_stateLock) { _loadedBrain = target; }
        _logger.LogInformation("Swap: загружен {Brain}", target);
    }

    private async Task RunLaneAsync(BrainType lane, CancellationToken ct)
    {
        var l = _lanes[lane];
        var ttl = TimeSpan.FromMilliseconds(Math.Max(1000, _settings.Game.DecisionTtlMs));

        while (!ct.IsCancellationRequested)
        {
            WorkItem? item = null;
            foreach (var q in l.Queues)
                if (q.Reader.TryRead(out var got)) { item = got; break; }

            if (item == null)
            {
                try
                {
                    var waits = l.Queues.Select(q => q.Reader.WaitToReadAsync(ct).AsTask()).ToArray();
                    await Task.WhenAny(waits).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                continue;
            }

            if (Interlocked.CompareExchange(ref item.Superseded, 0, 0) == 1)
            {
                item.Source.TrySetCanceled();
                continue;
            }

            if (lane == BrainType.Game && DateTime.UtcNow - item.EnqueuedAtUtc > ttl)
            {
                _logger.LogDebug("GameLane: решение устарело (TTL {Ttl} мс) — в мод не отправляется", ttl.TotalMilliseconds);
                item.Source.TrySetCanceled();
                continue;
            }

            try
            {
                await ExecuteAsync(lane, item, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { item.Source.TrySetCanceled(); }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Ошибка выполнения задачи полосы {Lane}", lane);
                item.Source.TrySetException(ex);
            }
            finally
            {
                if (lane == BrainType.Game)
                    lock (_stateLock) { if (ReferenceEquals(l.PendingGame, item)) l.PendingGame = null; }
            }
        }
    }

    private async Task ExecuteAsync(BrainType lane, WorkItem item, CancellationToken ct)
    {
        await EnsureResidencyAsync(ct).ConfigureAwait(false);
        var l = _lanes[lane];

        if (_residency == ResidencyMode.Dual)
        {
            // Параллельно между полосами, последовательно внутри полосы.
            await l.Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                lock (_stateLock) { _loadedBrain = lane; }
                await item.Body(ct).ConfigureAwait(false);
            }
            finally { l.Gate.Release(); }
            return;
        }

        await _swapGate.WaitAsync(ct).ConfigureAwait(false);
        CancellationTokenSource? linked = null;
        try
        {
            await EnsureBrainUnsafeAsync(lane, ct).ConfigureAwait(false);
            linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (lane == BrainType.Game) _activeGameCts = linked;
            await item.Body(linked.Token).ConfigureAwait(false);
        }
        finally
        {
            if (lane == BrainType.Game) _activeGameCts = null;
            linked?.Dispose();
            _swapGate.Release();
        }
    }

    public void Dispose()
    {
        try
        {
            _cts.Cancel();
            foreach (var lane in _lanes.Values)
            {
                foreach (var q in lane.Queues)
                {
                    q.Writer.TryComplete();
                    while (q.Reader.TryRead(out var item)) item.Source.TrySetCanceled();
                }
            }
            Task.WaitAll(_workers.ToArray(), TimeSpan.FromSeconds(3));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Ошибка завершения Orchestrator.");
        }
        finally
        {
            _cts.Dispose();
            _swapGate.Dispose();
            _residencyGate.Dispose();
            foreach (var lane in _lanes.Values) lane.Gate.Dispose();
        }
    }
}
