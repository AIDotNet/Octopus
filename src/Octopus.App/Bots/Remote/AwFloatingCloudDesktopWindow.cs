using System.Globalization;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Remote.Client;
using Component = AwAUI.UI.Component;

namespace Octopus.App.Bots.Remote;

/// <summary>
/// Draggable, 8-direction resizable in-window floating mini-window hosting <see cref="AwCloudDesktopPaneView"/>.
/// Allows interacting with the Octopus Cloud desktop alongside Bot chat and panels without leaving the main window.
/// </summary>
public sealed class AwFloatingCloudDesktopWindow : Component
{
    private const double DefaultWidth = 840.0;
    private const double DefaultHeight = 560.0;
    private const double MinWidth = 420.0;
    private const double MinHeight = 300.0;
    private const double EdgeMargin = 16.0;
    private const double MinVisibleHeaderWidth = 140.0;

    [Flags]
    private enum ResizeEdges
    {
        None = 0,
        Left = 1 << 0,
        Right = 1 << 1,
        Top = 1 << 2,
        Bottom = 1 << 3,
    }

    private bool _positionInitialized;
    private double _x = 120.0;
    private double _y = 64.0;
    private double _width = DefaultWidth;
    private double _height = DefaultHeight;
    private bool _isMaximized;

    private bool _dragging;
    private ResizeEdges _resizing = ResizeEdges.None;
    private double _pointerStartX;
    private double _pointerStartY;
    private double _startX;
    private double _startY;
    private double _startWidth;
    private double _startHeight;

    public CloudBotTarget Target { get; set; } = CloudBotTarget.NotCloud;
    public RemoteHostClient? Client { get; set; }
    public Func<string?, RemoteHostClient?>? ClientResolver { get; set; }
    public Action? OnClose { get; set; }

