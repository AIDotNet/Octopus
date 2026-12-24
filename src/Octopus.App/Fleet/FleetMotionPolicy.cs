using AwA.Arc;

namespace Octopus.App.Fleet;

internal static class FleetMotionPolicy
{
    /// <summary>False when the user turned animations off; everything the page tells is also visible standing still.</summary>
    public static bool IsOn => ArcThemeManager.MotionLevel != ArcMotionLevel.Off;

    /// <summary>Things may travel and blink. With reduced motion only fades and the signs of running work remain.</summary>
    public static bool IsFull => ArcThemeManager.MotionLevel == ArcMotionLevel.Full;
}
