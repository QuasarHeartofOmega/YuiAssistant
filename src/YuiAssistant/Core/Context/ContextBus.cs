using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using YuiAssistant.Models;

namespace YuiAssistant.Core.Context;

/// <summary>
/// P0.3 п.4: общая шина контекста между мозгами. До неё Chat и Game жили раздельно:
/// голос не мог сменить цель игры, а Chat-мозг не знал, чем агент занят.
///
/// Шина хранит: текущую цель (меняется голосом), паузу, последние события агента,
/// свежесть зрения, факт игровой сессии и режим резидентности. Запись — из оркестатора,
/// игрового моста и UI; чтение — обоими мозгами. Событие Changed уведомляет UI.
/// Потокобезопасна:чтение и запись под одним замком, наружу отдаются снимки.
/// </summary>
public sealed class ContextBus
{
    /// <summary>Сколько последних событий агента держим для Chat-мозга.</summary>
    public const int MaxEvents = 5;

    private readonly object _gate = new();
    private readonly LinkedList<string> _events = new();
    private readonly ILogger<ContextBus> _logger;
    private string _goal;
    private bool _paused;
    private ResidencyMode _residency = ResidencyMode.Swap;
    private DateTime? _lastVisionUtc;
    private DateTime? _sessionStartedUtc;

    /// <summary>Любое изменение контекста (UI обновляет статус/цель).</summary>
    public event Action? Changed;

    public ContextBus(IOptions<AppSettings> settings, ILogger<ContextBus> logger)
    {
        _goal = settings.Value.Game.Goal;
        _logger = logger;
        Planner = new Core.Game.GoalPlanner(WorldMemory);
    }

    public string CurrentGoal { get { lock (_gate) return _goal; } }
    public bool IsPaused { get { lock (_gate) return _paused; } }
    public ResidencyMode Residency { get { lock (_gate) return _residency; } }
    public bool GameSessionActive { get { lock (_gate) return _sessionStartedUtc.HasValue; } }
    public DateTime? LastVisionUtc { get { lock (_gate) return _lastVisionUtc; } }

    public IReadOnlyList<string> RecentEvents
    {
        get { lock (_gate) return _events.ToArray(); }
    }

    /// <summary>Голос/модуль меняет цель. Пустая цель игнорируется.</summary>
    public bool SetGoal(string? goal, string source)
    {
        if (string.IsNullOrWhiteSpace(goal)) return false;
        lock (_gate)
        {
            if (string.Equals(_goal, goal.Trim(), StringComparison.Ordinal)) return false;
            _goal = goal.Trim();
            _paused = false;
            _events.AddLast($"цель: {_goal} ({source})");
            Trim();
        }
        _logger.LogInformation("ContextBus: цель обновлена ({Source}): {Goal}", source, goal);
        Changed?.Invoke();
        return true;
    }

    public bool Pause(string reason)
    {
        lock (_gate)
        {
            if (_paused) return false;
            _paused = true;
            _events.AddLast("пауза: " + reason);
            Trim();
        }
        _logger.LogInformation("ContextBus: игра на паузе ({Reason})", reason);
        Changed?.Invoke();
        return true;
    }

    public bool Resume(string reason)
    {
        lock (_gate)
        {
            if (!_paused) return false;
            _paused = false;
            _events.AddLast("продолжение: " + reason);
            Trim();
        }
        _logger.LogInformation("ContextBus: игра продолжена ({Reason})", reason);
        Changed?.Invoke();
        return true;
    }

    /// <summary>P1.3: память мира и планировщик прогрессии (переживают смерть и перезапуск).</summary>
    public Core.Game.WorldMemoryService WorldMemory { get; } = new();
    public Core.Game.GoalPlanner Planner { get; }

    private readonly HashSet<string> _completedNodes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _skillById = new(StringComparer.Ordinal);

    public IReadOnlyCollection<string> CompletedNodes { get { lock (_gate) return _completedNodes.ToArray(); } }

    public void MarkNodeCompleted(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        lock (_gate) { _completedNodes.Add(id); }
        NoteEvent($"прогресс: узел {id} закрыт");
    }

    /// <summary>P1.3: связываем id действия с навыком, чтобы результаты кормили планировщик.</summary>
    public void NoteSkillIssued(string id, string skill, string reasoning)
    {
        lock (_gate) { _skillById[id] = skill; }
        Planner.NoteDecision(skill, reasoning);
    }

    /// <summary>P1.1: каталог навыков/реестры мода из /v2/hello (легенда для промпта).</summary>
    public Core.Game.SkillCatalog Catalog { get; } = new();

    private readonly LinkedList<string> _results = new();
    private int _skillsDone, _skillsFailed;

    /// <summary>P1.1: статистика навыков — сколько выполнено/провалено.</summary>
    public (int Done, int Failed) SkillStats { get { lock (_gate) return (_skillsDone, _skillsFailed); } }

    /// <summary>P1.1: последние результаты действий для промпта стратега.</summary>
    public IReadOnlyList<string> RecentResults { get { lock (_gate) return _results.ToArray(); } }

    /// <summary>P1.1: ключ персистентной памяти мира.</summary>
    public string WorldId { get { lock (_gate) return Catalog.WorldId; } }

    public void SetModCatalog(ModHelloDto hello)
    {
        Catalog.Apply(hello);
        WorldMemory.Bind(hello.WorldId);
        NoteEvent($"мод подключён: {hello.ModVersion}, навыков {Catalog.SkillNames.Count}");
        _logger.LogInformation("ContextBus: каталог мода принят (world={World}, навыков {Count})", hello.WorldId, Catalog.SkillNames.Count);
    }

