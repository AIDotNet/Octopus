using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Button = AwAUI.UI.Button;

namespace Octopus.Mobile.Common.Ui;

/// <summary>
/// The base of what opens above a page: a scrim, a panel that comes in and goes out, and the system's back closing it.
/// It is only in the tree while it is open or on its way out.
/// </summary>
public abstract partial class MOverlay : Component, IOpenOverlay
{
    private IDisposable? _exit;
    private bool _shown;
    private bool _closing;

    public bool Open { get; set; }
    public Action<bool>? OpenChanged { get; set; }

    /// <summary>Whether a tap beside the panel, a swipe or the system's back may close it.</summary>
    public bool IsDismissible { get; set; } = true;

    public string? Class { get; set; }
    public string? Name { get; set; }

    protected abstract string Kind { get; }

    protected virtual TimeSpan ExitDuration => TimeSpan.FromMilliseconds(220);

    protected abstract Node BuildPanel();

    protected void Close()
    {
        if (Open) OpenChanged?.Invoke(false);
    }

    void IOpenOverlay.DismissByBack()
    {
        if (IsDismissible) Close();
    }

    protected override void OnUnmount()
    {
        OpenOverlays.Remove(this);
        _exit?.Dispose();
        _exit = null;
        _shown = _closing = false;
        base.OnUnmount();
    }

    protected override Node Build()
    {
        if (Open)
        {
            _shown = true;
            _closing = false;
        }
        else if (_shown)
        {
            if (MobileHost.PreferReducedMotion || MobileParts.IsReducedMotion) _shown = false;
            else _closing = true;
        }

        UseEffect(() =>
        {
            _exit?.Dispose();
            _exit = null;
            if (Open)
            {
                OpenOverlays.Add(this);
                // Dismiss any keyboard owned by an input behind the overlay without having stolen focus on pointerdown.
                if (Root?.FocusManager.FocusedElement is { } focused
                    && !GetRootElements().Any(root => root.IsInclusiveAncestorOf(focused)))
                {
                    Root.FocusManager.ClearFocus();
                }
            }
            else
            {
                OpenOverlays.Remove(this);
                if (Root?.FocusManager.FocusedElement is { } focused
                    && GetRootElements().Any(root => root.IsInclusiveAncestorOf(focused)))
                {
                    Root.FocusManager.ClearFocus();
                }
            }
            if (!Open && _closing)
            {
                _exit = UiTimer.RunOnce(() =>
                {
                    _shown = _closing = false;
                    if (IsMounted) Invalidate();
                }, ExitDuration);
            }
            return null;
        }, Open);

        if (!_shown) return new Fragment();
        return new Div
        {
            OnKeyDown = e =>
            {
                if (e.Key != "Escape" || !IsDismissible) return;
                e.PreventDefault();
                Close();
            },
            Children =
            [
                new Div
                {
                    Class = "m-scrim",
                    OnClick = _ =>
                    {
                        if (IsDismissible) Close();
                    },
                },
                BuildPanel(),
            ],
        }.With(_closing ? "m-overlay closing " + Kind : "m-overlay " + Kind, Class, Name);
    }
}

/// <summary>A panel from the bottom edge, as high as its content up to a part of the screen; dragging it down closes it.</summary>
public sealed partial class MSheet : MOverlay
{
    private const double CloseDistance = 84;
    private const double CloseVelocity = 500;

    private readonly Ref<Element> _panel = new();
    private long? _pointer;
    private double _startY;
    private double _dragY;
    private long _lastTime;
    private double _velocity;

    public string? Title { get; set; }
    public double MaxHeightFraction { get; set; } = 0.9;
    public string? Style { get; set; }
    public NodeList? Children { get; set; }

    protected override string Kind => "sheet";

    protected override Node BuildPanel()
    {
        var handle = new NodeList { new Div { Class = "m-grabber" } };
        if (!string.IsNullOrEmpty(Title)) handle.Add(KitParts.Label(Title, "m-sheet-title"));
        return new Div
        {
            Ref = _panel,
            Role = Role.Dialog,
            AriaLabel = Title,
            Children =
            [
                new Div
                {
                    Class = "m-sheet-handle",
                    Children = handle,
                    OnPointerDown = e =>
                    {
                        _pointer = e.PointerId;
                        _startY = e.Position.Y;
                        _dragY = _velocity = 0;
                        _lastTime = Environment.TickCount64;
                        _panel.Current?.SetStyleOverride("transition", "none");
                        e.CurrentTarget?.SetPointerCapture(e.PointerId);
                    },
                    OnPointerMove = e =>
                    {
                        if (_pointer != e.PointerId) return;
                        var delta = e.Position.Y - _startY;
                        // Upwards there is nothing to reach: it follows ever less.
                        var next = delta < 0 ? -Math.Sqrt(-delta) * 2 : delta;
                        var now = Environment.TickCount64;
                        if (now > _lastTime) _velocity = (next - _dragY) * 1000 / (now - _lastTime);
                        _lastTime = now;
                        _dragY = next;
                        _panel.Current?.SetStyleOverride("transform", FormattableString.Invariant($"translateY({next:0.##}px)"));
                    },
                    OnPointerUp = e => EndDrag(e, cancelled: false),
                    OnPointerCancel = e => EndDrag(e, cancelled: true),
                },
                new Div { Class = "m-sheet-body", Children = Children ?? [] },
            ],
        }.With("m-sheet-panel", null, null, FormattableString.Invariant($"max-height: {MaxHeightFraction * 100:0.##}%;") + Style);
    }

