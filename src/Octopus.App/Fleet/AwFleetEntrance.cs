using AwAUI.UI;

namespace Octopus.App.Fleet;

/// <summary>
/// Lets another element fade in when this component is mounted; a new key plays it again. Only the finished picture of the element
/// is moved and faded, so nothing inside it is built, laid out or painted more often.
/// </summary>
internal sealed partial class AwFleetEntrance : Component
{
    private readonly FleetTween _tween = new();

    public Ref<Element>? Target { get; set; }

    /// <summary>How far below its place it starts.</summary>
    public float Rise { get; set; }

    public double Seconds { get; set; } = .16;

    /// <summary>The element is a curtain: it fades out and what it covered comes to light.</summary>
    public bool IsCurtain { get; set; }

    protected override bool PropsEqual(Component other) => true;

    protected override void OnMount()
    {
        if (Target?.Current is not { } element || (!IsCurtain && !FleetMotionPolicy.IsOn))
        {
            return;
        }

        var rise = FleetMotionPolicy.IsFull ? Rise : 0;
        _tween.Start(
            Root,
            Seconds,
            way => element.SetVisualOverride(new VisualProps { Opacity = (float)(IsCurtain ? 1 - way : way), TranslateY = rise * (1 - (float)way) }),
            () =>
            {
                if (!IsCurtain) element.ClearVisualOverride();
            });
    }

    protected override void OnUnmount()
    {
        if (!_tween.IsRunning) return;
        _tween.Stop();
        if (!IsCurtain) Target?.Current?.ClearVisualOverride();
    }

    protected override Node Build() => new Div { Style = "display:none;" };
}
