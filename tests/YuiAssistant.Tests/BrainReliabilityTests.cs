using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Xunit;
using YuiAssistant.Core.Brain;

namespace YuiAssistant.Tests;

/// <summary>P0.4: надёжность мозгов. Тесты добавлены, но НЕ запускались.</summary>
public sealed class BrainReliabilityTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "yui-transcript-" + Guid.NewGuid().ToString("N") + ".json");

    public void Dispose() { if (File.Exists(_path)) File.Delete(_path); }

    [Fact]
    public void ParseError_RetriesWithoutPoison()
    {
        var health = new BrainHealth();
        var d1 = health.Register(new JsonException("кривой JSON"));
        Assert.Equal(BrainFailureKind.Output, d1.Kind);
        Assert.True(d1.Retry);
        Assert.False(health.IsPoisoned);
        var d2 = health.Register(new JsonException("снова"));
        Assert.True(d2.Retry);
        var d3 = health.Register(new JsonException("третий раз"));
        Assert.True(d3.SoftRestart);
        Assert.False(d3.HardRestart);
        Assert.False(health.IsPoisoned);
    }

    [Fact]
    public void NativeError_PoisonsThenSoftThenHard()
    {
        var health = new BrainHealth();
        var d1 = health.Register(new InvalidOperationException("native"));
        Assert.True(health.IsPoisoned);
        Assert.True(d1.SoftRestart);
        Assert.False(d1.HardRestart);
        var d2 = health.Register(new InvalidOperationException("again"));
        Assert.True(d2.HardRestart);
        health.MarkRecovered();
        Assert.False(health.IsPoisoned);
    }

    [Fact]
    public void Cancellation_IsNotFailure()
    {
        var health = new BrainHealth();
        var d = health.Register(new OperationCanceledException());
        Assert.Equal(BrainFailureKind.Cancelled, d.Kind);
        Assert.False(d.Retry);
        Assert.False(d.SoftRestart);
        Assert.Equal(0, health.ConsecutiveFailures);
        Assert.False(health.IsPoisoned);
    }

    [Fact]
    public void Escalation_AfterFiveFailures_AndSuccessResets()
    {
        var health = new BrainHealth();
        RestartDecision last = default;
        for (var i = 0; i < 5; i++) last = health.Register(new JsonException("мусор"));
        Assert.True(last.Escalate);
        health.RegisterSuccess();
        Assert.Equal(0, health.ConsecutiveFailures);
        Assert.False(health.Register(new JsonException("x")).Escalate);
    }

    [Fact]
    public void Watchdog_DetectsDegenerateOutput()
    {
        Assert.True(OutputWatchdog.Inspect("").Degenerate);
        Assert.True(OutputWatchdog.Inspect("привет <|im_end|>").Degenerate);
        Assert.True(OutputWatchdog.Inspect(string.Join(" ", Enumerable.Repeat("я иду домой", 6))).Degenerate);
        Assert.True(OutputWatchdog.Inspect("This is a long english answer that should not appear in russian output").Degenerate);
        Assert.False(OutputWatchdog.Inspect("Привет! Я нашла железо рядом с базой.").Degenerate);
        Assert.True(OutputWatchdog.Inspect("не json", expectJson: true).Degenerate);
        Assert.False(OutputWatchdog.Inspect("{\"action\":\"mine\"}", expectJson: true).Degenerate);
    }

    [Fact]
    public void Transcript_SurvivesRestartAndPersist()
    {
        var t = new ConversationTranscript(6, _path);
        t.Append("user", "привет");
        t.Append("assistant", "здравствуй");
        t.Append("user", "что ты делаешь?");
        t.Append("assistant", "добываю железо");

        var restored = new ConversationTranscript(6, _path);
        restored.Load();
        Assert.Equal(4, restored.Count);
        Assert.Equal("добываю железо", restored.Snapshot().Last().Text);

        for (var i = 0; i < 10; i++) t.Append("user", "реплика " + i);
        Assert.Equal(6, t.Count); // кольцо
    }

    [Fact]
    public void Replay_FitsBudgetAndKeepsLastPair()
    {
        var t = new ConversationTranscript(20);
        for (var i = 0; i < 10; i++) t.Append(i % 2 == 0 ? "user" : "assistant", new string('я', 40));
        var selected = t.SelectForReplay(s => s.Length / 2, 60);
        Assert.True(selected.Count >= 2);
        Assert.Equal("assistant", selected.Last().Role);
        Assert.True(selected.Count < 10);
    }
}
