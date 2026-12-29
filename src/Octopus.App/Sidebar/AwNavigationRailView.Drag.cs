using AwAUI.Platform;
using AwAUI.UI;
using K = Octopus.App.Localization.AppLangResourceKind;

namespace Octopus.App.Sidebar;

public sealed partial class AwNavigationRailView
{
    private Item? _pressed;
    private Item? _dragging;
    private long _pointerId;
    private double _pointerX;
    private double _pointerY;
    private int _dropIndex = -1;
    private bool _fromPicker;
    private bool _suppressClick;
    private bool IsRemoving { get; set; }

    private string SlotClass(int index) => index == _dropIndex ? "octopus-nav-slot insert" : "octopus-nav-slot";

    private void BeginDrag(Item item, PointerEvent e, bool fromPicker = false)
    {
        if (AwSidebarStyles.IsContextMenuGesture(e))
        {
            if (!fromPicker) ClosePicker();
            return;
        }
        if (e.PointerType == PointerType.Mouse && e.Button != PointerButtons.Left && !e.Buttons.HasFlag(PointerButtons.Left))
        {
            return;
        }

        _suppressClick = false;
        _fromPicker = fromPicker;
        _pressed = item;
        _pointerId = e.PointerId;
        _pointerX = e.Position.X;
        _pointerY = e.Position.Y;
        // Keep the initial movement even if the pointer leaves a small button in one frame.
        e.CurrentTarget?.SetPointerCapture(e.PointerId);
    }

    private void MoveDrag(PointerEvent e)
    {
        if (_pressed is null || _pointerId != e.PointerId) return;

        if (_dragging is null)
        {
            if (e.PointerType == PointerType.Mouse && !e.Buttons.HasFlag(PointerButtons.Left))
            {
                CancelDrag();
                return;
            }

            var dx = e.Position.X - _pointerX;
            var dy = e.Position.Y - _pointerY;
            if ((dx * dx) + (dy * dy) < 25) return;

            _dragging = _pressed;
            _suppressClick = true;
            _rail.Current?.SetPointerCapture(_pointerId);
            _rail.Current?.Focus();
        }

        UpdateTarget(e);
        Invalidate();
        e.StopPropagation();
    }

    private void UpdateTarget(PointerEvent e)
    {
        _pointerX = e.Position.X;
        _pointerY = e.Position.Y;
        _dropIndex = -1;
        IsRemoving = false;
        if (_rail.Current is not { } rail || _more.Current is not { } more) return;

        var bounds = rail.GetBoundingClientRect();
        var end = more.GetBoundingClientRect();
        // Empty space below More appends a shortcut. Reserve the bottom area for settings and the device.
        var limit = Math.Max(end.Bottom, bounds.Bottom - FooterHeight);
        if (_pointerX < bounds.Left || _pointerX > bounds.Right || _pointerY < bounds.Top || _pointerY > limit)
        {
            return;
        }

        if (!_fromPicker && _dragging is { Required: false }
            && _pointerX >= end.Left && _pointerX <= end.Right && _pointerY >= end.Top && _pointerY <= end.Bottom)
        {
            IsRemoving = true;
            return;
        }

        // Layout bounds include the window caption and scale, including a partially collapsed sidebar.
        _dropIndex = 0;
        foreach (var element in rail.ElementChildren)
        {
            if (element.GetAttribute("data-nav-slot") is null) continue;
            var rect = element.GetBoundingClientRect();
            if (_pointerY < rect.Top + (rect.Height / 2)) break;
            _dropIndex++;
        }
    }

    private void ReleaseDrag(PointerEvent e)
    {
        if (_pressed is null || _pointerId != e.PointerId) return;
        _pressed = null;
        if (_dragging is not { } item) return;

        UpdateTarget(e);
        if (IsRemoving)
        {
            Layout?.Navigation.Unpin(item.Id);
        }
        else if (_dropIndex >= 0)
        {
            Place(item.Id, _dropIndex);
        }

        CancelDrag();
        e.StopPropagation();
    }

    private void CancelDrag()
    {
        _pressed = null;
        if (_dragging is null) return;

        _rail.Current?.ReleasePointerCapture(_pointerId);
        _dragging = null;
        _dropIndex = -1;
        IsRemoving = false;
        if (IsMounted)
        {
            // A synthesized click can follow pointer-up. Keyboard activation must still work on the next frame.
            Root?.RequestAfterLayout(() => _suppressClick = false);
            Invalidate();
        }
    }

    private Portal BuildGhost(Item item) => new()
    {
        ZOrder = 52,
        Children =
        [
            new Div
            {
                Class = "octopus-nav-ghost",
                Style = FormattableString.Invariant($"left:{_pointerX - 18:0.##}px;top:{_pointerY - 18:0.##}px;"),
                Attributes = { ["data-slot"] = "navigation-ghost" },
                Children = IsRemoving
                    ? [Glyph(AwSidebarStyles.PinOffIcon), new Text(T(K.NavigationDropUnpin)) { Class = "octopus-nav-drop-hint" }]
                    : [Glyph(item.Icon)],
            },
        ],
    };

    private bool Dismiss()
    {
        if (_dragging is not null)
        {
            CancelDrag();
            return true;
        }

        if (!_open) return false;
        ClosePicker(restoreFocus: true);
        return true;
    }

    private void HandleKey(KeyEvent e)
    {
        if ((e.Key == "Escape" || e.PhysicalKey == PhysicalKey.Escape) && Dismiss())
        {
            e.PreventDefault();
            e.StopPropagation();
        }
    }
}
