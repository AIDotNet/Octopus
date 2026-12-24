using Octopus.Core.Fleet;
using Xunit;

namespace Octopus.Core.Tests.Fleet;

public sealed class FleetTimelineTests
{
    private static IEnumerable<double> Beats => Enumerable.Range(0, 200).Select(static i => i * FleetTimeline.StepSeconds);

    [Fact]
    public void Lines_AppearOneAfterTheOther()
    {
        foreach (var seconds in Beats)
        {
            var shown = Enumerable.Range(0, 8).Select(i => FleetTimeline.IsShown(FleetMotion.Type, i, seconds)).ToArray();
            Assert.Equal(shown.OrderDescending(), shown);
        }

        Assert.Contains(Beats, static s => !FleetTimeline.IsShown(FleetMotion.Type, 0, s));
        Assert.Contains(Beats, static s => FleetTimeline.IsShown(FleetMotion.Type, 7, s));
    }

    [Fact]
    public void Lights_AreMostlyOnAndNotAllOutTogether()
    {
        Assert.InRange(Beats.Count(static s => FleetTimeline.IsShown(FleetMotion.Blink, 0, s)) / 200.0, .8, .95);
        Assert.Contains(Beats, static s => FleetTimeline.IsShown(FleetMotion.Blink, 0, s) != FleetTimeline.IsShown(FleetMotion.Blink, 1, s));
        Assert.All(Beats, static s => Assert.True(FleetTimeline.IsShown(FleetMotion.None, 0, s)));
    }

    [Fact]
    public void Floating_NeverSinksBelowItsPlace() => Assert.All(Beats, static s => Assert.InRange(FleetTimeline.Lift(s), -6.001f, 0));
}
