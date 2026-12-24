using AwA.Arc;
using AwA.Arc.Motion;
using AwAUI;
using AwAUI.Css;
using AwAUI.Graphics;
using AwAUI.Graphics.Text;
using AwAUI.Text;
using AwAUI.UI;
using Octopus.App.Common;

namespace Octopus.App.AgentGui;

/// <summary>
/// Clipped, spring-animated 5-line live ticker (1:1 AwAUI port of the Avalonia <c>WorkTickerViewport</c>).
/// New steps push rows upward with a monotonic <c>ArcSpring.Settle</c> scroll coordinate (preserving momentum across
/// bursts), exiting rows fade out at the top edge, entering rows fade in from below, the viewport height springs with
/// the visible row count, and resting rows follow the distance opacities [0.28, 0.40, 0.56, 0.76, 1.00].
/// Mounted only while its work cluster is active and collapsed, so idle turns keep zero ticker visuals.
/// </summary>
public sealed class AwWorkTickerViewport : Component
{
    /// <summary>Row height in DIPs (Avalonia: 12px text + 1px vertical margin, measured as 19px).</summary>
    public const double RowHeight = 19.0;

    /// <summary>Spacing between rows (Avalonia <c>Spacing="1"</c>).</summary>
    public const double Spacing = 1.0;

    private const double Epsilon = 0.001;
    private const double GrowthSlideFraction = 0.35;

    private readonly AwWorkTickerModel _model = new();
    private MotionValue? _scroll;
    private MotionValue? _visibleRows;
    private double _targetScroll;
    private double _targetVisibleRows;
    private int _exitActiveCount;
    private int _scrollGeneration;
    private int _heightGeneration;

    public AwWorkClusterSegment? Cluster { get; set; }

    /// <summary>Visible row count currently shown by the model (exposed for tests).</summary>
    public int VisibleCount => _model.VisibleCount;

