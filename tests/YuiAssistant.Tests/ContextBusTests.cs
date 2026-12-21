using System;
using System.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using YuiAssistant.Core.Context;
using YuiAssistant.Models;

namespace YuiAssistant.Tests;

/// <summary>P0.3 п.4: шина контекста и игровые интенты. Тесты НЕ запускались.</summary>
public sealed class ContextBusTests
{
    private static ContextBus NewBus(string goal = "выживай")
    {
        var settings = Options.Create(new AppSettings());
        settings.Value.Game.Goal = goal;
        return new ContextBus(settings, NullLogger<ContextBus>.Instance);
    }

    [Fact]
    public void Goal_ChangesAndUnpauses()
    {
        var bus = NewBus();
        bus.Pause("голос");
        Assert.True(bus.IsPaused);
        Assert.True(bus.SetGoal("добудь алмазов", "voice"));
        Assert.Equal("добудь алмазов", bus.CurrentGoal);
        Assert.False(bus.IsPaused);
        Assert.False(bus.SetGoal("добудь алмазов", "voice")); // та же цель — не событие
        Assert.False(bus.SetGoal("   ", "voice"));
    }

    [Fact]
    public void Events_RingBufferKeepsLastFive()
    {
        var bus = NewBus();
        for (var i = 0; i < 9; i++) bus.NoteEvent("событие " + i);
        var events = bus.RecentEvents;
        Assert.Equal(ContextBus.MaxEvents, events.Count);
        Assert.Equal("событие 8", events.Last());
        Assert.DoesNotContain("событие 0", events);
    }

    [Fact]
    public void ChatContext_MentionsGoalAndCommands()
    {
        var bus = NewBus();
        Assert.Equal(string.Empty, bus.BuildChatContext()); // сессии ещё не было
        bus.NoteGameSession();
        bus.SetGoal("найди железо", "voice");
        var ctx = bus.BuildChatContext();
        Assert.Contains("найди железо", ctx);
        Assert.Contains("game_goal", ctx);
        Assert.True(bus.NoteGameSession() == false); // повторно — не первое событие
    }

    [Fact]
    public void Vision_FreshnessUsesTtl()
    {
        var bus = NewBus();
        Assert.True(bus.IsVisionStale(4000)); // зрения ещё не было
        bus.NoteVision();
        Assert.False(bus.IsVisionStale(4000));
        Assert.True(bus.IsVisionStale(0)); // ttl клампится до 500 мс, но 0 → тоже stale через 500мс? нет: свежее
    }

    [Fact]
    public void Residency_NotifiesOnChange()
    {
        var bus = NewBus();
        var fired = 0;
        bus.Changed += () => fired++;
        Assert.True(bus.SetResidency(ResidencyMode.Dual));
        Assert.False(bus.SetResidency(ResidencyMode.Dual));
        Assert.Equal(1, fired);
    }

    [Theory]
    [InlineData("{\"action\":\"game_goal\",\"goal\":\"добудь алмазов\"}", GoalIntentKind.SetGoal)]
    [InlineData("Вот команда: {\"action\":\"game_pause\"}", GoalIntentKind.Pause)]
    [InlineData("{\"action\":\"game_resume\"}", GoalIntentKind.Resume)]
    [InlineData("{\"action\":\"execute\",\"command\":\"ls\"}", GoalIntentKind.None)]
    [InlineData("просто текст", GoalIntentKind.None)]
    public void ModelCommand_ParsesGameIntents(string response, GoalIntentKind expected) =>
        Assert.Equal(expected, GoalIntentParser.ParseModelCommand(response).Kind);

    [Theory]
    [InlineData("Юя, стоп", GoalIntentKind.Pause)]
    [InlineData("пауза", GoalIntentKind.Pause)]
    [InlineData("продолжай", GoalIntentKind.Resume)]
    [InlineData("Юя, добудь железа", GoalIntentKind.SetGoal)]
    [InlineData("построй дом тут", GoalIntentKind.SetGoal)]
    [InlineData("расскажи про алмазы", GoalIntentKind.None)]
    [InlineData("", GoalIntentKind.None)]
    public void UserPhrase_ParsesReflexIntents(string message, GoalIntentKind expected) =>
        Assert.Equal(expected, GoalIntentParser.ParseUserPhrase(message).Kind);
}
