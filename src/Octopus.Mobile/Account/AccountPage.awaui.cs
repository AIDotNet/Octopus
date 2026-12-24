using Octopus.Mobile.Common;

namespace Octopus.Mobile.Account;

/// <summary>The account and its services as a page of its own.</summary>
public partial class AccountPage
{
    protected override void OnOpened()
    {
        if (Vm.IsSignedIn) Vm.RefreshWalletQuietlyAsync().SafeFireAndForget("WALLET");
    }
}
