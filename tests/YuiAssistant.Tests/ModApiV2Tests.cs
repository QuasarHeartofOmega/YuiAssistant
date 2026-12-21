using System.Collections.Generic;
using System.Text.Json;
using Xunit;
using YuiAssistant.Core.Game;
using YuiAssistant.Models;
using YuiAssistant.Services.GameControl;

namespace YuiAssistant.Tests;

/// <summary>P1.1: контракт v2, каталог навыков, очередь и сцена словами. Тесты НЕ запускались.</summary>
public sealed class ModApiV2Tests
{
    private static SkillCatalog Catalog()
    {
        var c = new SkillCatalog();
        c.Apply(new ModHelloDto
        {
            ModVersion = "0.1",
            WorldId = "world-1",
            BlockRegistry = new Dictionary<int, string> { [14] = "minecraft:iron_ore" },
            Skills = new List<ModSkillDto>
            {
                new() { Name = "mine", Params = new List<string> { "block", "count" } },
                new() { Name = "eat" }
            }
        });
        return c;
    }

    [Fact]
    public void Catalog_ValidatesSkillAndParams()
    {
        var c = Catalog();
        var ps = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("{\"block\":\"minecraft:iron_ore\",\"count\":8}")!;
        Assert.True(c.Validate(new SkillActionDto { Skill = "mine", Params = ps }, out _));
        Assert.False(c.Validate(new SkillActionDto { Skill = "mine" }, out var missing));
        Assert.Contains("missing-params", missing);
        Assert.False(c.Validate(new SkillActionDto { Skill = "fly" }, out var unknown));
        Assert.Contains("unknown-skill", unknown);
        Assert.Equal("minecraft:iron_ore", c.BlockName(14));
        Assert.Contains("mine(block,count)", c.BuildLegend());
    }

    [Fact]
    public void Scene_IsWordsNotVoxels()
    {
        var state = new SmartStateV2Dto
        {
            Health = 18, Food = 16, LightLevel = 14, Position = new double[] { 102, 64, -37 },
            Equipped = new EquippedDto { Main = "каменная кирка" },
            Inventory = new List<InventorySlotDto>
            {
                new() { Name = "каменная кирка", Count = 1, Durability = 0.4 },
                new() { Name = "доски", Count = 12 }
            }
        };
        var vision = new GameVisionV2Dto
        {
            Raycast = new NamedBlockDto { Name = "iron_ore", Pos = new[] { 104, 63, -35 }, Distance = 3.2 },
            Dangers = new List<string> { "зомби в 7 блоках" }
        };
        var text = SceneNarrator.Describe(state, vision);
        Assert.Contains("Позиция [102,64,-37]", text);
        Assert.Contains("iron_ore", text);
        Assert.Contains("прочн. 40%", text);
        Assert.Contains("зомби", text);
    }

    [Fact]
    public void SkillQueue_PriorityTtlAndResults()
    {
        var q = new SkillQueue();
        q.Enqueue(new SkillActionDto { Id = "a1", Skill = "eat", Priority = "normal", TtlMs = 60000 });
        q.Enqueue(new SkillActionDto { Id = "a2", Skill = "flee", Priority = "high", TtlMs = 60000 });
        q.Enqueue(new SkillActionDto { Id = "old", Skill = "mine", TtlMs = 500 });
        System.Threading.Thread.Sleep(600);
        var drained = q.Drain();
        Assert.Equal("a2", drained[0].Id);
        Assert.Equal(1, q.DroppedExpired);
        Assert.Equal(2, q.InFlightCount);
        q.Complete("a2");
        Assert.Equal(1, q.InFlightCount);
        Assert.True(q.CancelAll() >= 1);
        Assert.Equal(0, q.PendingCount);
    }

    [Fact]
    public void Dtos_RoundTripJsonNames()
    {
        var state = new SmartStateV2Dto { Health = 18, Inventory = { new InventorySlotDto { Slot = 0, Name = "доски", Count = 12 } } };
        var json = JsonSerializer.Serialize(state);
        Assert.Contains("max_hp", json);
        Assert.Contains("count", json);
        var back = JsonSerializer.Deserialize<SmartStateV2Dto>(json)!;
        Assert.Equal(18, back.Health);
        Assert.Single(back.Inventory);
        var result = JsonSerializer.Deserialize<SkillResultDto>("{\"id\":\"a1\",\"status\":\"failed\",\"reason\":\"no_tool\"}")!;
        Assert.Equal("no_tool", result.Reason);
    }
}