    protected override void OnMount()
    {
        AwBotsStyles.EnsureRegistered();
        EnsureInitialBounds();
    }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (AwFloatingCloudDesktopWindow)other;
        Target = o.Target;
        Client = o.Client;
        ClientResolver = o.ClientResolver;
        OnClose = o.OnClose;
    }

    protected override Node Build()
    {
        EnsureInitialBounds();
        var (vw, vh) = GetViewportBounds();
        string style;
        if (_isMaximized)
        {
            style = string.Create(
                CultureInfo.InvariantCulture,
                $"left: {EdgeMargin:0}px; top: {EdgeMargin:0}px; right: {EdgeMargin:0}px; bottom: {EdgeMargin:0}px;");
        }
        else
        {
            var clampedW = Math.Clamp(_width, MinWidth, Math.Max(MinWidth, vw - (EdgeMargin * 2)));
            var clampedH = Math.Clamp(_height, MinHeight, Math.Max(MinHeight, vh - (EdgeMargin * 2)));
            var maxX = Math.Max(EdgeMargin, vw - MinVisibleHeaderWidth);
            var maxY = Math.Max(EdgeMargin, vh - 48.0);
            var clampedX = Math.Clamp(_x, -(clampedW - MinVisibleHeaderWidth), maxX);
            var clampedY = Math.Clamp(_y, EdgeMargin * 0.5, maxY);
            style = string.Create(
                CultureInfo.InvariantCulture,
                $"left: {clampedX:0}px; top: {clampedY:0}px; width: {clampedW:0}px; height: {clampedH:0}px;");
        }

        var children = new NodeList
        {
            new Div
            {
                Class = "octo-cloud-desktop-float-body",
                Children =
                {
                    new AwCloudDesktopPaneView
                    {
                        Key = $"floating-cloud-desktop-{Target.HostDeviceId}",
                        Target = Target,
                        Client = Client,
                        ClientResolver = ClientResolver,
                        IsMaximized = _isMaximized,
                        IsFloating = true,
                        OnToggleMaximize = ToggleMaximize,
                        OnClose = OnClose,
                        OnHeaderPointerDown = HandleDragStart,
                        OnHeaderPointerMove = HandleDragMove,
                        OnHeaderPointerUp = HandleDragEnd,
                        OnHeaderDoubleClick = ToggleMaximize,
                    },
                },
            },
        };

        if (!_isMaximized)
        {
            children.Add(BuildResizeGrip("octo-cloud-desktop-resize-n", ResizeEdges.Top));
            children.Add(BuildResizeGrip("octo-cloud-desktop-resize-s", ResizeEdges.Bottom));
            children.Add(BuildResizeGrip("octo-cloud-desktop-resize-w", ResizeEdges.Left));
            children.Add(BuildResizeGrip("octo-cloud-desktop-resize-e", ResizeEdges.Right));
            children.Add(BuildResizeGrip("octo-cloud-desktop-resize-nw", ResizeEdges.Top | ResizeEdges.Left));
            children.Add(BuildResizeGrip("octo-cloud-desktop-resize-ne", ResizeEdges.Top | ResizeEdges.Right));
            children.Add(BuildResizeGrip("octo-cloud-desktop-resize-sw", ResizeEdges.Bottom | ResizeEdges.Left));
            children.Add(BuildResizeGrip("octo-cloud-desktop-resize-se", ResizeEdges.Bottom | ResizeEdges.Right));
        }

        return new Div
        {
            Class = "octo-cloud-desktop-float",
            Style = style,
            Attributes =
            {
                ["data-slot"] = "cloud-desktop-floating-window",
                ["data-maximized"] = _isMaximized ? "true" : "false",
                ["data-host-id"] = Target.HostDeviceId,
            },
            Children = children,
        };
    }

    private Node BuildResizeGrip(string cssClass, ResizeEdges edges) =>
        new Div
        {
            Class = cssClass,
            Attributes = { ["data-resize"] = edges.ToString().ToLowerInvariant() },
            OnPointerDown = e => HandleResizeStart(e, edges),
            OnPointerMove = HandleResizeMove,
            OnPointerUp = HandleResizeEnd,
            OnPointerCancel = HandleResizeEnd,
        };

    private (double Width, double Height) GetViewportBounds()
    {
        var size = Root?.ViewportSize;
        var vw = size is { Width: > 100 } ? size.Value.Width : 1280.0;
        var vh = size is { Height: > 100 } ? size.Value.Height : 800.0;
        return (vw, vh);
    }

    private void EnsureInitialBounds()
    {
        if (_positionInitialized) return;
        var (vw, vh) = GetViewportBounds();
        _width = Math.Clamp(Math.Round(vw * 0.62), MinWidth, Math.Min(DefaultWidth, Math.Max(MinWidth, vw - 48.0)));
        _height = Math.Clamp(Math.Round(vh * 0.68), MinHeight, Math.Min(DefaultHeight, Math.Max(MinHeight, vh - 72.0)));
        _x = Math.Max(EdgeMargin, Math.Round((vw - _width) * 0.5));
        _y = Math.Max(EdgeMargin + 24.0, Math.Round((vh - _height) * 0.5));
        _positionInitialized = true;
    }

    private void ToggleMaximize()
    {
        _isMaximized = !_isMaximized;
        _dragging = false;
        _resizing = ResizeEdges.None;
        Invalidate();
    }

    private void HandleDragStart(PointerEvent e)
    {
        if (e.Button != PointerButtons.Left || _isMaximized) return;
        _dragging = true;
        _resizing = ResizeEdges.None;
        _pointerStartX = e.Position.X;
        _pointerStartY = e.Position.Y;
        _startX = _x;
        _startY = _y;
        e.CurrentTarget?.SetPointerCapture(e.PointerId);
        e.PreventDefault();
        e.StopPropagation();
    }

    private void HandleDragMove(PointerEvent e)
    {
        if (!_dragging) return;
        var (vw, vh) = GetViewportBounds();
        var dx = e.Position.X - _pointerStartX;
        var dy = e.Position.Y - _pointerStartY;
        _x = Math.Clamp(_startX + dx, -(_width - MinVisibleHeaderWidth), Math.Max(EdgeMargin, vw - MinVisibleHeaderWidth));
        _y = Math.Clamp(_startY + dy, EdgeMargin * 0.5, Math.Max(EdgeMargin, vh - 48.0));
        e.PreventDefault();
        e.StopPropagation();
        Invalidate();
    }

    private void HandleDragEnd(PointerEvent e)
    {
        if (!_dragging) return;
        _dragging = false;
        e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
        e.PreventDefault();
        e.StopPropagation();
    }

    private void HandleResizeStart(PointerEvent e, ResizeEdges edges)
    {
        if (e.Button != PointerButtons.Left || _isMaximized) return;
        _resizing = edges;
        _dragging = false;
        _pointerStartX = e.Position.X;
        _pointerStartY = e.Position.Y;
        _startX = _x;
        _startY = _y;
        _startWidth = _width;
        _startHeight = _height;
        e.CurrentTarget?.SetPointerCapture(e.PointerId);
        e.PreventDefault();
        e.StopPropagation();
    }

    private void HandleResizeMove(PointerEvent e)
    {
        if (_resizing == ResizeEdges.None) return;
        var (vw, vh) = GetViewportBounds();
        var maxW = Math.Max(MinWidth, vw - (EdgeMargin * 2));
        var maxH = Math.Max(MinHeight, vh - (EdgeMargin * 2));
        var dx = e.Position.X - _pointerStartX;
        var dy = e.Position.Y - _pointerStartY;

        var nextX = _startX;
        var nextY = _startY;
        var nextW = _startWidth;
        var nextH = _startHeight;

        if (_resizing.HasFlag(ResizeEdges.Right))
        {
            nextW = Math.Clamp(_startWidth + dx, MinWidth, maxW);
        }

        if (_resizing.HasFlag(ResizeEdges.Left))
        {
            var clampedW = Math.Clamp(_startWidth - dx, MinWidth, maxW);
            nextX = _startX + (_startWidth - clampedW);
            nextW = clampedW;
        }

        if (_resizing.HasFlag(ResizeEdges.Bottom))
        {
            nextH = Math.Clamp(_startHeight + dy, MinHeight, maxH);
        }

        if (_resizing.HasFlag(ResizeEdges.Top))
        {
            var clampedH = Math.Clamp(_startHeight - dy, MinHeight, maxH);
            nextY = Math.Max(EdgeMargin * 0.5, _startY + (_startHeight - clampedH));
            nextH = _startY + _startHeight - nextY;
            if (nextH < MinHeight)
            {
                nextH = MinHeight;
                nextY = _startY + _startHeight - MinHeight;
            }
        }

        _x = nextX;
        _y = nextY;
        _width = nextW;
        _height = nextH;
        e.PreventDefault();
        e.StopPropagation();
        Invalidate();
    }

    private void HandleResizeEnd(PointerEvent e)
    {
        if (_resizing == ResizeEdges.None) return;
        _resizing = ResizeEdges.None;
        e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
        e.PreventDefault();
        e.StopPropagation();
    }
}
