using Octopus.Mobile.Account;
using Octopus.Mobile.Demo;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using Xunit;

namespace Octopus.Mobile.Tests;

public sealed class MobileWalletTests
{
    [Fact]
    public async Task MeTab_ShowsWalletCardAndOpensDedicatedWalletPage()
    {
        var workspace = new DemoWorkspace();
        var account = new DemoAccount();
        var navigator = new RecordingWalletNavigator();

        using var hostsVm = new HostsViewModel(workspace, account, navigator);

        // Signed-in device shows the CoWork Wallet card in the "Me" tab with live balance.
        Assert.True(hostsVm.ShowMeWalletCard);
        Assert.True(hostsVm.IsWalletActive);
        Assert.Equal("$42.80", hostsVm.WalletBalanceDisplay);

        // Tapping the Wallet card / Top Up button navigates to ShowWallet().
        hostsVm.OpenWalletCommand.Execute(null);
        Assert.Equal(1, navigator.WalletOpens);

        // Dedicated Mobile Wallet page loads balance, teams, currencies, and completes Stripe top-up.
        Uri? openedCheckout = null;
        using var walletVm = new WalletViewModel(
            workspace,
            account,
            navigator,
            openBrowser: uri => openedCheckout = uri,
            pollInterval: TimeSpan.FromMilliseconds(20),
            autoLoad: false);

        await walletVm.RefreshAsync();
        Assert.True(walletVm.ShowWalletContent);
        Assert.Equal("$42.80", walletVm.AvailableBalanceText);
        Assert.Equal("$32.80", walletVm.CashBalanceText);
        Assert.Equal("$10.00", walletVm.GiftBalanceText);
        Assert.True(walletVm.HasMultipleTeams);
        Assert.True(walletVm.HasMultipleCurrencies);
        Assert.True(walletVm.CanSubmitRecharge);

        // Switch payment currency to HKD -> amount cards display converted estimate.
        var hkdOption = walletVm.CurrencyOptions.First(c => c.Code == "HKD");
        hkdOption.SelectCommand.Execute(null);
        var tier50 = walletVm.AmountOptions.First(a => a.Amount == 50m);
        tier50.SelectCommand.Execute(null);
        Assert.Equal(50m, walletVm.SelectedAmount);
        Assert.True(tier50.HasSecondaryText);
        Assert.Contains("HK$", tier50.SecondaryText);

        // Trigger direct top-up -> opens Stripe Checkout URL in system browser and updates balance after settlement.
        await walletVm.StartRechargeAsync();
        Assert.NotNull(openedCheckout);
        Assert.StartsWith("https://checkout.stripe.com/", openedCheckout!.AbsoluteUri, StringComparison.Ordinal);
        Assert.True(walletVm.HasActiveOrder);

        // Wait for order polling to confirm settlement and auto-refresh wallet balance ($42.80 + $50 = $92.80).
        Assert.True(Phone.Until(() => walletVm.AvailableBalanceText == "$92.80"), "wallet balance refreshes automatically after top-up settlement");
        Assert.Equal("$92.80", hostsVm.WalletBalanceDisplay);
    }

    [Fact]
    public async Task Ios_Wallet_IsStrictlyReadOnlyWithoutExternalTopUpOrPortalLinks()
    {
        var prevTopUp = MobileHost.SupportsExternalTopUp;
        try
        {
            MobileHost.SupportsExternalTopUp = false;
            var workspace = new DemoWorkspace();
            var account = new DemoAccount();
            var navigator = new RecordingWalletNavigator();

            using var hostsVm = new HostsViewModel(workspace, account, navigator);
            Assert.True(hostsVm.ShowMeWalletCard);
            Assert.Equal("查看", hostsVm.WalletMeActionText);

            Uri? opened = null;
            using var walletVm = new WalletViewModel(
                workspace,
                account,
                navigator,
                openBrowser: uri => opened = uri,
                pollInterval: TimeSpan.FromMilliseconds(20),
                autoLoad: false);
            using var screen = new Screen(new WalletPage { Vm = walletVm });

            await walletVm.RefreshAsync();
            Assert.True(walletVm.ShowWalletContent);
            Assert.Equal("$42.80", walletVm.AvailableBalanceText);
            Assert.False(walletVm.SupportsExternalTopUp);
            Assert.False(walletVm.ShowRechargeCard);
            Assert.False(walletVm.ShowOrderCard);
            Assert.False(walletVm.ShowExternalPortalButton);
            Assert.False(walletVm.CanSubmitRecharge);
            Assert.Empty(walletVm.AmountOptions);
            Phone.Pump();
            Assert.False(screen.Find("WalletRechargeCard") is not null);
            Assert.False(screen.Find("WalletOpenCoWorkButton") is not null);

            await walletVm.StartRechargeAsync();
            Assert.Null(opened);
            Assert.False(walletVm.HasActiveOrder);
        }
        finally
        {
            MobileHost.SupportsExternalTopUp = prevTopUp;
        }
    }

    private sealed class RecordingWalletNavigator : INavigator
    {
        public int WalletOpens { get; private set; }

        public void ShowWallet() => WalletOpens++;
        public void ShowHost(RemoteHost host, string? initialProjectGroupKey = null, string? initialExpandedProjectId = null) { }
        public void ShowSession(RemoteSession session) { }
        public void ShowConversation(RemoteSession session) { }
        public void ShowSessionDetails(RemoteSession session) { }
        public void ShowFolderPicker(RemoteHost host, Action<RemoteProject>? created = null) { }
        public void ShowFiles(RemoteProject project, string? folder = null) { }
        public void ShowFile(RemoteProject project, string path, string? location = null) { }
        public void ShowChanges(RemoteProject project, string? workspacePath = null) { }
        public void ShowDiff(RemoteProject project, string? workspacePath, RemoteChange change) { }
        public void ShowPairing(RemoteHost host) { }
        public void ShowAccessPassword(RemoteHost host) { }
        public void ShowPairing(string hostName, PairingAttempt attempt) { }
        public void ShowAddHost() { }
        public void ShowSignIn() { }
        public void ShowCustomServer() { }
        public void ShowFirst() { }
        public void Back() { }
    }
}
