using Avalonia.Headless.XUnit;
using Octopus.Agents;
using Octopus.App.Bots;
using Octopus.App.Bots.Remote;
using Octopus.App.Composition;
using Octopus.Core.Projects;
using Octopus.Remote.Protocol;
using Octopus.Storage;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests;

public sealed partial class RemoteBotCreationTests
{
    [AvaloniaFact]
    public async Task Catalog_notification_updates_open_creation_dialog_and_original_right_panel_without_reloading_workspace()
    {
        var workspace = new Workspace { ModernHost = true };
        workspace.AddBot("remote-a", "host-model-a");
        await using var peer = await Peer.ConnectAsync(workspace);
        await peer.Runtime.RefreshAgentsAsync(peer.Identity.Id, rescan: false, cancellationToken: TestContext.Current.CancellationToken);
        var shared = AppHost.Get<SharedBotsViewModel>();
        await Until(() => shared.Bots.Any(bot => bot.HostId == peer.Identity.Id));
        var panel = AppHost.Get<BotRightPanelViewModel>();
        panel.UseSharedBots(shared, null);
        shared.SelectedBot = shared.Bots.Single(bot => bot.HostId == peer.Identity.Id);
        // Settle SharedBotsViewModel's constructor rescan before measuring dialog-triggered agent calls.
        await peer.Runtime.RefreshAgentsAsync(peer.Identity.Id, rescan: true, cancellationToken: TestContext.Current.CancellationToken);
        var beforeDialog = workspace.AgentCalls;
        using var dialog = CatalogDialog(peer);
        await Until(() => workspace.AgentCalls > beforeDialog);
        await peer.Runtime.RefreshAgentsAsync(peer.Identity.Id, rescan: false, cancellationToken: TestContext.Current.CancellationToken);
        var workspaceChanges = 0;
        peer.Client.WorkspaceChanged += () => Interlocked.Increment(ref workspaceChanges);
        var botReads = workspace.BotListCalls;
        workspace.Agents = Catalog("discovered/model", "host-model-a");
        workspace.NotifyAgentsChanged();
        await Until(() => dialog.ModelOptions.Any(option => Equals(option.Value, "discovered/model"))
            && panel.ModelOptions.Any(option => Equals(option.Value, "discovered/model")));
        Assert.Equal(0, workspaceChanges);
        Assert.Equal(botReads, workspace.BotListCalls);
        Assert.Equal("host-model-a", panel.SelectedModelId);

        // Chat activity has its own event and must not download the catalog again.
        var catalogReads = workspace.AgentCalls;
        workspace.NotifyWorkspaceChanged();
        await Until(() => workspaceChanges == 1 && workspace.BotListCalls > botReads);
        Assert.Equal(catalogReads, workspace.AgentCalls);
    }

