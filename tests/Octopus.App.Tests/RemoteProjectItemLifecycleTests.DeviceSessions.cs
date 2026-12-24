using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Services;
using Octopus.App.Services.Workspaces;
using Octopus.Core.Projects;
using Octopus.Remote.Protocol;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>New sessions of a local project that the user runs on another computer.</summary>
public sealed partial class RemoteProjectItemLifecycleTests
{
    private static readonly TimeSpan DeviceTimeout = TimeSpan.FromSeconds(15);

    [Fact]
    public void Choosing_another_device_offers_its_agents_and_models_and_makes_nothing_there()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = new DeviceSessionHarness(ct);
        session.LocalState.Composer.InputText = "fix the build";

        var draft = session.ChooseDevice(ct);

        Assert.Equal("fix the build", draft.Composer.InputText);
        Assert.Equal(session.Harness.HostId, draft.Composer.DevicePicker.SelectedHostId);
        Assert.Equal(["claude", "codex"], draft.Composer.EnginePicker.Engines.Select(static e => e.Id));
        Assert.Equal("claude", draft.AgentId);
        Assert.Equal("device-opus", draft.Composer.SelectedModelId);
        Assert.Equal(string.Empty, draft.Composer.EffectiveCapsuleBadgeLabel);

        session.DraftView.OnSwitchAgent!("codex", "device-gpt");
        Assert.Equal("codex", draft.Composer.AgentId);
        Assert.Equal("device-gpt", draft.Composer.SelectedModelId);
        Assert.Equal(0, session.Devices.Created);
        Assert.Empty(session.Harness.HostWorkspace.CreatedRequests);
    }

    [Fact]
    public void Going_back_to_this_computer_keeps_the_text_and_restores_the_local_agent()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = new DeviceSessionHarness(ct);
        var draft = session.ChooseDevice(ct);
        draft.Composer.InputText = "typed on the device draft";

        WaitFor(session.Harness.Runtime.ChooseSessionDeviceAsync(session.ItemId, string.Empty), DeviceTimeout, ct);

        var local = session.View.State;
        Assert.NotSame(draft, local);
        Assert.Equal(string.Empty, local.Composer.DevicePicker.SelectedHostId);
        Assert.True(local.Composer.DevicePicker.CanChoose);
        Assert.Equal("typed on the device draft", local.Composer.InputText);
    }

    [Fact]
    public void Sending_starts_the_session_on_the_device_and_puts_it_in_the_place_of_the_draft()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = new DeviceSessionHarness(ct);
        var draft = session.ChooseDevice(ct);
        var picture = Path.Combine(session.Folder, "shot.png");
        File.WriteAllBytes(picture, [1, 2, 3]);
        draft.Composer.InputText = "look at this";
        draft.Composer.AddAttachment(new AwAttachmentChip("a1", "shot.png", picture, IsImage: true));
        draft.Composer.SelectPermission("plan");
        draft.Composer.DevicePicker.UncommittedCount = 2;
        draft.Composer.DevicePicker.IncludeUncommitted = true;

        session.Send();

        var host = session.Harness.HostWorkspace;
        WaitUntil(() => session.Project.Items.Count == 1 && session.Project.Items[0].Id == host.LastCreatedId, DeviceTimeout, ct);
        var request = Assert.Single(host.CreatedRequests);
        Assert.Equal("claude", request.AgentId);
        Assert.Equal("device-opus", request.Model);
        Assert.Equal("plan", request.Permission);
        Assert.Equal(FakeSessionWorkspaces.RemoteWorkspaceId, request.WorkspaceId);
        Assert.Null(request.Prompt);
        Assert.True(session.Devices.IncludedUncommitted);

        var prompt = Assert.Single(host.Prompts);
        Assert.Equal("look at this", prompt.Text);
        Assert.Equal([$"/srv/uploads/{host.LastCreatedId}/shot.png"], prompt.Attachments);

        var dock = session.Harness.Runtime.ActiveProjectDock!;
        Assert.False(dock.Panes.ContainsKey(session.ItemId));
        var view = Assert.IsType<AwRemoteAgentGuiTabView>(dock.Panes[host.LastCreatedId!].Content);
        Assert.True(view.State.HasDeviceWorkspace);
        Assert.NotNull(view.OnFetchBackWorkspace);
        Assert.False(view.State.Session.Composer.DevicePicker.CanChoose);
        Assert.Equal(session.Harness.HostId, view.State.Session.Composer.DevicePicker.SelectedHostId);
        Assert.False(Assert.Single(session.Project.Workspaces).IsDelegated);
        Assert.Equal(0, session.Devices.Removed);
    }

    [Fact]
    public void A_refused_message_removes_what_was_made_and_gives_the_draft_back()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = new DeviceSessionHarness(ct);
        var draft = session.ChooseDevice(ct);
        draft.Composer.InputText = "do not lose me";
        session.Harness.HostWorkspace.PromptFailure = new RemoteException(RemoteMethods.NotAllowed, "no agent today");

        session.Send();

        WaitUntil(() => session.Devices.Removed == 1, DeviceTimeout, ct);
        WaitUntil(() => draft.Composer.InputText.Length > 0, DeviceTimeout, ct);
        Assert.Equal("do not lose me", draft.Composer.InputText);
        Assert.True(draft.Composer.CanSend);
        Assert.True(draft.Composer.DevicePicker.CanChoose);
        Assert.True(draft.Composer.DevicePicker.IsError);
        Assert.Contains("no agent today", draft.Composer.DevicePicker.StatusText, StringComparison.Ordinal);
        Assert.Equal([session.Harness.HostWorkspace.LastCreatedId!], session.Harness.HostWorkspace.RemovedItemIds);
        Assert.Empty(session.Project.Workspaces);
        Assert.Equal(session.ItemId, Assert.Single(session.Project.Items).Id);
    }

    /// <summary>A local project with one unsent session, next to a paired computer that can take it.</summary>
    private sealed class DeviceSessionHarness : IDisposable
    {
        public DeviceSessionHarness(CancellationToken ct)
        {
            Harness = RemoteHarness.Create(
                ct,
                services =>
                {
                    // Never start an agent that happens to be installed on the machine running the tests.
                    services.RemoveAll<IAwAgentTransportFactory>();
                    services.Replace(ServiceDescriptor.Singleton<IDeviceWorkspaces>(sp => new FakeSessionWorkspaces(sp.GetRequiredService<IProjectService>())));
                },
                RemoteMethods.CapabilityWorkspacesV2,
                RemoteMethods.CapabilityUpload);
            Harness.HostWorkspace.Agents =
            [
                new AgentMessage
                {
                    Id = "claude",
                    Name = "Claude Code",
                    SupportsAcp = true,
                    IsDefault = true,
                    DefaultModel = "device-opus",
                    Models = [new AgentChoiceMessage { Id = "device-haiku", Label = "Haiku" }, new AgentChoiceMessage { Id = "device-opus", Label = "Opus" }],
                },
                new AgentMessage { Id = "codex", Name = "Codex", SupportsAcp = true, Models = [new AgentChoiceMessage { Id = "device-gpt", Label = "GPT" }] },
                new AgentMessage { Id = "terminal-only", Name = "Terminal only" },
            ];
            _ = Harness.ConnectAndSyncProject(ct);
            // Pairing already read the host's list, before it had these agents.
            _ = WaitFor(Harness.ClientRuntime.RefreshAgentsAsync(Harness.HostId, rescan: true, cancellationToken: ct), DeviceTimeout, ct);
            Devices = (FakeSessionWorkspaces)Composition.AwAppHost.Get<IDeviceWorkspaces>();
            Folder = Directory.CreateTempSubdirectory("octopus-device-session-").FullName;
            Project = Harness.Projects.AddProject(Folder, "local");
            Harness.Projects.SetCurrent(Project.Id);
            WaitUntil(() => Harness.Runtime.SidebarState.Devices.Any(d => d.Id == Harness.HostId), DeviceTimeout, ct);
            ItemId = Harness.Runtime.OpenAgentTab("claude")!.Id;
            WaitUntil(() => LocalState.Composer.DevicePicker.CanChoose && !LocalState.IsConnecting, DeviceTimeout, ct);
        }

        public RemoteHarness Harness { get; }

        public FakeSessionWorkspaces Devices { get; }

        public string Folder { get; }

        public Project Project { get; }

        public string ItemId { get; }

        public AwAgentGuiTabView View => Assert.IsType<AwAgentGuiTabView>(Harness.Runtime.ActiveProjectDock!.Panes[ItemId].Content);

        public AwAgentGuiTabState LocalState => View.State;

        public AwAgentGuiTabView DraftView => View;

        public AwAgentGuiTabState ChooseDevice(CancellationToken ct)
        {
            WaitFor(Harness.Runtime.ChooseSessionDeviceAsync(ItemId, Harness.HostId), DeviceTimeout, ct);
            WaitUntil(() => View.State.Composer is { IsInputEnabled: true, EnginePicker.Engines.Count: > 0, DevicePicker.IsBusy: false }, DeviceTimeout, ct);
            return View.State;
        }

        /// <summary>What the composer does on send: take the draft out of the box and hand it over.</summary>
        public void Send()
        {
            var composer = View.State.Composer;
            var payload = new AwComposerSendPayload(
                composer.InputText, [.. composer.Attachments], composer.SelectedModeId, null, composer.SelectedModelId,
                composer.SelectedPermissionId, composer.SelectedEffortIndex, false, false, RawText: composer.InputText);
            composer.InputText = string.Empty;
            composer.ClearAttachments();
            View.OnSend!(payload);
        }

        public void Dispose()
        {
            Harness.Dispose();
            Directory.Delete(Folder, recursive: true);
        }
    }

    private sealed class FakeSessionWorkspaces(IProjectService projects) : IDeviceWorkspaces
    {
        public const string RemoteWorkspaceId = "remote-ws";

        public int Created { get; private set; }

        public int Removed { get; private set; }

        public bool IncludedUncommitted { get; private set; }

        public Task<string?> SendRepositoryAsync(Project project, string hostId, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<DeviceWorkspaceCreation> CreateForSessionAsync(
            Project project,
            string hostId,
            string branch,
            string baseDirectory,
            bool includeUncommitted,
            IProgress<DeviceSessionStage>? progress,
            CancellationToken cancellationToken)
        {
            Created++;
            IncludedUncommitted = includeUncommitted;
            progress?.Report(DeviceSessionStage.Worktree);
            return Task.FromResult(new DeviceWorkspaceCreation(projects.AddWorkspace(project, new ProjectWorkspace
            {
                Name = branch,
                Branch = branch,
                Path = "/srv/worktrees/session",
                InitialHead = "0123456789abcdef",
                Device = new WorkspaceDeviceBinding
                {
                    HostId = hostId,
                    HostName = "Cloud-Host",
                    RemoteProjectId = "cloud-proj-1",
                    RemoteWorkspaceId = RemoteWorkspaceId,
                },
            })));
        }

        public Task<DeviceWorkspaceRemoval> RemoveAsync(
            Project project, ProjectWorkspace workspace, bool force, bool deleteBranch, bool forceDeleteBranch, CancellationToken cancellationToken)
        {
            projects.RemoveWorkspace(project, workspace.Id);
            Removed++;
            return Task.FromResult(new DeviceWorkspaceRemoval(true));
        }

        public Task<DeviceWorkspaceCreation> CreateDelegatedAsync(
            Project project,
            string hostId,
            string branch,
            string baseDirectory,
            string? originSession,
            string? originSessionId,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<DeviceWorkspaceStatus> GetStatusAsync(ProjectWorkspace workspace, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<DeviceFetchResult> FetchBackAsync(
            Project project, ProjectWorkspace workspace, bool commitDirty, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task ForgetAsync(Project project, ProjectWorkspace workspace) => throw new NotSupportedException();
    }
}
