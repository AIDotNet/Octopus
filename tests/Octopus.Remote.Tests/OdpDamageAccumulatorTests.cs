using Octopus.Remote.Desktop.Odp;
using Xunit;

namespace Octopus.Remote.Tests;

public sealed class OdpDamageAccumulatorTests
{
    [Fact]
    public void Damage_StaysPending_UntilCleared()
    {
        var damage = new OdpDamageAccumulator();
        damage.Add(10, 20, 30, 40);

        // A throttled loop iteration sends nothing and then receives more damage elsewhere.
        damage.Add(200, 100, 50, 10);

        Assert.Equal([(10, 20, 30, 40), (200, 100, 50, 10)], damage.Rects.ToArray());
        Assert.True(damage.TryGetBounds(1280, 800, out var bounds));
        Assert.Equal((10, 20, 240, 90), bounds);

        damage.Clear();
        Assert.False(damage.HasDamage);
        Assert.False(damage.TryGetBounds(1280, 800, out _));
    }

    [Fact]
    public void OverlappingScrollUpdates_CoalesceWithoutFillingTheGapToUnrelatedDamage()
    {
        var damage = new OdpDamageAccumulator();
        for (var i = 0; i < 500; i++) damage.Add(10, i % 20, 320, 100);
        damage.Add(900, 500, 10, 10);
        Assert.Equal([(10, 0, 320, 119), (900, 500, 10, 10)], damage.Rects.ToArray());
    }

    [Fact]
    public void Add_BeyondTheLimit_CollapsesWithoutLosingArea()
    {
        var damage = new OdpDamageAccumulator();
        for (var i = 0; i < OdpDamageAccumulator.MaxRects * 3; i++)
        {
            damage.Add(i, i * 2, 5, 5);
        }

        var last = (OdpDamageAccumulator.MaxRects * 3) - 1;
        Assert.True(damage.Rects.Length <= OdpDamageAccumulator.MaxRects);
        Assert.True(damage.TryGetBounds(10_000, 10_000, out var bounds));
        Assert.Equal((0, 0, last + 5, (last * 2) + 5), bounds);
    }

    [Fact]
    public void MarkFullFrame_CoversTheScreen_AndReportsNoRects()
    {
        var damage = new OdpDamageAccumulator();
        damage.Add(1, 1, 1, 1);
        damage.MarkFullFrame();
        damage.Add(5, 5, 5, 5);

        Assert.True(damage.IsFullFrame);
        Assert.True(damage.Rects.IsEmpty);
        Assert.True(damage.TryGetBounds(640, 744, out var bounds));
        Assert.Equal((0, 0, 640, 744), bounds);
    }

    [Theory]
    [InlineData(-10, -10, 20, 20, 0, 0, 10, 10)]
    [InlineData(630, 740, 50, 50, 630, 740, 10, 4)]
    public void TryGetBounds_ClampsToTheScreen(int x, int y, int w, int h, int ex, int ey, int ew, int eh)
    {
        var damage = new OdpDamageAccumulator();
        damage.Add(x, y, w, h);

        Assert.True(damage.TryGetBounds(640, 744, out var bounds));
        Assert.Equal((ex, ey, ew, eh), bounds);
    }

    [Fact]
    public void TryGetBounds_OffScreenOrEmptyDamage_IsFalse()
    {
        var damage = new OdpDamageAccumulator();
        damage.Add(0, 0, 0, 10);
        Assert.False(damage.HasDamage);

        damage.Add(700, 0, 10, 10);
        Assert.True(damage.HasDamage);
        Assert.False(damage.TryGetBounds(640, 744, out _));
    }
}
