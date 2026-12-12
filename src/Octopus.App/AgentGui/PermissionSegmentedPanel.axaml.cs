using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;
using TKCode.Arc.Motion;

namespace Octopus.App.AgentGui;

/// <summary>Event arguments raised when a permission mode is chosen inside <see cref="PermissionSegmentedPanel"/>.</summary>
public sealed class PermissionPickedEventArgs(RoutedEvent routedEvent, string permissionId, bool fromDrag = false) : RoutedEventArgs(routedEvent)
{
    public string PermissionId { get; } = permissionId;

    public bool FromDrag { get; } = fromDrag;
}

/// <summary>
/// Draggable stepped icon-track permission slider with spring snap physics, live hover/drag preview of the mode's
/// title and description, and Left/Right keyboard navigation.
/// Reused in both the floating Permissions overlay inside <see cref="EnginePickerView"/> and the standalone
/// composer permission popover.
/// </summary>
public sealed partial class PermissionSegmentedPanel : UserControl
{
    private const double TrackHeight = 36.0;
    private const double ThumbSize = 34.0;
    private const double ThumbRadius = ThumbSize * 0.5;
    private const double EdgePad = TrackHeight * 0.5;
    private const double DragThreshold = 4.0;

    private static readonly Color DefaultAccentColor = Color.FromRgb(0x10, 0xB9, 0x81);

    public static readonly RoutedEvent<PermissionPickedEventArgs> PermissionPickedEvent =
        RoutedEvent.Register<PermissionSegmentedPanel, PermissionPickedEventArgs>(nameof(PermissionPicked), RoutingStrategies.Bubble);

    private readonly SolidColorBrush _thumbAccentBrush = new(DefaultAccentColor);
    private readonly GradientStop _trackFillStart = new(Colors.Transparent, 0.0);
    private readonly GradientStop _trackFillMid = new(Colors.Transparent, 0.55);
    private readonly GradientStop _trackFillEnd = new(Colors.Transparent, 1.0);
    private readonly LinearGradientBrush _trackFillBrush;
    private readonly ScaleTransform _thumbScale = new(1.0, 1.0);
    private readonly TranslateTransform _thumbTranslate = new(0.0, 0.0);
    private readonly List<(Border Slot, LucideIcon Icon)> _stopVisuals = [];

    private AgentComposerCapabilities? _composer;
    private MotionValue<double>? _visualFraction;
    private int _animGeneration;
    private double _displayFraction;
    private bool _attached;
    private bool _committing;
    private bool _isPointerDown;
    private bool _isDragging;
    private bool _startedOnThumb;
    private bool _isPointerHovering;
    private Point _pressPoint;
    private double _dragOffsetX;
    private int _hoveredIndex = -1;
    private int _previewIndex = -1;

