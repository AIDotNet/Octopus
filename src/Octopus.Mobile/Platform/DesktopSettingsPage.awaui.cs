
namespace Octopus.Mobile.Platform;

/// <summary>The settings of a computer, changed from the phone.</summary>
public partial class DesktopSettingsPage
{
    protected override void OnOpened() => Vm.ToastRequested += OnToastRequested;

    protected override void Close() => Vm.ToastRequested -= OnToastRequested;

    private void OnToastRequested(string message) => Toasts.Show(message);
}
