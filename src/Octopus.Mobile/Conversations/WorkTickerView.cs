using AwA.Arc;
using AwA.Arc.Motion;
using AwAUI.UI;
using Octopus.App.AgentGui;
using Octopus.Mobile.Common.Ui;
using Octopus.Mobile.Workspace;
using Component = AwAUI.UI.Component;

namespace Octopus.Mobile.Conversations;

/// <summary>
/// The last steps of running work in up to five lines. A new step pushes the lines up: the ones that leave fade out at
/// the top, new ones fade in from below, and the height springs with the number of lines. It is only mounted while the
/// work runs and is collapsed.
/// </summary>
public sealed partial class WorkTickerView : Component
{
    internal const double RowHeight = 19;
    internal const double Spacing = 1;
    private const double Epsilon = 0.001;
    private const double GrowthSlideFraction = 0.35;

    private MotionValue? _scroll;
    private MotionValue? _rows;
    private double _targetScroll;
    private double _targetRows;
    private int _exiting;
    private int _scrollRun;
    private ConversationWorkTicker? _heard;

    public ConversationWorkTicker? Ticker { get; set; }

    // The ticker changes in place, so every build of the parent is a reason to look at it again.
    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        Ticker = ((WorkTickerView)other).Ticker;
        if (IsMounted) Listen();
    }

    protected override void OnMount()
    {
        base.OnMount();
        _scroll = new MotionValue(0) { OnUpdate = OnMotion };
        _rows = new MotionValue(0) { OnUpdate = OnMotion };
        Listen();
    }

    protected override void OnUnmount()
    {
        if (_heard is not null) Leave(_heard);
        _heard = null;
        _scrollRun++;
        Release(ref _scroll);
        Release(ref _rows);
        base.OnUnmount();
    }

    private void Listen()
    {
        if (ReferenceEquals(_heard, Ticker)) return;
        if (_heard is not null) Leave(_heard);
        _heard = Ticker;
        if (_heard is not null)
        {
            _heard.Updated += OnUpdated;
            for (var i = 0; i < IWorkTickerSource.MaxVisibleRows; i++) Line(_heard, i).PropertyChanged += OnLineChanged;
        }
        Snap();
    }

    private void Leave(ConversationWorkTicker ticker)
    {
        ticker.Updated -= OnUpdated;
        for (var i = 0; i < IWorkTickerSource.MaxVisibleRows; i++) Line(ticker, i).PropertyChanged -= OnLineChanged;
        ticker.ClearExiting();
    }

    private static ConversationTickerLine Line(IWorkTickerSource ticker, int index) => (ConversationTickerLine)ticker.GetLine(index);

    private static ConversationTickerLine Exit(IWorkTickerSource ticker, int index) => (ConversationTickerLine)ticker.GetExit(index);

    private void OnLineChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => Redraw();

    private void OnMotion(double value) => Redraw();

    private void Redraw() => UiDispatcher.Run(() =>
    {
        if (IsMounted) Invalidate();
    });

    private void Snap()
    {
        _scrollRun++;
        _targetScroll = 0;
        _targetRows = Ticker?.VisibleCount ?? 0;
        _exiting = 0;
        Ticker?.ClearExiting();
        _scroll?.Jump(0);
        _rows?.Jump(_targetRows);
    }

    private void OnUpdated(int shift, int count) => UiDispatcher.Run(() =>
    {
        if (!IsMounted) return;
        if (Root?.Clock is not { } clock || _scroll is null || _rows is null || ArcThemeManager.Peek().MotionLevel != ArcMotionLevel.Full)
        {
            Snap();
            Invalidate();
            return;
        }

        if (shift > 0)
        {
            _targetScroll += shift;
            _exiting = Math.Min(IWorkTickerSource.MaxVisibleRows, _exiting + shift);
            // In a burst the slide must not fall further behind than there are lines to show leaving.
            var least = _targetScroll - IWorkTickerSource.MaxVisibleRows;
            if (_scroll.Peek() < least) _scroll.Jump(least);
            var run = ++_scrollRun;
            _scroll.AnimateTo(clock, _targetScroll, ArcSpring.Settle, initialVelocity: null, onSettled: () =>
            {
                if (!IsMounted || run != _scrollRun) return;
                _exiting = 0;
                Ticker?.ClearExiting();
                Invalidate();
            });
        }

        if (Math.Abs(count - _targetRows) <= Epsilon) return;
        _targetRows = count;
        _rows.AnimateTo(clock, _targetRows, ArcSpring.Settle, initialVelocity: null, onSettled: Redraw);
    });

    protected override Node Build()
    {
        if (Ticker is not { } ticker) return new Fragment();
        const double step = RowHeight + Spacing;
        var remaining = Math.Max(0, _targetScroll - (_scroll?.Peek() ?? _targetScroll));
        var rows = Math.Clamp(_rows?.Peek() ?? ticker.VisibleCount, 0, IWorkTickerSource.MaxVisibleRows);
        var growth = Math.Clamp(1 - remaining, 0, 1);
        var height = rows > Epsilon ? rows * RowHeight + Math.Max(0, rows - 1) * Spacing : 0;

        var children = new NodeList();
        for (var i = 0; i < _exiting && remaining > Epsilon; i++)
        {
            var row = -(i + 1) + remaining;
            if (row <= -1 + Epsilon || Exit(ticker, i) is not { IsVisible: true } line) continue;
            children.Add(BuildRow($"exit-{i}", line, -(i + 1) * step, remaining * step, WorkTickerOpacity.Compute(row, rows), leaves: true));
        }
        for (var i = 0; i < ticker.VisibleCount; i++)
        {
            var reveal = i > 0 ? (1 - Math.Clamp(rows - i, 0, 1)) * GrowthSlideFraction * growth : 0;
            children.Add(BuildRow($"line-{i}", Line(ticker, i), i * step, (remaining + reveal) * step,
                WorkTickerOpacity.Compute(i + remaining, rows), leaves: false));
        }
        return new Div { Class = "ticker", Style = FormattableString.Invariant($"height: {height:0.##}px;"), Children = children };
    }

    private static Div BuildRow(string key, ConversationTickerLine line, double top, double shift, double opacity, bool leaves)
    {
        var failed = line.IsFailed ? " failed" : "";
        Node mark = line.IsRunning
            ? new Spinner { Size = 10 }
            : new Glyph { Icon = line.IsFailed ? ArcIcons.X : ArcIcons.Check, Size = 11 };
        var row = new Div
        {
            Key = key,
            Class = "tickerRow",
            Style = FormattableString.Invariant(
                $"top: {top:0.##}px; transform: translateY({shift:0.##}px); opacity: {Math.Clamp(opacity, 0, 1):0.###};"),
            Children =
            [
                new Div { Class = "tickerMark" + failed, Children = [mark] },
                new Span { Class = "tickerVerb" + failed, Children = [new Text(line.Verb)] },
                new AwTickerTargetText
                {
                    Text = line.Target,
                    StepKey = line.StepKey,
                    IsThought = line.IsThought,
                    IsFailed = line.IsFailed,
                    AnimateUpdates = !leaves && line.IsActiveThought,
                },
            ],
        };
        if (line.HasStat) row.Children.Add(new Span { Class = "tickerStat", Children = [new Text(line.StatText)] });
        return row;
    }

    private static void Release(ref MotionValue? value)
    {
        if (value is null) return;
        value.OnUpdate = null;
        value.Dispose();
        value = null;
    }
}
