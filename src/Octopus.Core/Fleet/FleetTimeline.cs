namespace Octopus.Core.Fleet;

/// <summary>When the moving parts of a machine are seen. Everything on the workbench asks here, so equal lights never drift apart.</summary>
public static class FleetTimeline
{
    /// <summary>Slow movements advance in these steps: often enough for them, and eight pictures a second are all they cost.</summary>
    public const double StepSeconds = .12;

    private const double BlinkSeconds = 2.4;
    private const double TypeSeconds = 3.6;
    private const double FloatSeconds = 5;
    private const float FloatHeight = 6;

    /// <param name="order">Tells the parts of one machine apart: lights go out one after the other, lines are written one after the other.</param>
    public static bool IsShown(FleetMotion motion, int order, double seconds) =>
        motion.HasFlag(FleetMotion.Type) ? seconds % TypeSeconds >= .3 + (order % 8 * .36)
        : !motion.HasFlag(FleetMotion.Blink) || ((seconds + (order * .7)) % BlinkSeconds) / BlinkSeconds is <= .72 or >= .84;

    /// <summary>How far a floating part has moved, in pixels of the scene; never below its place.</summary>
    public static float Lift(double seconds) => (float)(Math.Cos(seconds * Math.Tau / FloatSeconds) - 1) * FloatHeight / 2;
}
