using System.Collections.ObjectModel;
using Octopus.Mobile.Demo;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Remote;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;
using Octopus.Remote.Tests;
using Xunit;

namespace Octopus.Mobile.Tests;

public sealed class MobileIncrementalSyncTests
{
    [Fact]
    public void WorkspaceCache_persists_loads_scopes_and_clears_on_disk()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-ws-cache-").FullName;
        try
        {
            var cache = new MobileWorkspaceCache(tempDir);
            cache.SaveIndex(new CachedWorkspaceIndex
            {
                ScopeKey = "https://relay.test\0ada",
                CloudEnabled = true,
                Hosts =
                [
                    new CachedHostSummary
                    {
                        Id = "host-1",
                        Name = "Studio",
                        IsPaired = true,
                        Platform = "macOS",
                    },
                ],
                OtherDevices =
                [
                    new CachedAccountDevice { Id = "phone-1", Name = "iPhone", IsCurrent = true, IsOnline = true },
                ],
            });
            cache.SaveHost(new CachedHostWorkspaceSnapshot
            {
                HostId = "host-1",
                AgentsHash = "ah1",
                Agents = [new AgentMessage { Id = "claude", Name = "Claude", SupportsAcp = true }],
                ProjectsHash = "ph1",
                Projects = [new ProjectMessage { Id = "p1", Name = "Octopus", Path = "/code/octopus" }],
                ItemHashes = new Dictionary<string, string>(StringComparer.Ordinal) { ["p1"] = "ih1" },
                ItemsByProject = new Dictionary<string, List<ItemMessage>>(StringComparer.Ordinal)
                {
                    ["p1"] = [new ItemMessage { Id = "i1", ProjectId = "p1", Title = "Refactor sync", Kind = ItemKinds.Agent, Surface = ItemSurfaces.Gui }],
                },
            });

            // Re-open with a brand-new cache instance (simulating cold app restart).
            var cold = new MobileWorkspaceCache(tempDir);
            Assert.Null(cold.TryLoadIndex("https://relay.test\0other-user"));
            var loadedIndex = cold.TryLoadIndex("https://relay.test\0ada");
            Assert.NotNull(loadedIndex);
            Assert.True(loadedIndex.CloudEnabled);
            Assert.Single(loadedIndex.Hosts);
            Assert.Equal("Studio", loadedIndex.Hosts[0].Name);

            var loadedHost = cold.TryLoadHost("host-1");
            Assert.NotNull(loadedHost);
            Assert.Equal("ah1", loadedHost.AgentsHash);
            Assert.Equal("ph1", loadedHost.ProjectsHash);
            Assert.Single(loadedHost.Projects);
            Assert.Single(loadedHost.ItemsByProject["p1"]);

            cold.ClearAll();
            Assert.Null(new MobileWorkspaceCache(tempDir).TryLoadIndex("https://relay.test\0ada"));
            Assert.Null(new MobileWorkspaceCache(tempDir).TryLoadHost("host-1"));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ConversationCache_merges_tier1_resumed_tier2_diff_live_block_deltas_and_evicts_lru()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-conv-cache-").FullName;
        try
        {
            var cache = new MobileConversationCache(tempDir, maxMemory: 4, maxDisk: 2);
            var composer = new AcpComposerMessage
            {
                Models = [new AcpOptionMessage { Id = "sonnet", Label = "Sonnet" }],
                Model = "sonnet",
                Commands = [new AcpSlashCommandMessage { Name = "plan", Description = "Plan" }],
            };
            var initial = new AcpSnapshotMessage
            {
                ItemId = "item-1",
                ProtocolVersion = AcpProtocolVersions.V2,
                Epoch = "ep1",
                Sequence = 1,
                State = AcpStates.Working,
                AgentName = "Claude",
                Composer = composer,
                ComposerHash = SyncDigest.ComputeComposer(composer),
                Entries =
                [
                    new AcpEntryMessage { Id = "e1", Kind = AcpEntryKinds.User, Text = "hello" },
                    new AcpEntryMessage
                    {
                        Id = "e2",
                        Kind = AcpEntryKinds.Assistant,
                        Text = "Hel",
                        IsStreaming = true,
                        Blocks = [new AcpBlockMessage { Id = "b1", Kind = AcpBlockKinds.Markdown, Text = "Hel", IsStreaming = true }],
                    },
                ],
            };

            cache.MergeAndStore("h1", "item-1", initial);

            // Live block delta updates cached text and hash without rewriting full snapshot.
            Assert.True(cache.ApplyLiveUpdate("h1", "item-1", new AcpUpdateMessage
            {
                ItemId = "item-1",
                Sequence = 2,
                BlockDeltas = [new AcpBlockDeltaMessage { EntryId = "e2", BlockId = "b1", Kind = AcpBlockKinds.Markdown, AppendText = "lo!", IsStreaming = false }],
                State = AcpStates.Ready,
            }));
            cache.Flush("h1", "item-1");

            // Tier 1 resume merges missed update and keeps unchanged composer.
            var mergedTier1 = cache.MergeAndStore("h1", "item-1", new AcpSnapshotMessage
            {
                ItemId = "item-1",
                ProtocolVersion = AcpProtocolVersions.V2,
                Epoch = "ep1",
                Sequence = 3,
                Resumed = true,
                ComposerUnchanged = true,
                ComposerHash = initial.ComposerHash,
                State = AcpStates.Ready,
                AgentName = "Claude",
                MissedUpdates =
                [
                    new AcpUpdateMessage
                    {
                        ItemId = "item-1",
                        Sequence = 3,
                        Upserts = [new AcpEntryMessage { Id = "e3", Kind = AcpEntryKinds.User, Text = "next" }],
                    },
                ],
            });
            Assert.Equal(3, mergedTier1.Snapshot.Sequence);
            Assert.Equal(3, mergedTier1.Snapshot.Entries.Count);
            Assert.Equal("Hello!", mergedTier1.Snapshot.Entries[1].Text);
            Assert.Single(mergedTier1.Snapshot.Composer.Commands!);

            // Tier 2 entry-hash diff reconstructs full ordered entries from cached + changed entries.
            var mergedTier2 = cache.MergeAndStore("h1", "item-1", new AcpSnapshotMessage
            {
                ItemId = "item-1",
                ProtocolVersion = AcpProtocolVersions.V2,
                Epoch = "ep2",
                Sequence = 4,
                Resumed = false,
                ComposerUnchanged = true,
                ComposerHash = initial.ComposerHash,
                State = AcpStates.Ready,
                AgentName = "Claude",
                EntryOrder = ["e1", "e2", "e3", "e4"],
                Entries = [new AcpEntryMessage { Id = "e4", Kind = AcpEntryKinds.Assistant, Text = "answer" }],
            });
            Assert.Equal(["e1", "e2", "e3", "e4"], mergedTier2.Snapshot.Entries.Select(static e => e.Id).ToList());
            Assert.Equal("Hello!", mergedTier2.Snapshot.Entries[1].Text);

            // Cold reload from disk verifies persistence and attach request generation.
            var cold = new MobileConversationCache(tempDir, maxMemory: 4, maxDisk: 2);
            var attachReq = cold.BuildAttachRequest("h1", "item-1", reconnect: false, supportsResume: true);
            Assert.Equal("ep2", attachReq.ResumeEpoch);
            Assert.Equal(4, attachReq.ResumeSequence);
            Assert.Equal(initial.ComposerHash, attachReq.KnownComposerHash);
            Assert.NotNull(attachReq.KnownEntryHashes);
            Assert.Equal(4, attachReq.KnownEntryHashes.Count);

            // LRU disk eviction keeps only the 2 newest conversation files.
            cold.MergeAndStore("h1", "item-2", new AcpSnapshotMessage { ItemId = "item-2", Sequence = 1 });
            Thread.Sleep(25);
            cold.MergeAndStore("h1", "item-3", new AcpSnapshotMessage { ItemId = "item-3", Sequence = 1 });
            var files = Directory.GetFiles(Path.Combine(tempDir, "cache", "conversations"), "*.json");
            Assert.Equal(2, files.Length);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ConversationTimeline_applies_tier1_resumed_and_tier2_diff_without_losing_entry_instances()
    {
        var host = new RemoteHost("h1", "Studio", HostLink.Lan, isPaired: true);
        var project = new RemoteProject(host, "p1", "Octopus", "/code/octopus");
        var session = new RemoteSession(project, "s1", SessionKind.Agent, "Chat") { IsGui = true };
        var conversation = new StubConversation(session);
        var timeline = conversation.Timeline;

        var composer = new AcpComposerMessage
        {
            Models = [new AcpOptionMessage { Id = "opus", Label = "Opus" }],
            Model = "opus",
            Commands = [new AcpSlashCommandMessage { Name = "test", Description = "Run tests" }],
        };
        Assert.Equal(ConversationUpdateResult.Applied, timeline.ApplySnapshot(new AcpSnapshotMessage
        {
            ItemId = "s1",
            ProtocolVersion = AcpProtocolVersions.V2,
            Epoch = "ep1",
            Sequence = 1,
            State = AcpStates.Ready,
            AgentName = "Claude",
            Composer = composer,
            ComposerHash = SyncDigest.ComputeComposer(composer),
            Entries =
            [
                new AcpEntryMessage { Id = "e1", Kind = AcpEntryKinds.User, Text = "hello" },
                new AcpEntryMessage { Id = "e2", Kind = AcpEntryKinds.Assistant, Text = "hi" },
            ],
        }));

        var originalUserEntry = conversation.Entries[0];
        var originalAssistantEntry = conversation.Entries[1];

        // Tier 1 resume: keeps existing entry objects and composer, appends missed update.
        Assert.Equal(ConversationUpdateResult.Applied, timeline.ApplySnapshot(new AcpSnapshotMessage
        {
            ItemId = "s1",
            ProtocolVersion = AcpProtocolVersions.V2,
            Epoch = "ep1",
            Sequence = 2,
            Resumed = true,
            ComposerUnchanged = true,
            State = AcpStates.Ready,
            AgentName = "Claude",
            MissedUpdates =
            [
                new AcpUpdateMessage
                {
                    ItemId = "s1",
                    Sequence = 2,
                    Upserts = [new AcpEntryMessage { Id = "e3", Kind = AcpEntryKinds.User, Text = "more" }],
                },
            ],
        }));
        Assert.Equal(3, conversation.Entries.Count);
        Assert.Same(originalUserEntry, conversation.Entries[0]);
        Assert.Same(originalAssistantEntry, conversation.Entries[1]);
        Assert.Single(conversation.Composer.Commands);

        // Tier 2 diff: omits unchanged e1/e2/e3 and adds e4 while preserving object identity.
        Assert.Equal(ConversationUpdateResult.Applied, timeline.ApplySnapshot(new AcpSnapshotMessage
        {
            ItemId = "s1",
            ProtocolVersion = AcpProtocolVersions.V2,
            Epoch = "ep2",
            Sequence = 3,
            ComposerUnchanged = true,
            State = AcpStates.Ready,
            AgentName = "Claude",
            EntryOrder = ["e1", "e2", "e3", "e4"],
            Entries = [new AcpEntryMessage { Id = "e4", Kind = AcpEntryKinds.Assistant, Text = "reply" }],
        }));
        Assert.Equal(4, conversation.Entries.Count);
        Assert.Same(originalUserEntry, conversation.Entries[0]);
        Assert.Same(originalAssistantEntry, conversation.Entries[1]);
        Assert.Equal("reply", Assert.IsType<ConversationAssistantEntry>(conversation.Entries[3]).Text);

        // Missing cached entry referenced by EntryOrder triggers Gap so caller requests full snapshot.
        Assert.Equal(ConversationUpdateResult.Gap, timeline.ApplySnapshot(new AcpSnapshotMessage
        {
            ItemId = "s1",
            ProtocolVersion = AcpProtocolVersions.V2,
            Epoch = "ep3",
            Sequence = 4,
            State = AcpStates.Ready,
            AgentName = "Claude",
            EntryOrder = ["e1", "missing-id"],
            Entries = [],
        }));
    }

    [Fact]
    public async Task HostsViewModel_poll_backs_off_when_presence_stream_is_active_and_skips_idle_approvals()
    {
        var workspace = new PollingSpyWorkspace();
        var host = new RemoteHost("h1", "Studio", HostLink.Relay, isPaired: true);
        var project = new RemoteProject(host, "p1", "App", "/app");
        project.Sessions.Add(new RemoteSession(project, "s1", SessionKind.Agent, "Idle chat") { Activity = SessionActivity.Idle });
        host.Projects.Add(project);
        workspace.Hosts.Add(host);

        using var vm = new HostsViewModel(workspace, new DemoAccount(), new StubNavigator(), _ => { });
        // Initial explicit refresh runs both workspace refresh and approvals poll.
        await vm.RefreshAsync();
        var refreshBaseline = workspace.RefreshCount;
        var approvalBaseline = workspace.ApprovalPollCount;
        Assert.True(refreshBaseline >= 1);
        Assert.True(approvalBaseline >= 1);

        // With live SSE presence active and host idle, timer poll backs off both Relay refresh and approval RPCs.
        workspace.PresenceActive = true;
        await vm.RefreshOnPollAsync();
        Assert.Equal(refreshBaseline, workspace.RefreshCount);
        Assert.Equal(approvalBaseline, workspace.ApprovalPollCount);

        // Once a session enters Waiting, background poll immediately queries approvals without hammering Relay.
        project.Sessions[0].Activity = SessionActivity.Waiting;
        await vm.RefreshOnPollAsync();
        Assert.Equal(refreshBaseline, workspace.RefreshCount);
        Assert.Equal(approvalBaseline + 1, workspace.ApprovalPollCount);
    }

    [Fact]
    public async Task Cold_restart_hydrates_cached_workspace_before_network_and_syncs_incrementally()
    {
        await using var relay = new FakeRelay();
        await using var computer = await Computer.StartAsync(relay, name: "Studio");
        var project = computer.Workspace.AddProject("Octopus", "/code/octopus");
        computer.Workspace.AddItem(project, "Build sync", "claude", surface: ItemSurfaces.Gui);

        var phoneDir = Directory.CreateTempSubdirectory("octopus-cold-sync-").FullName;
        try
        {
            using (var phone1 = new RealPhone(relay, phoneDir))
            {
                phone1.SignIn(relay);
                phone1.Pair(computer);
                Assert.True(Phone.Until(() => phone1.Remote.Workspace.Hosts.Any(h =>
                    h.Name == "Studio" && h.Projects.Any(p => p.Sessions.Any(s => s.Title == "Build sync"))), 15_000));
                // Allow async disk cache flush to settle before simulating app termination.
                Thread.Sleep(250);
            }

            // Cold launch on the same data directory: hosts, projects, and sessions hydrate immediately from disk
            // before any network refresh runs.
            var remote2 = new MobileRemote(new FileMobileStore(phoneDir), "Ada 的 iPhone", relay.Url);
            try
            {
                remote2.Load();
                var cachedHost = Assert.Single(remote2.Workspace.Hosts);
                Assert.Equal("Studio", cachedHost.Name);
                var cachedProject = Assert.Single(cachedHost.Projects);
                Assert.Equal("Octopus", cachedProject.Name);
                var cachedSession = Assert.Single(cachedProject.Sessions);
                Assert.Equal("Build sync", cachedSession.Title);

                // Add a second session on the host and trigger live refresh -> relay device discovery hits 304 Not Modified
                // using the persisted ETag while host-level incremental workspace/sync picks up the new item.
                computer.Workspace.AddItem(project, "After restart", "claude", surface: ItemSurfaces.Gui);
                await remote2.Workspace.RefreshAsync();
                Assert.True(relay.DevicesNotModifiedCount >= 1, "expected persisted ETag to yield 304 Not Modified on cold-start refresh");
                Assert.True(Phone.Until(() => cachedProject.Sessions.Any(s => s.Title == "After restart"), 15_000));
            }
            finally
            {
                remote2.Dispose();
            }
        }
        finally
        {
            Directory.Delete(phoneDir, recursive: true);
        }
    }

    private sealed class StubConversation(RemoteSession session) : RemoteConversation(session)
    {
        public override Task SendAsync(string text, IReadOnlyList<string>? attachments = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public override Task CancelAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public override Task RespondAsync(ConversationPermissionEntry card, string optionId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public override Task AnswerAsync(ConversationQuestionEntry card, IReadOnlyDictionary<string, IReadOnlyList<string>> answers, IReadOnlyDictionary<string, string> freeText, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public override Task SetOptionAsync(ConversationOptionKind kind, string value, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class PollingSpyWorkspace : IRemoteWorkspace
    {
        public ObservableCollection<RemoteHost> Hosts { get; } = [];
        public ObservableCollection<AccountDevice> OtherDevices { get; } = [];
        public bool MirrorsTerminals => true;
        public bool PresenceActive { get; set; }
        public bool IsPresenceStreamActive => PresenceActive;
        public int RefreshCount { get; private set; }
        public int ApprovalPollCount { get; private set; }

        public bool SupportsAcpInbox(RemoteHost host) => true;

        public Task RefreshAsync()
        {
            RefreshCount++;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<RemotePendingApproval>> ListPendingApprovalsAsync(RemoteHost host, CancellationToken cancellationToken = default)
        {
            ApprovalPollCount++;
            return Task.FromResult<IReadOnlyList<RemotePendingApproval>>([]);
        }

        public Task<RemoteSession> CreateSessionAsync(RemoteProject project, NewSessionRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RenameSessionAsync(RemoteSession session, string? title, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CloseSessionAsync(RemoteSession session, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RestartSessionAsync(RemoteSession session, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<RemoteFolderListing> BrowseFolderAsync(RemoteHost host, string? path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> CreateFolderAsync(RemoteHost host, string parentPath, string name, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<RemoteProject> CreateProjectAsync(RemoteHost host, string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Octopus.Terminal.ITerminalConnectionFactory OpenTerminal(RemoteSession session) => throw new NotSupportedException();
        public void CloseTerminal(RemoteSession session) { }
        public Task ClaimSizeAsync(RemoteSession session, int columns, int rows) => Task.CompletedTask;
        public Task ReleaseSizeAsync(RemoteSession session) => Task.CompletedTask;
        public PairingAttempt BeginPairing(RemoteHost host) => throw new NotSupportedException();
        public PairingAttempt AddHost(string target) => throw new NotSupportedException();
        public Task<AccessOutcome> AccessWithPasswordAsync(RemoteHost host, string password, CancellationToken cancellationToken = default) =>
            Task.FromResult(AccessOutcome.Granted);
        public Task RemoveHostAsync(RemoteHost host, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubNavigator : INavigator
    {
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
