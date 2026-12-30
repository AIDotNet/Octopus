using AwA.Arc;
using AwA.Arc.Motion;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;

namespace Octopus.App.Shell;

internal sealed partial class AwMiddleScroll : Component
{
    private const float DeadZone = 8;
    private IDisposable? _frames;
    private TimeSpan _last;
    private float _distance;

    public required ScrollController Controller { get; init; }
    public required Point Origin { get; init; }
    public required Action Close { get; init; }

    internal static ScrollController? FindTarget(Element? target)
    {
        // Skip nested areas that only scroll horizontally, such as code blocks.
        for (var container = target?.GetScrollContainer(); container is not null; container = container.Element?.GetScrollContainer())
        {
            if (container.MaxOffset.Y > 0) return container;
        }
        return null;
    }

    internal static double Speed(float distance)
    {
        var outside = Math.Max(0, Math.Abs(distance) - DeadZone);
        return Math.Sign(distance) * Math.Min(2400, outside * 9);
    }

    protected override Node Build() => new Div
    {
        Style = "position:absolute;inset:0;z-index:1000;cursor:ns-resize;",
        Attributes = { ["data-slot"] = "middle-scroll" },
        OnPointerMove = Move,
        OnPointerDown = e =>
        {
            e.PreventDefault();
            e.StopPropagation();
            Close();
        },
        OnPointerUp = e =>
        {
            // A click latches scrolling. A held drag scrolls only until release.
            if (e.Button == PointerButtons.Middle && Math.Abs(e.Position.Y - Origin.Y) > DeadZone) Close();
        },
        OnPointerCancel = _ => Close(),
        OnPointerLeave = _ => Close(),
        OnWheel = _ => Close(),
        Children =
        {
            new Div
            {
                Style = FormattableString.Invariant($"position:absolute;left:{Origin.X - 14}px;top:{Origin.Y - 14}px;")
                    + "width:28px;height:28px;border-radius:14px;background:var(--arc-surface-raised);border:1px solid var(--arc-border);"
                    + "align-items:center;justify-content:center;pointer-events:none;",
                Children = { new Icon { Document = ArcIcons.ChevronsUpDown, Size = "18px" } },
            },
        },
    };

    private void Move(PointerEvent e)
    {
        _distance = e.Position.Y - Origin.Y;
        if (Math.Abs(_distance) <= DeadZone)
        {
            Stop();
        }
        else if (_frames is null && Root?.Clock is { } clock)
        {
            _last = clock.Now;
            _frames = ArcCoalescedClock.Subscribe(Root, Tick);
        }
    }

    private void Tick()
    {
        if (Root?.Clock is not { } clock || Controller.Element is not { IsAttached: true })
        {
            Stop();
            Close();
            return;
        }

        var now = clock.Now;
        var seconds = Math.Clamp((now - _last).TotalSeconds, 0, 0.05);
        _last = now;
        Controller.JumpTo(Controller.OffsetX, Controller.OffsetY + Speed(_distance) * seconds);
    }

    private void Stop()
    {
        _frames?.Dispose();
        _frames = null;
    }

    protected override void OnUnmount() => Stop();
}
