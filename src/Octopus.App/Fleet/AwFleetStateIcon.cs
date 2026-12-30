using AwA.Arc;
using AwAUI.UI;
using Octopus.App.Appearance.Overlays;
using Octopus.App.Common;

namespace Octopus.App.Fleet;

/// <summary>
/// The icon of a task's state; it turns while work is going on. The icon is only turned, not painted again, and in fixed steps:
/// after the first turn every position has been drawn once and is reused.
/// </summary>
internal sealed class AwFleetStateIcon : Component
{
    private const int Steps = 30;
    private const double TurnSeconds = 1;
    private const double CallSeconds = 1.5;
    private const double PopSeconds = .3;

    private readonly AwOverlayTicker _ticker;
    private readonly Ref<Element> _box = new();
    private readonly FleetTween _tween = new();
    private double _seconds;

    public AwFleetStateIcon() => _ticker = new AwOverlayTicker(Advance);

    public FleetTaskState Value { get; set; }

    public float Size { get; set; } = 11;

    /// <summary>Calls for attention also when it appears, not only when its state changes.</summary>
    public bool Announces { get; set; }

    private bool IsBusy => Value is FleetTaskState.Running or FleetTaskState.Fetching;

    protected override bool PropsEqual(Component other)
    {
        var next = (AwFleetStateIcon)other;
        return (Value, Size) == (next.Value, next.Size);
    }

    protected override void AdoptProps(Component other)
    {
        var next = (AwFleetStateIcon)other;
        var isNew = Value != next.Value;
        (Value, Size) = (next.Value, next.Size);
        Sync();
        if (isNew) Tell();
    }

    protected override void OnMount()
    {
        Sync();
        if (Announces) Tell();
    }

    protected override void OnUnmount()
    {
        _ticker.Stop();
        _tween.Stop();
    }

    /// <summary>Three beats when the user is needed, one for other news. Then it rests; a page that keeps blinking is soon ignored.</summary>
    private void Tell()
    {
        if (IsBusy || !IsMounted || !FleetMotionPolicy.IsFull)
        {
            return;
        }

        var isCall = Value is FleetTaskState.NeedsApproval or FleetTaskState.Failed;
        _tween.Start(
            Root,
            isCall ? CallSeconds : PopSeconds,
            way =>
            {
                var size = 1 + (.35f * MathF.Abs(MathF.Sin((float)way * MathF.PI * (isCall ? 3 : 1))));
                _box.Current?.SetVisualOverride(new VisualProps { ScaleX = size, ScaleY = size });
            },
            () => _box.Current?.ClearVisualOverride());
    }

    private void Sync()
    {
        if (!IsMounted)
        {
            return;
        }

        _tween.Stop();
        _ticker.Sync(Root, IsBusy && FleetMotionPolicy.IsOn);
        if (!IsBusy) _box.Current?.ClearVisualOverride();
    }

    private void Advance(double elapsed)
    {
        _seconds += elapsed;
        var look = new VisualProps();
        // With reduced motion it breathes in place, like the ring of a conversation.
        if (ArcThemeManager.MotionLevel == ArcMotionLevel.Reduced) look.Opacity = (float)AwArcSpinner.PulseOpacity(_seconds);
        else look.RotationRad = (int)(_seconds / TurnSeconds * Steps) % Steps * MathF.Tau / Steps;
        _box.Current?.SetVisualOverride(look);
    }

    protected override Node Build() => new Div
    {
        Ref = _box,
        Attributes = { ["data-slot"] = "fleet-state-icon" },
        Style = FormattableString.Invariant($"display:flex;flex-shrink:0;width:{Size:0.##}px;height:{Size:0.##}px;"),
        Children = [new Icon { Document = FleetText.Icon(Value), Size = FormattableString.Invariant($"{Size:0.##}px") }],
    };
}
