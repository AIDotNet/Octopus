namespace Octopus.App.Fleet;

/// <summary>Where the page looks. Moving it changes no component: the scene repaints and one transform changes.</summary>
internal sealed class FleetCamera
{
    /// <summary>Device pixels per logical pixel.</summary>
    public float Scale { get; private set; } = 1;

    public FleetViewport Viewport { get; private set; } = new(0, 0, 1);

    public event Action? Moved;

    public void Move(FleetViewport viewport, float? scale = null)
    {
        Scale = scale ?? Scale;
        // On whole device pixels everything drawn before can be used again as it is, and stays sharp.
        viewport = viewport with { X = Math.Round(viewport.X * Scale) / Scale, Y = Math.Round(viewport.Y * Scale) / Scale };
        if (viewport == Viewport)
        {
            return;
        }

        Viewport = viewport;
        Moved?.Invoke();
    }
}
