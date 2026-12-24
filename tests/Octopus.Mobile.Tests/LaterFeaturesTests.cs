using Octopus.Mobile.Demo;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Remote;
using Octopus.Mobile.Teams;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Relay;
using Octopus.Remote.Security;
using Octopus.Mobile.Shell;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>What came to the phone after the move to AwAUI: cloud desktop, teams, provider import, removing a computer.</summary>
public sealed class LaterFeaturesTests
{
    private static PairedPeer Peer(string id, DeviceKind kind) => new() { Id = id, Name = id, Kind = kind };

    [Fact]
    public void A_cloud_pairing_the_account_no_longer_has_is_stale_but_the_current_cloud_computer_and_desktops_are_not()
    {
        var paired = new[] { Peer("gone", DeviceKind.Cloud), Peer("current", DeviceKind.Cloud), Peer("kept", DeviceKind.Cloud), Peer("home", DeviceKind.Desktop) };
        var machine = new MobileCloudMachine("m1", "Cloud", "current", "running", "", true, false, 1000, 1024, 10, 10, 0, 0, 0, 0, null);
        var devices = new[] { new RelayDevice("kept", "kept", "cloud", true, false, DateTimeOffset.UtcNow) };

        var stale = RemoteWorkspace.StaleCloudPeers(paired, devices, machine);

        Assert.Equal(["gone"], stale.Select(peer => peer.Id));
    }

    [Fact]
    public async Task Removing_a_computer_takes_it_out_of_the_list()
    {
        var workspace = new DemoWorkspace();
        var mini = workspace.Hosts.First(host => host.Id == "mini");

        await workspace.RemoveHostAsync(mini, TestContext.Current.CancellationToken);

        Assert.DoesNotContain(mini, workspace.Hosts);
    }

    [Fact]
    public async Task A_team_is_chosen_and_its_computers_and_sessions_load()
    {
        var workspace = new DemoWorkspace();
        var model = new TeamsViewModel(workspace, new DemoAccount(), new RecordingNavigator());
        Assert.True(Phone.Until(() => model.Machines.Count == 2), "the first team's computers load");
        Assert.Equal("team-eng", workspace.ActiveTeamId);
        Assert.Equal(2, model.Sessions.Count);

        await model.ChooseSpaceCommand.ExecuteAsync(model.Spaces[2]);

        Assert.Equal("team-mobile", workspace.ActiveTeamId);
        Assert.Single(model.Machines);
        Assert.Empty(model.Sessions);
        model.Dispose();
    }

    [Fact]
    public async Task Opening_an_offline_unpaired_team_computer_says_it_is_offline_instead_of_pairing()
    {
        var workspace = new DemoWorkspace();
        var navigator = new RecordingNavigator();
        var model = new TeamsViewModel(workspace, new DemoAccount(), navigator);
        Assert.True(Phone.Until(() => model.Machines.Count == 2));

        await model.OpenMachineCommand.ExecuteAsync(model.Machines[1]);

        Assert.True(model.HasError);
        Assert.Null(navigator.Opened);
        model.Dispose();
    }

    [Fact]
    public void A_provider_link_shows_where_the_key_goes_and_masks_it()
    {
        const string link = "{\"version\":1,\"providers\":[{\"name\":\"Demo\",\"protocol\":\"anthropic\",\"baseUrl\":\"https://api.example.com\",\"apiKey\":\"sk-demo-1234567890abcd\"}]}";
        var model = new ProviderImportViewModel(link, new DemoWorkspace(), new RecordingNavigator());

        Assert.True(model.IsValid);
        Assert.Equal("HTTPS", model.SchemeText);
        Assert.DoesNotContain("1234567890", model.ApiKeyText);
        model.ToggleKeyCommand.Execute(null);
        Assert.Contains("1234567890", model.ApiKeyText);
        Assert.True(model.CanConfirm);
        model.Dispose();
    }

    [Fact]
    public void A_link_that_is_not_a_provider_import_cannot_be_confirmed()
    {
        var model = new ProviderImportViewModel("not a link", new DemoWorkspace(), new RecordingNavigator());

        Assert.True(model.IsInvalid);
        Assert.False(model.CanConfirm);
        model.Dispose();
    }

    [Fact]
    public async Task Clearing_a_bot_chat_keeps_the_chat()
    {
        var workspace = new DemoWorkspace();
        var bot = workspace.Hosts.SelectMany(host => host.Bots).First();
        var chat = bot.Chats.First();
        var count = bot.Chats.Count;

        await workspace.ClearBotChatAsync(chat, TestContext.Current.CancellationToken);

        Assert.Equal(count, bot.Chats.Count);
    }
}

/// <summary>A navigator that only remembers where it was sent.</summary>
internal sealed class RecordingNavigator : INavigator
{
    public RemoteHost? Opened { get; private set; }
    public void ShowHost(RemoteHost host, string? initialProjectGroupKey = null, string? initialExpandedProjectId = null) => Opened = host;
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