    [AvaloniaFact]
    public async Task Model_changes_during_a_catalog_read_are_coalesced_and_never_publish_its_old_empty_snapshot()
    {
        var workspace = new Workspace { ModernHost = true, Agents = Catalog("existing/model") };
        await using var peer = await Peer.ConnectAsync(workspace);
        await peer.Runtime.RefreshAgentsAsync(peer.Identity.Id, rescan: false, cancellationToken: TestContext.Current.CancellationToken);
        var oldRead = new TaskCompletionSource<IReadOnlyList<AgentMessage>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var readsBefore = workspace.AgentCalls;
        workspace.ReadAgents = call => call == readsBefore + 1 ? oldRead.Task : Task.FromResult(workspace.Agents);
        using var dialog = CatalogDialog(peer);
        await Until(() => workspace.AgentCalls == readsBefore + 1);
        dialog.SelectedModelId = "existing/model";
        var published = new List<string[]>();
        peer.Runtime.AgentsChanged += id =>
        {
            if (id == peer.Identity.Id) published.Add(peer.Runtime.AgentsOf(id).SelectMany(a => a.Models).Select(m => m.Id).ToArray());
        };
        var notifications = 0;
        peer.Client.AgentCatalogChanged += () => Interlocked.Increment(ref notifications);
        workspace.Agents = Catalog("existing/model", "new/model");
        for (var i = 0; i < 12; i++) workspace.NotifyAgentsChanged();
        await Until(() => notifications == 12);
        var waiters = Enumerable.Range(0, 12).Select(_ => peer.Runtime.RefreshAgentsAsync(peer.Identity.Id, rescan: false, cancellationToken: TestContext.Current.CancellationToken)).ToArray();
        using var canceled = new CancellationTokenSource();
        var canceledWaiter = peer.Runtime.RefreshAgentsAsync(peer.Identity.Id, rescan: false, cancellationToken: canceled.Token);
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledWaiter);
        Assert.Equal(readsBefore + 1, workspace.AgentCalls);
        oldRead.TrySetResult([]);
        await Task.WhenAll(waiters);
        await Until(() => dialog.ModelOptions.Any(option => Equals(option.Value, "new/model")));
        Assert.Equal(readsBefore + 2, workspace.AgentCalls);
        Assert.Equal(new[] { "existing/model", "new/model" }, Assert.Single(published));
        Assert.Equal("existing/model", dialog.SelectedModelId);
    }

    [AvaloniaFact]
    public async Task Switching_hosts_refreshes_the_selected_catalog_and_late_other_host_results_do_not_change_the_dialog()
    {
        var firstWorkspace = new Workspace { ModernHost = true, Agents = Catalog("first/model") };
        var secondWorkspace = new Workspace { ModernHost = true, Agents = Catalog("second/model") };
        await using var first = await Peer.ConnectAsync(firstWorkspace);
        await using var second = await Peer.ConnectAsync(secondWorkspace);
        await Task.WhenAll(first.Runtime.RefreshAgentsAsync(first.Identity.Id, rescan: false, cancellationToken: TestContext.Current.CancellationToken),
            second.Runtime.RefreshAgentsAsync(second.Identity.Id, rescan: false, cancellationToken: TestContext.Current.CancellationToken));
        var late = new TaskCompletionSource<IReadOnlyList<AgentMessage>>(TaskCreationOptions.RunContinuationsAsynchronously);
        firstWorkspace.ReadAgents = _ => late.Task;
        using var dialog = CatalogDialog(first, second);
        var firstRefresh = first.Runtime.RefreshAgentsAsync(first.Identity.Id, rescan: false, cancellationToken: TestContext.Current.CancellationToken);
        var secondReads = secondWorkspace.AgentCalls;
        secondWorkspace.Agents = Catalog("second/new-model");
        dialog.SelectedHostKey = DeviceKeys.Remote(second.Identity.Id);
        await Until(() => secondWorkspace.AgentCalls > secondReads && dialog.ModelOptions.Any(option => Equals(option.Value, "second/new-model")));
        late.TrySetResult(Catalog("first/late-model"));
        await firstRefresh;
        Frames.Pump();
        Assert.DoesNotContain(dialog.ModelOptions, option => Equals(option.Value, "first/late-model"));
        Assert.Contains(dialog.ModelOptions, option => Equals(option.Value, "second/new-model"));
        Assert.Equal(2, first.Runtime.Hosts.Peers.Count);
    }

    [AvaloniaFact]
    public async Task Replaced_connection_ignores_old_catalog_results_and_notifications()
    {
        var workspace = new Workspace { ModernHost = true, Agents = Catalog("original/model") };
        await using var peer = await Peer.ConnectAsync(workspace);
        await peer.Runtime.RefreshAgentsAsync(peer.Identity.Id, rescan: false, cancellationToken: TestContext.Current.CancellationToken);
        var late = new TaskCompletionSource<IReadOnlyList<AgentMessage>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextCall = workspace.AgentCalls + 1;
        workspace.ReadAgents = call => call == nextCall ? late.Task : Task.FromResult(workspace.Agents);
        var oldClient = peer.Client;
        var oldRefresh = peer.Runtime.RefreshAgentsAsync(peer.Identity.Id, rescan: false, cancellationToken: TestContext.Current.CancellationToken);
        await Until(() => workspace.AgentCalls == nextCall);
        await peer.Runtime.DisconnectAsync(peer.Identity.Id);
        workspace.Agents = Catalog("replacement/model");
        await peer.Runtime.ConnectAsync(peer.Identity.Id);
        await peer.Runtime.RefreshAgentsAsync(peer.Identity.Id, rescan: false, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotSame(oldClient, peer.Client);
        late.TrySetResult(Catalog("stale/model"));
        await oldRefresh;
        Assert.Equal("replacement/model", Assert.Single(Assert.Single(peer.Runtime.AgentsOf(peer.Identity.Id)).Models).Id);
    }

    [AvaloniaFact]
    public async Task Legacy_host_needs_no_new_notification_capability_and_dialog_entry_still_refreshes_its_catalog()
    {
        var workspace = new Workspace { Agents = Catalog("old/model") };
        await using var peer = await Peer.ConnectAsync(workspace);
        await peer.Runtime.RefreshAgentsAsync(peer.Identity.Id, rescan: false, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(peer.Client.SupportsAgentModelDiscovery);
        using var dialog = CatalogDialog(peer);
        await peer.Runtime.RefreshAgentsAsync(peer.Identity.Id, rescan: false, cancellationToken: TestContext.Current.CancellationToken);
        var notifications = 0;
        peer.Client.AgentCatalogChanged += () => Interlocked.Increment(ref notifications);
        workspace.Agents = Catalog("old/new-model");
        workspace.NotifyAgentsChanged();
        dialog.SelectedHostKey = "local";
        dialog.SelectedHostKey = DeviceKeys.Remote(peer.Identity.Id);
        await Until(() => dialog.ModelOptions.Any(option => Equals(option.Value, "old/new-model")));
        Assert.Equal(0, notifications);
    }

    private static NewBotDialogViewModel CatalogDialog(Peer selected, Peer? other = null) => new(
        AppHost.Get<IAgentCatalog>(), new FakeAgentScanner("claude"), AppHost.Get<ISettingsStore>(),
        hostOptions: other is null
            ? [new SelectOption("local", "Local"), new SelectOption(DeviceKeys.Remote(selected.Identity.Id), "Selected")]
            : [new SelectOption(DeviceKeys.Remote(selected.Identity.Id), "Selected"), new SelectOption(DeviceKeys.Remote(other.Identity.Id), "Other")],
        initialHostKey: DeviceKeys.Remote(selected.Identity.Id), remoteHosts: selected.Runtime);

    private static IReadOnlyList<AgentMessage> Catalog(params string[] models) =>
    [
        new AgentMessage
        {
            Id = "remote-a", Name = "Remote A", IsDefault = true, SupportsAcp = true, DefaultSurface = ItemSurfaces.Gui,
            Models = models.Select(id => new AgentChoiceMessage { Id = id, Label = id }).ToList(),
        },
    ];
}
