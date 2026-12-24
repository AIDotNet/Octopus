using Octopus.Mobile.Common.Ui;

namespace Octopus.Mobile.Common;

/// <summary>The popover menu of a session with the sheets for its branches and the other sessions of the project.</summary>
public partial class SessionWorkspaceOverlay : IOpenOverlay
{
    private bool _isTracked;

    public void DismissByBack() => Execute(Vm.ClosePopoverCommand);

    protected override void OnUnmount()
    {
        OpenOverlays.Remove(this);
        _isTracked = false;
        base.OnUnmount();
    }

    // The sheets report themselves; the popover is part of this component, so it counts as open with it.
    private Action? TrackPopover()
    {
        if (_isTracked == Vm.IsPopoverOpen) return null;
        _isTracked = Vm.IsPopoverOpen;
        if (_isTracked) OpenOverlays.Add(this);
        else OpenOverlays.Remove(this);
        return null;
    }
}
