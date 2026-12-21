using System;
using System.IO;
using System.Linq;
using Xunit;
using YuiAssistant.Core.Game;

namespace YuiAssistant.Tests;

/// <summary>P1.3: прогрессия, память мира, перепланирование. Тесты НЕ запускались.</summary>
public sealed class StrategistTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "yui-world-" + Guid.NewGuid().ToString("N"));

    public StrategistTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }

    [Fact]
    public void Progression_PicksNextFeasibleNode()
    {
        var first = ProgressionTree.Next(_ => false);
        Assert.Equal("wood", first!.Id);
        var afterWood = ProgressionTree.Next(_ => false, new[] { "wood" });
        Assert.Equal("bench", afterWood!.Id);
        var dragon = ProgressionTree.Next(_ => true, ProgressionTree.Nodes.Take(14).Select(n => n.Id).ToArray());
        Assert.Equal("dragon", dragon!.Id);
        Assert.Null(ProgressionTree.Next(_ => true, ProgressionTree.Nodes.Select(n => n.Id).ToArray()));
    }

    [Fact]
    public void WorldMemory_PersistsAndSummarizes()
    {
        var m = new WorldMemoryService(_dir);
        m.Bind("world-1");
        m.AddPoi("база", "home", new[] { 100, 64, -37 });
        m.AddPoi("железо", "mine", new[] { 140, 30, -20 });
        m.AddBreadcrumb(new[] { 101, 63, -37 });
        m.NoteDeath(new[] { 120, 20, -10 }, "лава");

        var reloaded = new WorldMemoryService(_dir);
        reloaded.Bind("world-1");
        Assert.NotNull(reloaded.Home);
        Assert.Equal(2, reloaded.Pois.Count);
        var summary = reloaded.Summary(new double[] { 100, 64, -37 }, "железо");
        Assert.Contains("дом", summary);
        Assert.Contains("последняя смерть", summary);
        Assert.Contains("хлебные крошки", summary);
    }

    [Fact]
    public void Nether_MapsOneToEight()
    {
        Assert.Equal(new[] { 80, 64, -80 }, WorldMemoryService.NetherToOverworld(new[] { 10, 64, -10 }));
        Assert.Equal(new[] { 10, 64, -10 }, WorldMemoryService.OverworldToNether(new[] { 80, 64, -80 }));
    }

    [Fact]
    public void ReturnBudget_RequiresSuppliesForFarGoals()
    {
        Assert.True(WorldMemoryService.HasReturnSupplies(150, 0, 0, 0));
        Assert.False(WorldMemoryService.HasReturnSupplies(1000, 2, 2, 0.1));
        Assert.True(WorldMemoryService.HasReturnSupplies(1000, 8, 20, 0.5));
    }

    [Fact]
    public void Planner_ReplansAfterThreeFailures_AndThrottlesComments()
    {
        var planner = new GoalPlanner(new WorldMemoryService(_dir));
        Assert.False(planner.NoteResult("mine", "failed", "no_tool", out _));
        Assert.False(planner.NoteResult("mine", "failed", "no_tool", out _));
        Assert.True(planner.NoteResult("mine", "failed", "no_tool", out var hint));
        Assert.Contains("смени тактику", hint);
        Assert.False(planner.NoteResult("mine", "failed", "no_tool", out _));   // счётчик сброшен

        var now = DateTime.UtcNow;
        Assert.True(planner.ShouldCommentSuccess(now));
        Assert.False(planner.ShouldCommentSuccess(now.AddSeconds(10)));
        Assert.True(planner.ShouldCommentSuccess(now.AddSeconds(60)));
    }

    [Fact]
    public void Planner_DeathSetsRecoveryGoal()
    {
        var memory = new WorldMemoryService(_dir);
        var planner = new GoalPlanner(memory);
        var goal = planner.OnDeath(new[] { 120, 20, -10 }, "зомби", true);
        Assert.Contains("вернуться за вещами", goal);
        Assert.Single(memory.Deaths);
        planner.ClearRecovery();
        Assert.Null(planner.RecoveryGoal);
    }
}
