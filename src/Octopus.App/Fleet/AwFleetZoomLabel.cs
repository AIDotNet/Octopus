using AwAUI.UI;

namespace Octopus.App.Fleet;

/// <summary>The zoom in percent. It follows the camera by itself, so that zooming does not rebuild the page.</summary>
internal sealed partial class AwFleetZoomLabel : Component
{
    private string _shown = "";

    public FleetCamera? Camera { get; set; }

    private string Now => FleetText.Number((Camera?.Viewport.Zoom ?? 1) * 100) + "%";

    protected override void OnMount() => Camera?.Moved += OnMoved;

    protected override void OnUnmount() => Camera?.Moved -= OnMoved;

    private void OnMoved()
    {
        if (Now != _shown) Invalidate();
    }

    protected override Node Build()
    {
        _shown = Now;
        return new Text(_shown) { Class = "fl-zoom" };
    }
}
