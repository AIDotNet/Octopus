
namespace Octopus.Mobile.Account;

/// <summary>The balance and topping it up.</summary>
public partial class WalletPage
{
    protected override void OnOpened() => Vm.ToastRequested += OnToastRequested;

    protected override void Close() => Vm.ToastRequested -= OnToastRequested;

    private void OnToastRequested(string message) => Toasts.Show(message);
}
