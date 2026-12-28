using Octopus.Mobile.Common;
using Octopus.Mobile.Common.Ui;
using Octopus.Mobile.Shell;

namespace Octopus.Mobile.Hosts;

/// <summary>The computers of the account and the cloud computer.</summary>
public partial class HostsPage
{
    private readonly PageRefresh _refresh;

    public HostsPage() => _refresh = new PageRefresh(TimeSpan.FromSeconds(10), PollHosts);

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
    }

    protected override void Close() => _refresh.Close();

    private void RefreshHosts() => Vm.RefreshAsync().SafeFireAndForget("HOSTS");
    private void PollHosts() => Vm.RefreshOnPollAsync().SafeFireAndForget("HOSTS");
}
