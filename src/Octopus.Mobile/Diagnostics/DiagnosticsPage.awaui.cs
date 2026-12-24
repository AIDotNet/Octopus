
namespace Octopus.Mobile.Diagnostics;

/// <summary>Consent to diagnostics, what was recorded, and sending it.</summary>
public partial class DiagnosticsPage
{
    protected override void OnOpened() => Vm.ToastRequested += OnToastRequested;

    protected override void Close() => Vm.ToastRequested -= OnToastRequested;

    private void OnToastRequested(string message) => Toasts.Show(message);
}
