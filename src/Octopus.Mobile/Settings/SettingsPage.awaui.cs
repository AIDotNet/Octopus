
namespace Octopus.Mobile.Settings;

/// <summary>The preferences of the app.</summary>
public partial class SettingsPage
{
    protected override void OnOpened() => Vm.ToastRequested += OnToastRequested;

    protected override void Close() => Vm.ToastRequested -= OnToastRequested;

    private void OnToastRequested(string message) => Toasts.Show(message);
}
