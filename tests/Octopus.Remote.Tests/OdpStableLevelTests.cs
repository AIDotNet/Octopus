using Octopus.Remote.Desktop.Odp;
using Xunit;

namespace Octopus.Remote.Tests;

public sealed class OdpStableLevelTests
{
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(100);

    [Fact]
    public void Update_FlickeringAroundAThreshold_NeverChangesTheLevel()
    {
        var clock = new ManualClock();
        var level = new OdpStableLevel(clock);
        Assert.Equal(2, level.Update(2));

        for (var i = 0; i < 600; i++)
        {
            clock.Now += Step;
            Assert.Equal(2, level.Update(i % 2 == 0 ? 3 : 2));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public void Update_LastingChange_IsTakenAfterTheDelay(int wanted)
    {
        var clock = new ManualClock();
        var level = new OdpStableLevel(clock);
        _ = level.Update(2);
        var delay = wanted < 2 ? OdpStableLevel.LowerAfter : OdpStableLevel.RaiseAfter;

        Assert.Equal(2, level.Update(wanted));
        clock.Now += delay - Step;
        Assert.Equal(2, level.Update(wanted));
        clock.Now += Step;
        Assert.Equal(wanted, level.Update(wanted));
    }

    [Fact]
    public void Update_FlickeringBetweenTwoLowerLevels_StillGoesDown()
    {
        var clock = new ManualClock();
        var level = new OdpStableLevel(clock);
        _ = level.Update(3);

        var used = 3;
        for (var elapsed = TimeSpan.Zero; elapsed <= OdpStableLevel.LowerAfter; elapsed += Step)
        {
            used = level.Update((int)(elapsed / Step) % 2);
            clock.Now += Step;
        }

        Assert.InRange(used, 0, 1);
    }

    private sealed class ManualClock : TimeProvider
    {
        public TimeSpan Now { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Now.Ticks;
    }
}
