using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Mobile.Common.Ui;

namespace Octopus.Mobile.Shell;

// Delegate at the shell so touch-only devices need no per-button timers or layout wrappers.
internal sealed partial class MobileIconTooltip : Component
{
    private ButtonElement? _target;
    private IDisposable? _pending;
    private bool _visible;

    public void Track(PointerEvent e)
    {
        if (e.PointerType != PointerType.Mouse || e.Buttons != PointerButtons.None)
        {
            Hide();
            return;
        }

        var element = e.Target;
        while (element is not null and not ButtonElement) element = element.Parent;
        if (ReferenceEquals(element, _target)) return;
        Hide();
        if (element is not ButtonElement button || string.IsNullOrWhiteSpace(button.AriaLabel)) return;
        // Compact tabs may still contain an unread count.
        if (button.GetAttribute("data-compact") != "true" && !string.IsNullOrWhiteSpace(button.TextContent)) return;
        _target = button;
        _pending = UiTimer.RunOnce(Show, TimeSpan.FromMilliseconds(350));
    }

    private void Show()
    {
        _pending = null;
        if (!IsMounted || _target is not { IsAttached: true } target || (target.States & PseudoStates.Hover) == 0) return;
        _visible = true;
        Invalidate();
    }

    public void Hide()
    {
        _pending?.Dispose();
        _pending = null;
        _target = null;
        if (!_visible) return;
        _visible = false;
        if (IsMounted) Invalidate();
    }

    protected override void OnUnmount()
    {
        _visible = false;
        Hide();
        base.OnUnmount();
    }

    protected override Node Build()
    {
        if (!_visible || _target is not { IsAttached: true, AriaLabel: { } label } || Root is null) return new Fragment();
        var box = _target.GetBoundingClientRect();
        var viewport = Root.RootElement.GetBoundingClientRect();
        var left = box.Left + box.Width / 2 < viewport.Width / 2;
        var below = box.Top + box.Height / 2 < viewport.Height / 2;
        var x = Math.Max(8, left ? box.Left : viewport.Width - box.Right);
        var y = (below ? box.Bottom : viewport.Height - box.Top) + 6;
        var width = Math.Min(240, viewport.Width - x - 8);
        return new Div
        {
            Class = "m-icon-tooltip",
            Role = Role.Tooltip,
            Style = FormattableString.Invariant($"{(left ? "left" : "right")}: {x}px; {(below ? "top" : "bottom")}: {y}px; max-width: {width}px;"),
            Children = [new Text(label)],
        };
    }
}