    // The cluster instance is reused while its steps mutate in place, so every parent rebuild must re-sync.
    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var next = (AwWorkTickerViewport)other;
        Cluster = next.Cluster;
        if (IsMounted)
        {
            SyncFromCluster(animate: true);
        }
    }

    protected override void OnMount()
    {
        _scroll = new MotionValue(0.0) { OnUpdate = OnMotionUpdated };
        _visibleRows = new MotionValue(0.0) { OnUpdate = OnMotionUpdated };
        SyncFromCluster(animate: false);
    }

    protected override void OnUnmount()
    {
        _scrollGeneration++;
        _heightGeneration++;
        DisposeMotion(ref _scroll);
        DisposeMotion(ref _visibleRows);
        _exitActiveCount = 0;
        _model.ClearExiting();
    }

    protected override Node Build()
    {
        if (!IsMounted)
        {
            // First build happens before OnMount: lay out the resting window directly.
            _model.Sync(Cluster?.Steps ?? []);
            _targetVisibleRows = _model.VisibleCount;
        }

        var remaining = Math.Max(0.0, _targetScroll - (_scroll?.Peek() ?? _targetScroll));
        var visibleRows = Math.Clamp(_visibleRows?.Peek() ?? _targetVisibleRows, 0.0, AwWorkTickerModel.MaxLines);
        var activeCount = Math.Clamp(_model.VisibleCount, 0, AwWorkTickerModel.MaxLines);
        const double stepY = RowHeight + Spacing;
        var growthBlend = Math.Clamp(1.0 - remaining, 0.0, 1.0);
        var height = visibleRows > Epsilon ? (visibleRows * RowHeight) + (Math.Max(0.0, visibleRows - 1.0) * Spacing) : 0.0;

        var children = new NodeList();
        for (var i = 0; i < AwWorkTickerModel.MaxLines; i++)
        {
            if (i >= _exitActiveCount || remaining <= Epsilon || !_model.TryGetExit(i, out var exit))
            {
                continue;
            }

            var visualRow = -(i + 1) + remaining;
            if (visualRow <= -1.0 + Epsilon)
            {
                continue;
            }

            var opacity = AwWorkTickerShift.ComputeRowOpacity(visualRow, visibleRows);
            var top = -(i + 1) * stepY;
            children.Add(BuildRow($"exit-{i}", exit, top, remaining * stepY, opacity, isExit: true));
        }

        for (var i = 0; i < activeCount; i++)
        {
            var line = _model.GetLine(i);
            var visualRow = i + remaining;
            var revealOffset = i > 0
                ? (1.0 - Math.Clamp(visibleRows - i, 0.0, 1.0)) * GrowthSlideFraction * growthBlend
                : 0.0;
            var opacity = AwWorkTickerShift.ComputeRowOpacity(visualRow, visibleRows);
            children.Add(BuildRow($"line-{i}", line, i * stepY, (remaining + revealOffset) * stepY, opacity, isExit: false));
        }

        return new Div
        {
            Class = "aw-work-ticker",
            Style = FormattableString.Invariant($"height:{height:0.##}px;"),
            Attributes =
            {
                ["data-slot"] = "timeline-work-ticker",
                ["data-visible-rows"] = activeCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            },
            Children = children,
        };
    }

    private static Div BuildRow(string key, AwTickerLine line, double top, double translateY, double opacity, bool isExit)
    {
        Node mark = line.IsRunning
            ? new AwArcSpinner { Size = 10f }
            : new Icon { Document = line.IsFailed ? ArcIcons.X : ArcIcons.Check, Size = "10.5px" };

        var row = new Div
        {
            Key = key,
            Class = line.IsFailed ? "aw-work-ticker-row failed" : "aw-work-ticker-row",
            Style = FormattableString.Invariant(
                $"top:{top:0.##}px;transform:translateY({translateY:0.##}px);opacity:{Math.Clamp(opacity, 0.0, 1.0):0.###};"),
            Attributes =
            {
                ["data-slot"] = isExit ? "timeline-work-ticker-exit" : "timeline-work-ticker-row",
            },
            Children =
            {
                new Span
                {
                    Class = line.IsFailed ? "aw-work-ticker-mark failed" : "aw-work-ticker-mark",
                    Children = { mark },
                },
                new Span
                {
                    Class = line.IsFailed ? "aw-work-ticker-verb failed" : "aw-work-ticker-verb",
                    Children = { new Text(line.Verb) },
                },
                new AwTickerTargetText
                {
                    Text = line.Target,
                    StepKey = line.Key,
                    IsThought = line.IsThought,
                    IsFailed = line.IsFailed,
                    AnimateUpdates = !isExit && line.IsActiveThought,
                },
            },
        };

        if (!string.IsNullOrEmpty(line.StatText))
        {
            row.Children.Add(new Span
            {
                Class = "aw-work-ticker-stat",
                Children = { new Text(line.StatText) },
            });
        }

        return row;
    }

    private void SyncFromCluster(bool animate)
    {
        var previousCount = _model.VisibleCount;
        var shift = _model.Sync(Cluster?.Steps ?? []);
        var count = _model.VisibleCount;
        var clock = Root?.Clock;
        if (!animate || clock is null || _scroll is null || _visibleRows is null || ArcThemeManager.MotionLevel != ArcMotionLevel.Full)
        {
            SnapTo(count);
            return;
        }

        if (shift > 0)
        {
            _targetScroll += shift;
            _exitActiveCount = Math.Min(AwWorkTickerModel.MaxLines, _exitActiveCount + shift);

            // Prevent lag from exceeding the exiting ghost slots during extreme bursts.
            var minScroll = _targetScroll - AwWorkTickerModel.MaxLines;
            if (_scroll.Peek() < minScroll)
            {
                _scroll.Jump(minScroll);
            }

            var generation = ++_scrollGeneration;
            _scroll.AnimateTo(clock, _targetScroll, ArcSpring.Settle, initialVelocity: null, onSettled: () =>
            {
                if (!IsMounted || generation != _scrollGeneration)
                {
                    return;
                }

                _exitActiveCount = 0;
                _model.ClearExiting();
                Invalidate();
            });
        }

        if (Math.Abs(count - _targetVisibleRows) > Epsilon || previousCount != count)
        {
            _targetVisibleRows = count;
            var generation = ++_heightGeneration;
            _visibleRows.AnimateTo(clock, _targetVisibleRows, ArcSpring.Settle, initialVelocity: null, onSettled: () =>
            {
                if (IsMounted && generation == _heightGeneration)
                {
                    Invalidate();
                }
            });
        }
    }

    private void SnapTo(int visibleCount)
    {
        _scrollGeneration++;
        _heightGeneration++;
        _targetScroll = 0.0;
        _targetVisibleRows = visibleCount;
        _exitActiveCount = 0;
        _model.ClearExiting();
        _scroll?.Jump(0.0);
        _visibleRows?.Jump(visibleCount);
    }

    private void OnMotionUpdated(double value)
    {
        if (IsMounted)
        {
            Invalidate();
        }
    }

    private static void DisposeMotion(ref MotionValue? value)
    {
        if (value is null)
        {
            return;
        }

        value.OnUpdate = null;
        value.Dispose();
        value = null;
    }
}
