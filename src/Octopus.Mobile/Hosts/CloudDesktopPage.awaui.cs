using Octopus.RemoteDesktop.AwAUI;

namespace Octopus.Mobile.Hosts;

public partial class CloudDesktopPage
{
    private RemoteDesktopSurface? _surface;

    // One surface for one connection, whatever is rebuilt around it: it holds the pointer's place, which the keys below
    // act on. A new one in every build would be thrown away and leave them talking to a surface nobody sees.
    private RemoteDesktopSurface SurfaceOf(RemoteDesktopSession session)
    {
        if (_surface is null || !ReferenceEquals(_surface.Client, session.Rfb))
        {
            _surface = new RemoteDesktopSurface { Client = session.Rfb, AutoResizeRemote = false };
        }
        _surface.InputMode = Vm.IsTrackpad ? RemoteDesktopInputMode.Trackpad : RemoteDesktopInputMode.Direct;
        _surface.Zoom = Vm.Zoom;
        return _surface;
    }

    private void SendDraft()
    {
        if (!Vm.CanSendText || _surface is null) return;
        _surface.SendText(Vm.TextDraft);
        Vm.TextDraft = "";
    }
}