    public PermissionSegmentedPanel()
    {
        InitializeComponent();

        _trackFillBrush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0.0, 0.5, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1.0, 0.5, RelativeUnit.Relative),
            GradientStops = { _trackFillStart, _trackFillMid, _trackFillEnd },
        };

        ThumbBorder.BorderBrush = _thumbAccentBrush;
        ThumbIcon.Foreground = _thumbAccentBrush;
        TrackFill.Background = _trackFillBrush;
        ThumbBorder.RenderTransform = new TransformGroup
        {
            Children = { _thumbScale, _thumbTranslate },
        };
    }

    public event EventHandler<PermissionPickedEventArgs>? PermissionPicked
    {
        add => AddHandler(PermissionPickedEvent, value);
        remove => RemoveHandler(PermissionPickedEvent, value);
    }

    internal bool IsDragging => _isDragging;

    internal double DisplayFraction => _displayFraction;

    internal int HoveredStopIndex => _hoveredIndex;

    internal int StopCount => _stopVisuals.Count;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        ArcTheme.Manager.StateChanged += OnThemeStateChanged;
        TrackHost.PropertyChanged += OnTrackHostPropertyChanged;
        AttachComposer(DataContext as AgentComposerCapabilities);
        RebuildStopVisuals();
        _displayFraction = FractionForIndex(SelectedIndex, ChoiceCount);
        EnsureMotionValue(_displayFraction);
        UpdateVisuals();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        ArcTheme.Manager.StateChanged -= OnThemeStateChanged;
        TrackHost.PropertyChanged -= OnTrackHostPropertyChanged;
        _composer?.HoveredPermissionId = null;
        DetachComposer();
        ResetPointerState();
        DisposeMotionValue();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (!_attached) return;
        AttachComposer(DataContext as AgentComposerCapabilities);
        RebuildStopVisuals();
        JumpFractionTo(FractionForIndex(SelectedIndex, ChoiceCount));
        UpdateVisuals();
    }

    private int ChoiceCount => _composer?.PermissionChoices.Count ?? 0;

    private int SelectedIndex
    {
        get
        {
            if (_composer is null || _composer.PermissionChoices.Count == 0) return 0;
            var selectedId = _composer.SelectedPermissionId;
            for (var i = 0; i < _composer.PermissionChoices.Count; i++)
            {
                if (string.Equals(_composer.PermissionChoices[i].Id, selectedId, StringComparison.Ordinal))
                {
                    return i;
                }
            }
            return 0;
        }
    }

    private void AttachComposer(AgentComposerCapabilities? next)
    {
        if (ReferenceEquals(_composer, next)) return;
        DetachComposer();
        _composer = next;
        if (_composer is not null)
        {
            _composer.PropertyChanged += OnComposerPropertyChanged;
            _composer.PermissionChoices.CollectionChanged += OnPermissionChoicesChanged;
        }
    }

    private void DetachComposer()
    {
        if (_composer is null) return;
        _composer.PropertyChanged -= OnComposerPropertyChanged;
        _composer.PermissionChoices.CollectionChanged -= OnPermissionChoicesChanged;
        _composer = null;
    }

    private void ResetPointerState()
    {
        _isPointerDown = false;
        _isDragging = false;
        _startedOnThumb = false;
        _isPointerHovering = false;
        _dragOffsetX = 0.0;
        _hoveredIndex = -1;
        _previewIndex = -1;
    }

    private void OnThemeStateChanged(object? sender, ArcThemeChangedEventArgs e) => UpdateVisuals();

    private void OnTrackHostPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == BoundsProperty)
        {
            UpdateVisuals();
        }
    }

    private void OnComposerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(AgentComposerCapabilities.SelectedPermissionId) || _isDragging || _committing)
        {
            return;
        }
        var target = FractionForIndex(SelectedIndex, ChoiceCount);
        if (this.IsAttachedToVisualTree())
        {
            AnimateFractionTo(target);
        }
        else
        {
            JumpFractionTo(target);
        }
        UpdateVisuals();
    }

    private void OnPermissionChoicesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RebuildStopVisuals();
        if (!_isDragging)
        {
            JumpFractionTo(FractionForIndex(SelectedIndex, ChoiceCount));
        }
        UpdateVisuals();
    }

    private void RebuildStopVisuals()
    {
        StopIconsCanvas.Children.Clear();
        _stopVisuals.Clear();

        if (_composer is null) return;

        foreach (var item in _composer.PermissionChoices)
        {
            var icon = new LucideIcon
            {
                Kind = item.DisplayIcon,
                Size = 15,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var slot = new Border
            {
                Child = icon,
            };
            slot.Classes.Add("permStopSlot");
            StopIconsCanvas.Children.Add(slot);
            _stopVisuals.Add((slot, icon));
        }
    }

    private void EnsureMotionValue(double initial)
    {
        if (_visualFraction is not null) return;
        _visualFraction = new MotionValue<double>(this, initial, MotionVectors.Double);
        _visualFraction.Changed += OnVisualFractionChanged;
    }

    private void DisposeMotionValue()
    {
        _animGeneration++;
        if (_visualFraction is null) return;
        _visualFraction.Changed -= OnVisualFractionChanged;
        _visualFraction.Dispose();
        _visualFraction = null;
    }

    private void OnVisualFractionChanged(double value)
    {
        _displayFraction = Math.Clamp(value, 0.0, 1.0);
        UpdateVisuals();
    }

    private void JumpFractionTo(double target)
    {
        _animGeneration++;
        _displayFraction = Math.Clamp(target, 0.0, 1.0);
        _visualFraction?.Jump(_displayFraction);
        UpdateVisuals();
    }

    private async void AnimateFractionTo(double target)
    {
        target = Math.Clamp(target, 0.0, 1.0);
        if (!this.IsAttachedToVisualTree())
        {
            JumpFractionTo(target);
            return;
        }
        EnsureMotionValue(_displayFraction);
        var generation = ++_animGeneration;
        var level = ArcMotion.GetEffectiveLevel(this);
        if (level != ArcMotionLevel.Full)
        {
            _visualFraction!.Jump(target);
            return;
        }
        try
        {
            await _visualFraction!.AnimateTo(target, MotionSpec.Spring(ArcSpring.Snappy));
            if (generation == _animGeneration)
            {
                _displayFraction = target;
                UpdateVisuals();
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer drag, snap, or control detachment.
        }
    }

    private void OnTrackPointerEntered(object? sender, PointerEventArgs e)
    {
        _isPointerHovering = true;
        if (!_isPointerDown)
        {
            UpdateHoverFromPoint(e.GetPosition(TrackHost));
        }
        UpdateVisuals();
    }

    private void OnTrackPointerExited(object? sender, PointerEventArgs e)
    {
        _isPointerHovering = false;
        if (!_isPointerDown)
        {
            _hoveredIndex = -1;
            _composer?.HoveredPermissionId = null;
            UpdateVisuals();
        }
    }

    private void OnTrackPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var count = ChoiceCount;
        if (!IsEnabled || count <= 1
            || (e.Pointer.Type != PointerType.Touch && !e.GetCurrentPoint(TrackOuter).Properties.IsLeftButtonPressed))
        {
            return;
        }

        TrackOuter.Focus();
        var pos = e.GetPosition(TrackHost);
        var width = TrackHost.Bounds.Width;
        var thumbCenterX = XForFraction(_displayFraction, width, count);

        _isPointerDown = true;
        _pressPoint = pos;
        e.Pointer.Capture(TrackOuter);

        if (Math.Abs(pos.X - thumbCenterX) <= ThumbRadius + 6.0)
        {
            // Grabbing the thumb directly starts dragging immediately without jumping under the cursor.
            _startedOnThumb = true;
            _isDragging = true;
            _dragOffsetX = pos.X - thumbCenterX;
            _previewIndex = IndexForFraction(_displayFraction, count);
            SetPreviewPermission(_previewIndex);
        }
        else
        {
            // Pressing elsewhere on the track previews that stop and promotes to a drag once dragged past the threshold.
            _startedOnThumb = false;
            _isDragging = false;
            _dragOffsetX = 0.0;
            var pressedIdx = IndexForFraction(FractionFromX(pos.X, width, count), count);
            _hoveredIndex = pressedIdx;
            SetPreviewPermission(pressedIdx);
        }

        UpdateVisuals();
        e.Handled = true;
    }

    private void OnTrackPointerMoved(object? sender, PointerEventArgs e)
    {
        var count = ChoiceCount;
        if (count <= 0) return;

        var pos = e.GetPosition(TrackHost);
        var width = TrackHost.Bounds.Width;

        if (_isPointerDown && count > 1)
        {
            if (!_isDragging && Math.Abs(pos.X - _pressPoint.X) >= DragThreshold)
            {
                _isDragging = true;
                _dragOffsetX = 0.0;
            }

            if (_isDragging)
            {
                var fraction = FractionFromX(pos.X - _dragOffsetX, width, count);
                JumpFractionTo(fraction);
                var previewIdx = IndexForFraction(fraction, count);
                if (previewIdx != _previewIndex)
                {
                    _previewIndex = previewIdx;
                    SetPreviewPermission(previewIdx);
                }
            }
            else
            {
                UpdateHoverFromPoint(pos);
            }

            e.Handled = true;
            return;
        }

        UpdateHoverFromPoint(pos);
    }

    private void OnTrackPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isPointerDown) return;

        var wasDragging = _isDragging;
        var startedOnThumb = _startedOnThumb;
        var dragOffset = _dragOffsetX;
        var pressX = _pressPoint.X;

        _isPointerDown = false;
        _isDragging = false;
        _startedOnThumb = false;
        _dragOffsetX = 0.0;
        _previewIndex = -1;

        if (ReferenceEquals(e.Pointer.Captured, TrackOuter))
        {
            e.Pointer.Capture(null);
        }

        var count = ChoiceCount;
        var pos = e.GetPosition(TrackHost);
        var width = TrackHost.Bounds.Width;
        var inside = pos.X >= 0.0 && pos.X <= width && pos.Y >= 0.0 && pos.Y <= TrackHost.Bounds.Height;
        if (e.Pointer.Type == PointerType.Touch || !inside)
        {
            _isPointerHovering = false;
            _hoveredIndex = -1;
        }

        if (count > 0)
        {
            var effectiveX = wasDragging ? pos.X - dragOffset : pos.X;
            var targetIdx = IndexForFraction(FractionFromX(effectiveX, width, count), count);
            var movedPastThreshold = Math.Abs(pos.X - pressX) >= DragThreshold;
            var fromDrag = wasDragging && (!startedOnThumb || movedPastThreshold);
            CommitIndex(targetIdx, animate: true, fromDrag: fromDrag);
        }
        else
        {
            UpdateVisuals();
        }

        e.Handled = true;
    }

    private void OnTrackPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_isPointerDown && !_isDragging) return;
        _isPointerDown = false;
        _isDragging = false;
        _startedOnThumb = false;
        _dragOffsetX = 0.0;
        _previewIndex = -1;
        if (e.Pointer.Type == PointerType.Touch)
        {
            _isPointerHovering = false;
            _hoveredIndex = -1;
        }
        _composer?.HoveredPermissionId = null;
        AnimateFractionTo(FractionForIndex(SelectedIndex, ChoiceCount));
        UpdateVisuals();
    }

    private void OnTrackKeyDown(object? sender, KeyEventArgs e)
    {
        var count = ChoiceCount;
        if (!IsEnabled || count <= 1) return;

        switch (e.Key)
        {
            case Key.Left or Key.Down:
                CommitIndex(Math.Max(0, SelectedIndex - 1), animate: true, fromDrag: false);
                e.Handled = true;
                break;
            case Key.Right or Key.Up:
                CommitIndex(Math.Min(count - 1, SelectedIndex + 1), animate: true, fromDrag: false);
                e.Handled = true;
                break;
            case Key.Home:
                CommitIndex(0, animate: true, fromDrag: false);
                e.Handled = true;
                break;
            case Key.End:
                CommitIndex(count - 1, animate: true, fromDrag: false);
                e.Handled = true;
                break;
        }
    }

    private void UpdateHoverFromPoint(Point pos)
    {
        var count = ChoiceCount;
        var width = TrackHost.Bounds.Width;
        if (count <= 0 || width < ThumbSize) return;

        var idx = IndexForFraction(FractionFromX(pos.X, width, count), count);
        if (idx != _hoveredIndex)
        {
            _hoveredIndex = idx;
            SetPreviewPermission(idx);
            UpdateVisuals();
        }
    }

    private void SetPreviewPermission(int index)
    {
        if (_composer is null || index < 0 || index >= _composer.PermissionChoices.Count) return;
        _composer.HoveredPermissionId = _composer.PermissionChoices[index].Id;
    }

    private void CommitIndex(int index, bool animate, bool fromDrag)
    {
        if (_composer is null || _composer.PermissionChoices.Count == 0) return;

        var count = _composer.PermissionChoices.Count;
        index = Math.Clamp(index, 0, count - 1);
        var item = _composer.PermissionChoices[index];
        var targetFraction = FractionForIndex(index, count);

        _committing = true;
        try
        {
            _composer.HoveredPermissionId = null;
            var args = new PermissionPickedEventArgs(PermissionPickedEvent, item.Id, fromDrag);
            RaiseEvent(args);
            if (!args.Handled && !string.Equals(_composer.SelectedPermissionId, item.Id, StringComparison.Ordinal))
            {
                _composer.SelectedPermissionId = item.Id;
            }
        }
        finally
        {
            _committing = false;
        }

        if (animate)
        {
            AnimateFractionTo(targetFraction);
        }
        else
        {
            JumpFractionTo(targetFraction);
        }
        UpdateVisuals();
    }

    private void UpdateVisuals()
    {
        var count = ChoiceCount;
        var width = TrackHost.Bounds.Width;
        if (_composer is null || count == 0 || width < ThumbSize)
        {
            ThumbBorder.IsVisible = false;
            TrackFill.IsVisible = false;
            return;
        }

        ThumbBorder.IsVisible = true;
        TrackFill.IsVisible = true;

        var thumbCenterX = XForFraction(_displayFraction, width, count);
        var visualIndex = IndexForFraction(_displayFraction, count);
        var accentColor = InterpolateAccentColor(_displayFraction);
        var isDark = ArcTheme.Manager.IsDark;

        _thumbAccentBrush.Color = accentColor;
        _trackFillStart.Color = Color.FromArgb(isDark ? (byte)0x16 : (byte)0x14, accentColor.R, accentColor.G, accentColor.B);
        _trackFillMid.Color = Color.FromArgb(isDark ? (byte)0x2E : (byte)0x26, accentColor.R, accentColor.G, accentColor.B);
        _trackFillEnd.Color = Color.FromArgb(isDark ? (byte)0x4C : (byte)0x42, accentColor.R, accentColor.G, accentColor.B);
        TrackFill.Width = Math.Clamp(thumbCenterX + EdgePad, TrackHeight, width);

        ThumbIcon.Kind = _composer.PermissionChoices[visualIndex].DisplayIcon;
        _thumbTranslate.X = thumbCenterX - ThumbRadius;

        var reduceMotion = ArcMotion.GetEffectiveLevel(this) != ArcMotionLevel.Full;
        var scale = reduceMotion
            ? 1.0
            : _isDragging ? 1.08 : _isPointerHovering ? 1.04 : 1.0;
        _thumbScale.ScaleX = scale;
        _thumbScale.ScaleY = scale;

        var slotTop = (TrackHeight - ThumbSize) * 0.5;
        for (var i = 0; i < _stopVisuals.Count && i < count; i++)
        {
            var (slot, _) = _stopVisuals[i];
            var stopX = XForFraction(FractionForIndex(i, count), width, count);
            Canvas.SetLeft(slot, stopX - ThumbRadius);
            Canvas.SetTop(slot, slotTop);
            slot.Classes.Set("hovered", !_isDragging && i == _hoveredIndex && i != visualIndex);

            // Fade stationary icons smoothly as the opaque white thumb passes over them.
            var dist = Math.Abs(thumbCenterX - stopX);
            slot.Opacity = Math.Clamp((dist - 8.0) / 10.0, 0.0, 1.0);
        }
    }

    private Color InterpolateAccentColor(double fraction)
    {
        var choices = _composer?.PermissionChoices;
        if (choices is null || choices.Count == 0) return DefaultAccentColor;
        if (choices.Count == 1) return ExtractAccentColor(choices[0]);

        var scaled = Math.Clamp(fraction, 0.0, 1.0) * (choices.Count - 1);
        var lo = Math.Clamp((int)Math.Floor(scaled), 0, choices.Count - 1);
        var hi = Math.Clamp(lo + 1, 0, choices.Count - 1);
        var t = scaled - lo;
        return LerpColor(ExtractAccentColor(choices[lo]), ExtractAccentColor(choices[hi]), t);
    }

    private static Color ExtractAccentColor(ComposerChoiceItem item) =>
        item.AccentBrush is ISolidColorBrush solid ? solid.Color : DefaultAccentColor;

    private static Color LerpColor(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        return Color.FromArgb(
            (byte)Math.Round(a.A + (b.A - a.A) * t),
            (byte)Math.Round(a.R + (b.R - a.R) * t),
            (byte)Math.Round(a.G + (b.G - a.G) * t),
            (byte)Math.Round(a.B + (b.B - a.B) * t));
    }

    internal static double FractionForIndex(int index, int count) =>
        count <= 1 ? 0.0 : Math.Clamp(index / (double)(count - 1), 0.0, 1.0);

    internal static int IndexForFraction(double fraction, int count) =>
        count <= 1 ? 0 : Math.Clamp((int)Math.Round(Math.Clamp(fraction, 0.0, 1.0) * (count - 1)), 0, count - 1);

    internal static double XForFraction(double fraction, double width, int count)
    {
        if (count <= 1) return width * 0.5;
        var usable = Math.Max(0.0, width - EdgePad * 2.0);
        return EdgePad + Math.Clamp(fraction, 0.0, 1.0) * usable;
    }

    internal static double FractionFromX(double x, double width, int count)
    {
        if (count <= 1) return 0.0;
        var usable = Math.Max(1.0, width - EdgePad * 2.0);
        return Math.Clamp((x - EdgePad) / usable, 0.0, 1.0);
    }
}
