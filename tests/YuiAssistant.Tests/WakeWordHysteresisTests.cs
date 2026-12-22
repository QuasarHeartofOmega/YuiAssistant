using System;
using Xunit;
using YuiAssistant.Core.Voice;

namespace YuiAssistant.Tests;

/// <summary>P1.4 п.3: гистерезис wake-word. Тесты добавлены, но НЕ запускались.</summary>
public sealed class WakeWordHysteresisTests
{
    private static readonly DateTime T0 = new(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void SingleHit_DoesNotActivate()
    {
        var h = new WakeWordHysteresis(activateHits: 2, releaseMs: 1500);
        Assert.False(h.Register(true, T0));
        Assert.False(h.IsActive);
    }

    [Fact]
    public void ConsecutiveHits_Activate()
    {
        var h = new WakeWordHysteresis(2, 1500);
        h.Register(true, T0);
        Assert.True(h.Register(true, T0.AddMilliseconds(200)));
    }

    [Fact]
    public void NonConsecutiveHits_DoNotActivate()
    {
        var h = new WakeWordHysteresis(2, 1500);
        h.Register(true, T0);
        h.Register(false, T0.AddMilliseconds(100));
        Assert.False(h.Register(true, T0.AddMilliseconds(200)));
    }

    [Fact]
    public void StaysActive_WithinRelease()
    {
        var h = new WakeWordHysteresis(1, 1500);
        h.Register(true, T0);
        Assert.True(h.Register(false, T0.AddMilliseconds(1000)));
    }

    [Fact]
    public void Releases_AfterCooldown()
    {
        var h = new WakeWordHysteresis(1, 1500);
        h.Register(true, T0);
        Assert.False(h.Register(false, T0.AddMilliseconds(1600)));
    }

    [Fact]
    public void Reset_Clears()
    {
        var h = new WakeWordHysteresis(1, 1500);
        h.Register(true, T0);
        h.Reset();
        Assert.False(h.IsActive);
    }
}