    /// <summary>P1.1: событие мода — немедленная побудка стратега и запись в контекст.</summary>
    public void NoteModEvent(string type, string summary)
    {
        NoteEvent($"{type}: {summary}");
        // P1.3: смерть запоминается в памяти мира и ставит цель возврата за вещами.
        if (type == "death")
        {
            var pos = new[] { 0, 0, 0 };
            var goal = Planner.OnDeath(pos, summary, safeToReturn: true);
            SetGoal(goal, "death-recovery");
        }
        if (type is "death" or "low_health" or "tool_broken")
            _logger.LogWarning("ContextBus: критическое событие мода {Type} — {Summary}", type, summary);
    }

    /// <summary>P1.1: результат действия — замыкание цикла, идёт в следующий промпт.</summary>
    public void NoteSkillResult(string id, string status, string reason)
    {
        string skill;
        lock (_gate)
        {
            if (status == "done") _skillsDone++;
            else if (status == "failed") _skillsFailed++;
            if (status != "progress")
            {
                _results.AddLast(string.IsNullOrWhiteSpace(reason) ? $"{id}: {status}" : $"{id}: {status} ({reason})");
                while (_results.Count > MaxEvents) _results.RemoveFirst();
            }
            skill = _skillById.TryGetValue(id, out var s) ? s : id;
        }
        // P1.3: серия неудач одного навыка → перепланирование, узел прогрессии закрывается по done.
        if (Planner.NoteResult(skill, status, reason, out var hint))
        {
            NoteEvent("перепланирование: " + hint);
            _logger.LogWarning("ContextBus: {Hint}", hint);
        }
        Changed?.Invoke();
    }

    /// <summary>P1.1: хвост результатов для промпта («mine iron_ore failed: no_tool → сначала кирка»).</summary>
    public string BuildResultsContext()
    {
        lock (_gate)
        {
            if (_results.Count == 0) return string.Empty;
            return "Последние результаты действий: " + string.Join(" | ", _results) +
                   ". Учти причины неудач: не повторяй действие, пока не устранена причина.";
        }
    }

    /// <summary>Событие агента для Chat-мозга («нашла железо», «умерла», «крафтит кирку»).</summary>
    public void NoteEvent(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        lock (_gate)
        {
            _events.AddLast(text.Trim());
            Trim();
        }
        Changed?.Invoke();
    }

    public void NoteVision()
    {
        lock (_gate) { _lastVisionUtc = DateTime.UtcNow; }
    }

    /// <summary>Первый /state игровой сессии: true только один раз за сессию.</summary>
    public bool NoteGameSession()
    {
        lock (_gate)
        {
            if (_sessionStartedUtc.HasValue) return false;
            _sessionStartedUtc = DateTime.UtcNow;
            _events.AddLast("игровая сессия начата");
            Trim();
        }
        Changed?.Invoke();
        return true;
    }

    public bool SetResidency(ResidencyMode mode)
    {
        lock (_gate)
        {
            if (_residency == mode) return false;
            _residency = mode;
        }
        _logger.LogInformation("ContextBus: резидентность {Mode}", mode);
        Changed?.Invoke();
        return true;
    }

    /// <summary>Зрение устарело (P0.3: свежесть vision) — в промпт уходит явная пометка.</summary>
    public bool IsVisionStale(int ttlMs)
    {
        lock (_gate)
        {
            if (!_lastVisionUtc.HasValue) return true;
            return (DateTime.UtcNow - _lastVisionUtc.Value).TotalMilliseconds > Math.Max(500, ttlMs);
        }
    }

    /// <summary>Дополнение к контексту Chat-мозга: цель, пауза, чем занят агент.</summary>
    public string BuildChatContext()
    {
        string goal; bool paused; string[] events; ResidencyMode mode; bool session;
        lock (_gate)
        {
            goal = _goal; paused = _paused; events = _events.ToArray(); mode = _residency;
            session = _sessionStartedUtc.HasValue;
        }
        if (!session && events.Length == 0) return string.Empty;

        var sb = new StringBuilder();
        sb.Append("[Игра] цель: ").Append(goal);
        sb.Append(paused ? " (ПАУЗА по команде пользователя)" : " (агент работает)");
        sb.Append("; резидентность: ").Append(mode);
        if (events.Length > 0) sb.Append("; последние события: ").Append(string.Join(" | ", events));
        sb.Append(". Если пользователь просит сменить цель/остановить/продолжить игру — верни JSON ")
          .Append("{\"action\":\"game_goal\",\"goal\":\"...\"} либо {\"action\":\"game_pause\"} / {\"action\":\"game_resume\"}.");
        return sb.ToString();
    }

    /// <summary>Дополнительные поля payload игрового решения (цель/пауза/события/свежесть зрения).</summary>
    public object BuildGameExtras(int visionTtlMs)
    {
        lock (_gate)
        {
            return new
            {
                paused = _paused,
                recentEvents = _events.ToArray(),
                visionStale = !_lastVisionUtc.HasValue ||
                              (DateTime.UtcNow - _lastVisionUtc.Value).TotalMilliseconds > Math.Max(500, visionTtlMs)
            };
        }
    }

    private void Trim()
    {
        while (_events.Count > MaxEvents) _events.RemoveFirst();
    }
}
