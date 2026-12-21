using Octopus.Core.Agents;
using Octopus.Mobile.Bots;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Workspace;
using Xunit;

namespace Octopus.Mobile.Tests;

public sealed class MobileIssueRegressionTests
{
    [Fact]
    public async Task DevicesTabView_RemoveHostAsync_RemovesStaleCloudHostFromWorkspace()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        MobileLangResources.SetLanguage("en-US");

        var staleCloud = new RemoteHost("cloud:old-machine", "Old Cloud Host", HostLink.Offline, isPaired: true)
        {
            IsCloud = true,
            CloudMachineId = "old-machine",
        };
        session.Workspace.Hosts.Clear();
        session.Workspace.Hosts.Add(staleCloud);

        var view = new DevicesTabView { Workspace = session.Workspace };
        using var mounted = session.MountNode(view);
        session.PumpFrames(3);
        mounted.Host.RunFrame();

        Assert.Single(session.Workspace.Hosts);
        await session.Workspace.RemoveHostAsync(staleCloud, ct);
        Assert.Empty(session.Workspace.Hosts);
    }

    [Fact]
    public async Task BotDetailPage_SettingsTab_AllowsSelectingProviderAndShowsProviderInModelList()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        MobileLangResources.SetLanguage("en-US");

        var host = session.Workspace.Hosts[0];
        var bot = host.Bots[0];
        var page = new BotDetailPage
        {
            Bot = bot,
            InitialTab = BotDetailTab.Settings,
            Workspace = session.Workspace,
            SafeArea = session.Bridge.SafeArea,
        };
        using var mounted = session.MountNode(page);
        await page.LoadBotConfigOptionsAsync(ct);
        session.PumpFrames(4);
        mounted.Host.RunFrame();

        Assert.NotNull(MobileAwTestSession.FindByTestId(mounted.Root.RootElement, "bot-provider-picker"));
        Assert.NotNull(MobileAwTestSession.FindByTestId(mounted.Root.RootElement, "bot-model-config-card"));
        Assert.NotNull(MobileAwTestSession.FindByTestId(mounted.Root.RootElement, "bot-model-list"));

        await page.SelectProviderAsync(AgentBackendRefs.Provider("openrouter"), ct);
        await page.SelectModelAsync("gpt-5.4", ct);

        Assert.Equal("provider:openrouter", bot.BackendRef);
        Assert.Equal("gpt-5.4", bot.Model);
    }
}
