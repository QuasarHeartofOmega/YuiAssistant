using System;
using System.Collections.Generic;
using YuiAssistant.Models;

namespace YuiAssistant.Services.GameControl;

public sealed record QueuedAction(long Id, GameActionDto Action, DateTime EnqueuedAtUtc);

/// <summary>
/// P0.4 п.3: очередь действий с id и TTL. Одиночный слот _latestAction молча терял команды,
/// когда новое решение приходило раньше, чем мод забирал предыдущее. Здесь команды
/// буферизуются, устаревшие по TTL отбрасываются явно (со счётчиком), переполнение видно.
/// </summary>
public sealed class ActionQueue
{
    private readonly object _gate = new();
    private readonly Queue<QueuedAction> _items = new();
    private long _nextId;

    public int Capacity { get; }
    public int TtlMs { get; }
    public int DroppedExpired { get; private set; }
    public int DroppedOverflow { get; private set; }

    public ActionQueue(int capacity = 16, int ttlMs = 10000)
    {
        Capacity = Math.Max(1, capacity);
        TtlMs = Math.Max(500, ttlMs);
    }

    public int Count { get { lock (_gate) return _items.Count; } }

    public long Enqueue(GameActionDto action)
    {
        lock (_gate)
        {
            var id = ++_nextId;
            _items.Enqueue(new QueuedAction(id, action, DateTime.UtcNow));
            while (_items.Count > Capacity)
            {
                _items.Dequeue();
                DroppedOverflow++;
            }
            return id;
        }
    }

    /// <summary>Ближайшее не устаревшее действие; устаревшие отбрасываются со счётчиком.</summary>
    public QueuedAction? Dequeue()
    {
        lock (_gate)
        {
            while (_items.Count > 0)
            {
                var item = _items.Dequeue();
                if ((DateTime.UtcNow - item.EnqueuedAtUtc).TotalMilliseconds > TtlMs)
                {
                    DroppedExpired++;
                    continue;
                }
                return item;
            }
            return null;
        }
    }
}