    private void EndDrag(PointerEvent e, bool cancelled)
    {
        if (_pointer != e.PointerId) return;
        _pointer = null;
        e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
        var close = !cancelled && IsDismissible && (_dragY > CloseDistance || (_dragY > 12 && _velocity > CloseVelocity));
        _panel.Current?.SetStyleOverride("transition", null);
        if (!close)
        {
            _panel.Current?.SetStyleOverride("transform", null);
            return;
        }
        Haptics.Trigger(HapticKind.Light);
        _panel.Current?.SetStyleOverride("transform", "translateY(100%)");
        Close();
    }
}

/// <summary>A question in the middle of the screen: one or two answers side by side, more (or long ones) stacked.</summary>
public sealed partial class MDialog : MOverlay
{
    public string? Title { get; set; }
    public string? Message { get; set; }

    /// <summary>Its actions; a tap on any of them also closes the dialog.</summary>
    public NodeList? Actions { get; set; }

    /// <summary>What stands between the message and the actions, if anything.</summary>
    public NodeList? Children { get; set; }

    protected override string Kind => "dialog";

    protected override TimeSpan ExitDuration => TimeSpan.FromMilliseconds(150);

    protected override Node BuildPanel()
    {
        var parts = new NodeList();
        if (!string.IsNullOrEmpty(Title)) parts.Add(KitParts.Label(Title, "m-dialog-title"));
        if (!string.IsNullOrEmpty(Message)) parts.Add(KitParts.Label(Message, "m-dialog-message"));
        if (Children is { Count: > 0 }) parts.Add(new Div { Class = "m-dialog-body", Children = Children });
        if (Actions is { Count: > 0 } actions)
        {
            parts.Add(new Div
            {
                Class = actions.Count > 2 ? "m-dialog-actions stacked" : "m-dialog-actions",
                Children = actions,
                OnClick = _ => Close(),
            });
        }
        return new Div { Role = Role.AlertDialog, AriaLabel = Title, Children = parts }.With("m-dialog-panel");
    }
}

/// <summary>A list of actions from the bottom edge with Cancel in a card of its own.</summary>
public sealed partial class MActionSheet : MOverlay
{
    public string? Title { get; set; }
    public string? Message { get; set; }
    public string? CancelText { get; set; }

    /// <summary>Its rows, <see cref="MActionItem"/>s; a tap on any of them also closes the sheet.</summary>
    public NodeList? Children { get; set; }

    protected override string Kind => "actions";

    protected override Node BuildPanel()
    {
        var card = new NodeList();
        if (!string.IsNullOrEmpty(Title) || !string.IsNullOrEmpty(Message))
        {
            var header = new NodeList();
            if (!string.IsNullOrEmpty(Title)) header.Add(KitParts.Label(Title, "m-actions-title"));
            if (!string.IsNullOrEmpty(Message)) header.Add(KitParts.Label(Message, "m-actions-message"));
            card.Add(new Div { Class = "m-actions-header", Children = header });
        }
        card.Add(new Div { Class = "m-actions-list", Children = Children ?? [], OnClick = _ => Close() });

        var parts = new NodeList { new Div { Class = "m-actions-card", Children = card } };
        if (!string.IsNullOrEmpty(CancelText))
        {
            parts.Add(new Div
            {
                Class = "m-actions-card cancel",
                Children = [new MActionItem { Text = CancelText, OnClick = _ => Close(), Name = "PART_Cancel" }],
            });
        }
        return new Div { Role = Role.Menu, AriaLabel = Title, Children = parts }.With("m-actions-panel");
    }
}

/// <summary>One row of an <see cref="MActionSheet"/>.</summary>
public sealed partial class MActionItem : Component
{
    public string? Text { get; set; }
    public bool IsDestructive { get; set; }

    /// <summary>The choice that is in force now: its row ends in a check mark.</summary>
    public bool IsChecked { get; set; }

    public bool Disabled { get; set; }
    public Action<PointerEvent>? OnClick { get; set; }
    public string? Name { get; set; }

    protected override Node Build() => new Button
    {
        Disabled = Disabled,
        Role = Role.MenuItem,
        Children = IsChecked
            ? [new Text(Text ?? "") { Class = "m-action-label" }, KitParts.Icon(ArcIcons.Check, "m-action-check")]
            : [new Text(Text ?? "") { Class = "m-action-label" }],
        OnPointerDown = KitParts.PreserveFocusOnPointerDown,
        OnClick = e =>
        {
            KitParts.CommitActiveComposition(e);
            Haptics.Trigger(IsDestructive ? HapticKind.Medium : HapticKind.Selection);
            OnClick?.Invoke(e);
        },
    }.With(IsDestructive ? "tap m-action destructive" : "tap m-action", null, Name);
}
