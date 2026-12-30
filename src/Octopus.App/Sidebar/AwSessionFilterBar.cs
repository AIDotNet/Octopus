using System.Globalization;
using AwA.Arc;
using AwA.Arc.Motion;
using AwAUI.UI;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.Core.Settings;

namespace Octopus.App.Sidebar;

internal sealed class AwSessionFilterBar : Component
{
    private readonly Ref<Element> _indicator = new();
    private readonly Ref<Element>[] _buttons = [new(), new(), new()];
    private readonly MotionValue _left = new();
    private readonly MotionValue _width = new();
    private SessionStatusFilter? _placed;

    public required AwSidebarState State { get; set; }

    public AwSessionCounts Counts { get; set; }

    public bool Inset { get; set; }

    public UIClock? ClockOverride { get; set; }

    public Func<ArcMotionLevel>? MotionLevelOverride { get; set; }

    protected override void OnMount()
    {
        _left.OnUpdate = x => _indicator.Current?.SetStyleOverride(
            "transform", FormattableString.Invariant($"translateX({x:0.##}px) translateY(0px)"));
        _width.OnUpdate = width => _indicator.Current?.SetStyleOverride("width", FormattableString.Invariant($"{width:0.##}px"));
        Root?.LayoutCompleted += SyncIndicator;
    }

    protected override void OnUnmount()
    {
        Root?.LayoutCompleted -= SyncIndicator;
        _left.Dispose();
        _width.Dispose();
    }

    private void SyncIndicator(UIRoot root)
    {
        var filter = State.StatusFilter;
        var index = (int)filter;
        if ((uint)index >= _buttons.Length || _buttons[index].Current is not { } button || _indicator.Current is not { } indicator) return;

        // Use untransformed layout boxes. The track's padding, borders and moving ancestors cancel out.
        var bounds = button.BoundingRect;
        if (bounds.Width <= 0 || bounds.Height <= 0) return;
        var left = bounds.Left - indicator.BoundingRect.Left;
        if (_placed == filter && left == _left.Target && bounds.Width == _width.Target) return;

        var switching = _placed is not null && _placed != filter;
        _placed = filter;
        if (switching && AwProjectSwitchMotion.ResolveEffectiveMotionLevel(root, MotionLevelOverride, ClockOverride) == ArcMotionLevel.Full)
        {
            var clock = ClockOverride ?? root.Clock;
            _left.AnimateTo(clock, left, ArcSpring.Settle);
            _width.AnimateTo(clock, bounds.Width, ArcSpring.Settle);
        }
        else
        {
            // Initial placement and resizing must stay locked to the label, even in the narrow two-line layout.
            _left.Jump(left);
            _width.Jump(bounds.Width);
        }
    }

    protected override Node Build() => new Div
    {
        Class = Inset ? "octopus-panel-status-filter octopus-inset-filter" : "octopus-status-filter-bar octopus-panel-status-filter",
        Attributes = { ["data-slot"] = Inset ? "inset-status-filter" : "panel-status-filter" },
        Children =
        [
            new Div
            {
                Ref = _indicator,
                Class = "octopus-status-filter-indicator",
                Attributes = { ["data-slot"] = "status-filter-indicator", ["aria-hidden"] = "true" },
            },
            Pill(SessionStatusFilter.All, AppLangResourceKind.SidebarFilterAll, Counts.All),
            Pill(SessionStatusFilter.Working, AppLangResourceKind.SidebarFilterWorking, Counts.Working, Counts.HasWaiting),
            Pill(SessionStatusFilter.Completed, AppLangResourceKind.SidebarFilterCompleted, Counts.Completed),
        ],
    };

    private Div Pill(SessionStatusFilter filter, AppLangResourceKind label, int count, bool showWarningDot = false)
    {
        var active = State.StatusFilter == filter;
        var children = new NodeList();
        if (showWarningDot)
        {
            children.Add(new Div { Style = "width:5px;height:5px;border-radius:999px;background-color:var(--arc-warning);flex-shrink:0;" });
        }
        children.Add(new Text(AppLangResources.Get(label)));
        children.Add(new Text(count.ToString(CultureInfo.InvariantCulture)) { Class = "octopus-status-filter-count" });

        return new Div
        {
            Ref = _buttons[(int)filter],
            Class = active ? "octopus-status-filter-pill active" : "octopus-status-filter-pill",
            Attributes = { ["data-status-filter"] = filter.ToString(), ["role"] = "button", ["aria-pressed"] = active ? "true" : "false" },
            TabIndex = 0,
            OnClick = _ => State.SetStatusFilter(filter),
            OnKeyDown = e =>
            {
                if (e.Key is not ("Enter" or " " or "Space")) return;
                e.PreventDefault();
                e.StopPropagation();
                State.SetStatusFilter(filter);
            },
            Children = children,
        };
    }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var next = (AwSessionFilterBar)other;
        State = next.State;
        Counts = next.Counts;
        Inset = next.Inset;
        ClockOverride = next.ClockOverride;
        MotionLevelOverride = next.MotionLevelOverride;
    }
}
