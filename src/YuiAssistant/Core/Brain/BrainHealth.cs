using System;
using System.Text.Json;

namespace YuiAssistant.Core.Brain;

public enum BrainFailureKind { None, Output, Native, Cancelled }

public readonly record struct RestartDecision(
    BrainFailureKind Kind, bool Retry, bool SoftRestart, bool HardRestart, bool Escalate, string Reason);

/// <summary>
/// P0.4 пп.1,2,5: здоровье мозга. Ключевое различие: ошибка ВЫВОДА (кривой JSON, вырожденный
/// текст) ≠ порча контекста. Раньше любой сбой ставил poisoned навсегда.
/// Политика: вывод → 1–2 retry без poison; нативный сбой → poison + soft-перезапуск,
/// повторный нативный → hard; отмена не считается ошибкой; серия неудач → эскалация
/// (пауза игры + голосовое уведомление).
/// </summary>
public sealed class BrainHealth
{
    public const int MaxOutputRetries = 2;
    public const int OutputStreakForSoftRestart = 3;
    public const int FailureStreakForEscalation = 5;

    private int _outputStreak;
    private int _failureStreak;
    private int _nativeStreak;

    public bool IsPoisoned { get; private set; }
    public int ConsecutiveFailures => _failureStreak;
    public int OutputStreak => _outputStreak;

    public static BrainFailureKind Classify(Exception? ex) => ex switch
    {
        null => BrainFailureKind.None,
        OperationCanceledException => BrainFailureKind.Cancelled,
        JsonException => BrainFailureKind.Output,
        FormatException => BrainFailureKind.Output,
        _ => BrainFailureKind.Native
    };

    public RestartDecision Register(Exception? ex)
    {
        var kind = Classify(ex);
        switch (kind)
        {
            case BrainFailureKind.Cancelled:
                // P0.4 п.2: отмена свопа/голоса — не ошибка модели и не Error в логе.
                return new RestartDecision(kind, false, false, false, false, "cancelled");

            case BrainFailureKind.Output:
                _outputStreak++;
                _failureStreak++;
                var soft = _outputStreak >= OutputStreakForSoftRestart;
                return new RestartDecision(kind, _outputStreak <= MaxOutputRetries, soft, false,
                    _failureStreak >= FailureStreakForEscalation,
                    soft ? "output-degenerate-streak" : "output-parse-retry");

            case BrainFailureKind.Native:
                _nativeStreak++;
                _failureStreak++;
                _outputStreak = 0;
                IsPoisoned = true;
                var hard = _nativeStreak >= 2;
                return new RestartDecision(kind, false, !hard, hard,
                    _failureStreak >= FailureStreakForEscalation,
                    hard ? "native-failure-repeat" : "native-failure");

            default:
                return new RestartDecision(BrainFailureKind.None, false, false, false, false, "none");
        }
    }

    public void RegisterSuccess()
    {
        _outputStreak = 0;
        _failureStreak = 0;
        _nativeStreak = 0;
        IsPoisoned = false;
    }

    /// <summary>После успешного soft/hard-перезапуска контекст снова считается здоровым.</summary>
    public void MarkRecovered()
    {
        IsPoisoned = false;
        _nativeStreak = 0;
    }
}
