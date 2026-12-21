using Xunit;
using YuiAssistant.Core.Hardware;
using YuiAssistant.Models;

namespace YuiAssistant.Tests;

/// <summary>
/// P0.3 п.1: авторезидентность. Тесты добавлены, но НЕ запускались (прогон — в конце проекта).
/// Цифры приближены к машине заказчика: RX590 8 ГБ, 32 ГБ RAM, 1.5B q4 + 3B q4.
/// </summary>
public sealed class ResidentPolicyTests
{
    private static ModelFootprint Chat(int ctx = 2048) => new("chat-1.5b", 950, ctx / 32.0, 120, ctx, 28);
    private static ModelFootprint Game(int ctx = 2048) => new("game-3b", 1900, ctx / 27.0, 180, ctx, 36);

    [Theory]
    [InlineData("Dual", ResidencyMode.Dual)]
    [InlineData("swap", ResidencyMode.Swap)]
    [InlineData("Auto", ResidencyMode.Auto)]
    [InlineData("", ResidencyMode.Auto)]
    [InlineData(null, ResidencyMode.Auto)]
    public void ParseMode_DefaultsToAuto(string? value, ResidencyMode expected) =>
        Assert.Equal(expected, ResidentPolicy.ParseMode(value));

    [Fact]
    public void Budget_UsesBusyShare_WhenMemoryIsOccupied()
    {
        // Игра запущена: свободно 6500 из 8192 → доля 0.5, резерв 512.
        var budget = ResidentPolicy.BudgetMb(6500, 8192, 0.7, 0.5, 0.7, 512);
        Assert.Equal(2738, budget, 3);
        // Простой: свободно 7800 из 8192 → доля 0.7.
        var idle = ResidentPolicy.BudgetMb(7800, 8192, 0.7, 0.5, 0.7, 512);
        Assert.Equal(4948, idle, 3);
        Assert.Equal(0, ResidentPolicy.BudgetMb(0, 8192, 0.7, 0.5, 0.7, 512));
    }

    [Fact]
    public void Gpu_Dual_WhenBothFit()
    {
        var d = ResidentPolicy.Decide(ResidencyMode.Auto, Chat(), Game(), 6000, 8000, false, 8, 32768);
        Assert.Equal(ResidencyMode.Dual, d.Mode);
        Assert.False(d.GamePartialOffload);
    }

    [Fact]
    public void Gpu_PartialOffload_OnRx590WithGameRunning()
    {
        // Бюджет 2738 MiB: обе целиком не влезают, но Chat целиком + Game частично — да.
        var d = ResidentPolicy.Decide(ResidencyMode.Auto, Chat(), Game(), 2738, 8000, false, 8, 32768,
            ctx => (Chat(ctx), Game(ctx)));
        Assert.Equal(ResidencyMode.Dual, d.Mode);
        Assert.True(d.GamePartialOffload);
        Assert.Contains("частичный оффлоад", d.Reason);
    }

    [Fact]
    public void Gpu_Swap_OnSmallVram()
    {
        var d = ResidentPolicy.Decide(ResidencyMode.Auto, Chat(), Game(), 900, 2000, false, 8, 32768,
            ctx => (Chat(ctx), Game(ctx)));
        Assert.Equal(ResidencyMode.Swap, d.Mode);
    }

    [Fact]
    public void Cpu_Dual_OnlyOnStrongMachine()
    {
        var dual = ResidentPolicy.Decide(ResidencyMode.Auto, Chat(), Game(), 0, 20000, true, 8, 32768);
        Assert.Equal(ResidencyMode.Dual, dual.Mode);

        var weakRam = ResidentPolicy.Decide(ResidencyMode.Auto, Chat(), Game(), 0, 4000, true, 8, 8192);
        Assert.Equal(ResidencyMode.Swap, weakRam.Mode);

        var fewCores = ResidentPolicy.Decide(ResidencyMode.Auto, Chat(), Game(), 0, 20000, true, 4, 32768);
        Assert.Equal(ResidencyMode.Swap, fewCores.Mode);
    }

    [Fact]
    public void ConfiguredMode_OverridesBudget()
    {
        var forcedDual = ResidentPolicy.Decide(ResidencyMode.Dual, Chat(), Game(), 100, 100, false, 2, 4096);
        Assert.Equal(ResidencyMode.Dual, forcedDual.Mode);
        var forcedSwap = ResidentPolicy.Decide(ResidencyMode.Swap, Chat(), Game(), 99999, 99999, false, 16, 65536);
        Assert.Equal(ResidencyMode.Swap, forcedSwap.Mode);
    }

    [Fact]
    public void ContextLadder_IsTriedBeforeGivingUp()
    {
        // Бюджет чуть меньше полного футпринта: урезание ctx должно спасти Dual.
        var full = Chat().TotalMb + Game().TotalMb;
        var d = ResidentPolicy.Decide(ResidencyMode.Auto, Chat(), Game(), full - 20, 8000, false, 8, 32768,
            ctx => (Chat(ctx), Game(ctx)));
        Assert.Equal(ResidencyMode.Dual, d.Mode);
        Assert.True(d.ChatCtx < 2048);
        Assert.False(d.GamePartialOffload);
    }
}
