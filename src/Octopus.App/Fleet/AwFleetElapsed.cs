using AwAUI.UI;

namespace Octopus.App.Fleet;

/// <summary>How long an agent has been working. It rides on the page's beat and is built again only when the text changes.</summary>
internal sealed partial class AwFleetElapsed : Component
{
    private IDisposable? _beat;
    private string _shown = "";

    public FleetPulse? Pulse { get; set; }

    public DateTimeOffset Since { get; set; }

    protected override bool PropsEqual(Component other) => Since == ((AwFleetElapsed)other).Since && ReferenceEquals(Pulse, ((AwFleetElapsed)other).Pulse);

    protected override void OnMount() => _beat = Pulse?.Subscribe(OnBeat);

    protected override void OnUnmount()
    {
        _beat?.Dispose();
        _beat = null;
    }

    private void OnBeat(double seconds)
    {
        if (FleetText.Elapsed(DateTimeOffset.UtcNow - Since) != _shown) Invalidate();
    }

    protected override Node Build()
    {
        _shown = FleetText.Elapsed(DateTimeOffset.UtcNow - Since);
        return new Text(_shown) { Class = "fl-dim fl-elapsed", Attributes = { ["data-slot"] = "fleet-elapsed" } };
    }
}
