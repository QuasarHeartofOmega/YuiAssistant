using System;
using System.Collections.Generic;
using System.Linq;
using YuiAssistant.Models;

namespace YuiAssistant.Services.GameControl;

/// <summary>
/// P1.1: очередь навыков для /v2/actions. Несколько queued-действий с id, приоритетом и TTL;
/// in-flight ids ждут /v2/result. Устаревшие не выдаются, отмена по /v2/control чистит очередь.
/// </summary>
public sealed class SkillQueue
{
    private readonly object _gate = new();
    private readonly List<SkillActionDto> _pending = new();
    private readonly HashSet<string> _inFlight = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _enqueuedAt = new(StringComparer.Ordinal);

    public int Capacity { get; }
    public int DroppedExpired { get; private set; }
    public int DroppedOverflow { get; private set; }
    public int Cancelled { get; private set; }

    public SkillQueue(int capacity = 32) => Capacity = Math.Max(1, capacity);

    public int PendingCount { get { lock (_gate) return _pending.Count; } }
    public int InFlightCount { get { lock (_gate) return _inFlight.Count; } }

    public void Enqueue(SkillActionDto action)
    {
        lock (_gate)
        {
            _pending.Add(action);
            _enqueuedAt[action.Id] = DateTime.UtcNow;
            while (_pending.Count > Capacity)
            {
                var dropped = _pending[0];
                _pending.RemoveAt(0);
                _enqueuedAt.Remove(dropped.Id);
                DroppedOverflow++;
            }
        }
    }

    /// <summary>Выдача моду: приоритетные первыми, устаревшие по TTL отбрасываются.</summary>
    public IReadOnlyList<SkillActionDto> Drain(int max = 8)
    {
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            var alive = new List<SkillActionDto>();
            foreach (var a in _pending)
            {
                var age = _enqueuedAt.TryGetValue(a.Id, out var t) ? (now - t).TotalMilliseconds : 0;
                if (age > Math.Max(500, a.TtlMs)) { DroppedExpired++; _enqueuedAt.Remove(a.Id); continue; }
                alive.Add(a);
            }
            _pending.Clear();
            var take = alive
                .OrderBy(a => a.Priority.Equals("high", StringComparison.OrdinalIgnoreCase) ? 0 :
                            a.Priority.Equals("low", StringComparison.OrdinalIgnoreCase) ? 2 : 1)
                .Take(Math.Max(1, max)).ToList();
            foreach (var a in take) _inFlight.Add(a.Id);
            foreach (var rest in alive.Except(take)) _pending.Add(rest);
            return take;
        }
    }

    public void Complete(string id)
    {
        lock (_gate) { _inFlight.Remove(id); _enqueuedAt.Remove(id); }
    }

    public int CancelAll()
    {
        lock (_gate)
        {
            var n = _pending.Count + _inFlight.Count;
            _pending.Clear();
            _inFlight.Clear();
            _enqueuedAt.Clear();
            Cancelled += n;
            return n;
        }
    }
}
