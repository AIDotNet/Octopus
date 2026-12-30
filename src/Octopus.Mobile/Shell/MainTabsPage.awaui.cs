using Octopus.Mobile.Common;
using Octopus.Mobile.Common.Ui;

namespace Octopus.Mobile.Shell;

/// <summary>The first page: Activity, Bots, Computers and Me over a bar of glass.</summary>
public partial class MainTabsPage
{
    private readonly PageRefresh _refresh;

    public MainTabsPage() => _refresh = new PageRefresh(TimeSpan.FromSeconds(10), PollHosts);

    internal void ShowNotice(string message) => Toasts.Show(message);

    protected override void OnOpened()
    {
        _refresh.Open();
        if (_refresh.IsShown) UiDispatcher.Post(RefreshHosts);
    }

    public override void OnCovered() => _refresh.Cover();

    public override void OnRevealed()
    {
        _refresh.Reveal();
        if (!_refresh.IsShown) return;
        Vm.RefreshRelativeTimes();
        Vm.RefreshOnRevealAsync().SafeFireAndForget("HOSTS");
        if (Vm.IsAccountTab && Vm.Account.IsSignedIn) Vm.Account.RefreshWalletQuietlyAsync().SafeFireAndForget("WALLET");
    }

    protected override void Close() => _refresh.Close();

    private void RefreshHosts() => Vm.RefreshAsync().SafeFireAndForget("HOSTS");
    private void PollHosts() => Vm.RefreshOnPollAsync().SafeFireAndForget("HOSTS");
}
