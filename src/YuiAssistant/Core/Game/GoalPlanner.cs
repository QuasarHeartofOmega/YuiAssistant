using System;
using System.Collections.Generic;
using System.Linq;

namespace YuiAssistant.Core.Game;

/// <summary>
/// P1.3 пп.2,4,5,7: планировщик поверх дерева прогрессии и памяти мира.
/// Перепланирование при серии неудач, смерть → «вернуться за вещами», гарантии навигации
/// (якорь дома, бюджет возвращения), троттлинг голосовых комментариев об успехах.
/// </summary>
public sealed class GoalPlanner
{
    public const int FailuresBeforeReplan = 3;
    private static readonly TimeSpan CommentThrottle = TimeSpan.FromSeconds(45);

    private readonly WorldMemoryService _memory;
    private readonly Dictionary<string, int> _failStreak = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _recentDecisions = new();
    private DateTime _lastCommentUtc = DateTime.MinValue;

    public GoalPlanner(WorldMemoryService memory) => _memory = memory;

    public string? RecoveryGoal { get; private set; }
    public IReadOnlyList<string> RecentDecisions => _recentDecisions.ToArray();

    public void NoteDecision(string skill, string reasoning)
    {
        _recentDecisions.Add($"{skill}: {reasoning}");
        while (_recentDecisions.Count > 5) _recentDecisions.RemoveAt(0);
    }

    /// <summary>N подряд failed одного навыка → смена тактики.</summary>
    public bool NoteResult(string skill, string status, string reason, out string replanHint)
    {
        replanHint = string.Empty;
        if (status == "done") { _failStreak[skill] = 0; return false; }
        if (status != "failed") return false;

        _failStreak[skill] = _failStreak.TryGetValue(skill, out var n) ? n + 1 : 1;
        if (_failStreak[skill] < FailuresBeforeReplan) return false;

        _failStreak[skill] = 0;
        replanHint = $"{skill} провалился {FailuresBeforeReplan} раза подряд ({reason}) — смени тактику: другой маршрут/ресурс либо попроси помощи у пользователя голосом";
        return true;
    }

    /// <summary>Смерть: запоминаем место и ставим цель возврата, если он безопасен.</summary>
    public string OnDeath(int[] pos, string cause, bool safeToReturn)
    {
        _memory.NoteDeath(pos, cause);
        RecoveryGoal = safeToReturn
            ? $"вернуться за вещами на [{string.Join(",", pos)}] (умерла: {cause}), затем продолжить прогрессию"
            : "сначала экипироваться и поесть, потом вернуться за вещами";
        return RecoveryGoal;
    }

    public void ClearRecovery() => RecoveryGoal = null;

    /// <summary>Текущий узел прогрессии по наличию предметов/закрытым узлам.</summary>
    public ProgressionNode? CurrentNode(Func<string, bool> satisfied, IReadOnlyCollection<string>? completed = null) =>
        ProgressionTree.Next(satisfied, completed);

    /// <summary>Голосовой комментарий об успехе — не чаще раза в 45 с.</summary>
    public bool ShouldCommentSuccess(DateTime nowUtc)
    {
        if (nowUtc - _lastCommentUtc < CommentThrottle) return false;
        _lastCommentUtc = nowUtc;
        return true;
    }

    /// <summary>Контекст планировщика для промпта: узел, память, последние решения, восстановление.</summary>
    public string BuildContext(double[] pos, string goal, Func<string, bool> satisfied, IReadOnlyCollection<string>? completed = null)
    {
        var node = CurrentNode(satisfied, completed);
        var parts = new List<string> { ProgressionTree.Describe(node), _memory.Summary(pos, goal) };
        if (!string.IsNullOrEmpty(RecoveryGoal)) parts.Add("Приоритет: " + RecoveryGoal);
        if (_recentDecisions.Count > 0) parts.Add("Недавние решения: " + string.Join(" | ", _recentDecisions));
        var home = _memory.Home;
        if (home != null) parts.Add($"Якорь дома: [{string.Join(",", home)}] — goto home доступен всегда");
        return string.Join("\n", parts);
    }
}
