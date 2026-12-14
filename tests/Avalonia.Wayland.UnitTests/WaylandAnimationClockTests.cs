using System;
using System.Threading;
using Avalonia.Wayland.Server;
using Xunit;

namespace Avalonia.Wayland.UnitTests;

public class WaylandAnimationClockTests
{
    [Fact]
    public void NoRequestLeavesTheWorkerAsleep()
    {
        var clock = new WaylandAnimationClock();
        Assert.Equal(Timeout.Infinite, clock.GetTimeoutMs(TimeSpan.Zero));
        Assert.False(clock.IsDue(TimeSpan.FromDays(1)));
    }

    [Theory]
    [InlineData(60000, 17)]
    [InlineData(165000, 7)]
    [InlineData(0, 17)]
    public void DispatchingOtherEventsDoesNotPostponeTheNextTick(int refreshMilliHz, int timeout)
    {
        var clock = new WaylandAnimationClock();
        var start = TimeSpan.FromSeconds(1);
        clock.RequestTick(start, refreshMilliHz);
        Assert.Equal(timeout, clock.GetTimeoutMs(start));
        var almost = start + TimeSpan.FromMilliseconds(timeout - 1);
        Assert.Equal(1, clock.GetTimeoutMs(almost));
        Assert.False(clock.IsDue(almost));
        var elapsed = start + TimeSpan.FromMilliseconds(timeout);
        Assert.True(clock.IsDue(elapsed));
        Assert.Equal(0, clock.GetTimeoutMs(elapsed));
    }

    [Fact]
    public void EarliestOutputDeadlineWinsRegardlessOfOrder()
    {
        var clock = new WaylandAnimationClock();
        clock.RequestTick(TimeSpan.Zero, 60000);
        clock.RequestTick(TimeSpan.Zero, 120000);
        clock.RequestTick(TimeSpan.Zero, 50000);
        Assert.Equal(9, clock.GetTimeoutMs(TimeSpan.Zero));
    }
}
