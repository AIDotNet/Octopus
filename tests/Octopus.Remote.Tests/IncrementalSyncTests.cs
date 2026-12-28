using Octopus.Remote.Client;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Relay;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Xunit;

namespace Octopus.Remote.Tests;

public sealed class IncrementalSyncTests
{
    private static async Task<(RemoteHostService Service, RemoteHostClient Client, FakeSyncWorkspace Workspace)> ConnectAsync(
        CancellationToken cancellationToken)
    {
        var hostIdentity = DeviceIdentity.Create();
        var clientIdentity = DeviceIdentity.Create();
        var peerStore = new PairedPeerStore(null);
        peerStore.Add(clientIdentity.PublicKey, new DeviceDescription("Phone", DeviceKind.Phone));

        var hello = new HelloMessage
        {
            Protocol = RemoteProtocol.Version,
            MinProtocol = RemoteProtocol.Version,
            MaxProtocol = RemoteProtocol.LatestVersion,
            AppVersion = "1.0.0-test",
            Capabilities =
            [
                RemoteMethods.CapabilityWorkspace,
                RemoteMethods.CapabilityProjectGroups,
                RemoteMethods.CapabilityBots,
                RemoteMethods.CapabilityBotGroups,
                RemoteMethods.CapabilityAcpGui,
                RemoteMethods.CapabilityAcpV2,
                RemoteMethods.CapabilityWorkspaceSyncV2,
                RemoteMethods.CapabilityAcpResume,
                RemoteMethods.CapabilityBotGroupDelta,
            ],
        };

        var workspace = new FakeSyncWorkspace();
        var service = new RemoteHostService(
            hostIdentity,
            () => new DeviceDescription("Studio", DeviceKind.Desktop),
            peerStore,
            workspace,
            hello);

        var (clientEnd, hostEnd) = InMemoryTransport.CreatePair();
        _ = service.ServeAsync(hostEnd);

        var client = await RemoteHostClient.ConnectAsync(
            clientEnd,
            clientIdentity,
            new DeviceDescription("Phone", DeviceKind.Phone),
            PeerExpectation.Paired(hostIdentity.PublicKey),
            hello,
            cancellationToken: cancellationToken);
        return (service, client, workspace);
    }

    [Fact]
    public async Task WorkspaceSync_returns_unchanged_when_digests_match_and_only_changed_domains_on_mutation()
    {
        var ct = TestContext.Current.CancellationToken;
        var (service, client, workspace) = await ConnectAsync(ct);
        await using (service)
        await using (client)
        {
            Assert.True(client.SupportsWorkspaceSyncV2);

            // Initial sync with no hashes returns all domains.
            var initial = await client.SyncWorkspaceAsync(new WorkspaceSyncRequestMessage(), ct);
            Assert.False(initial.Unchanged);
            Assert.NotNull(initial.Agents);
            Assert.NotNull(initial.Projects);
            Assert.Equal(2, initial.Projects.Count);
            Assert.NotNull(initial.ProjectGroups);
            Assert.NotNull(initial.Items);
            Assert.Equal(2, initial.Items.Count);
            Assert.NotNull(initial.Bots);
            Assert.NotNull(initial.BotGroups);

            // Second sync with matching hashes returns Unchanged with zero payloads.
            var unchanged = await client.SyncWorkspaceAsync(new WorkspaceSyncRequestMessage
            {
                AgentsHash = initial.AgentsHash,
                ProjectsHash = initial.ProjectsHash,
                ItemHashes = initial.ItemHashes,
                BotsHash = initial.BotsHash,
                BotGroupsHash = initial.BotGroupsHash,
            }, ct);
            Assert.True(unchanged.Unchanged);
            Assert.Null(unchanged.Agents);
            Assert.Null(unchanged.Projects);
            Assert.Null(unchanged.Items);
            Assert.Null(unchanged.Bots);
            Assert.Null(unchanged.BotGroups);

            // Mutate only project p2's items -> only Items["p2"] is transmitted.
            workspace.ItemsByProject["p2"].Add(new ItemMessage
            {
                Id = "i3",
                ProjectId = "p2",
                Title = "New chat",
                Kind = ItemKinds.Agent,
                Activity = ItemActivities.Working,
            });
            var itemDelta = await client.SyncWorkspaceAsync(new WorkspaceSyncRequestMessage
            {
                IncludeAgents = false,
                ProjectsHash = initial.ProjectsHash,
                ItemHashes = initial.ItemHashes,
                BotsHash = initial.BotsHash,
                BotGroupsHash = initial.BotGroupsHash,
            }, ct);
            Assert.False(itemDelta.Unchanged);
            Assert.Null(itemDelta.Agents);
            Assert.Null(itemDelta.Projects);
            Assert.Null(itemDelta.Bots);
            Assert.Null(itemDelta.BotGroups);
            Assert.NotNull(itemDelta.Items);
            Assert.Single(itemDelta.Items);
            Assert.True(itemDelta.Items.ContainsKey("p2"));
            Assert.Equal(2, itemDelta.Items["p2"].Count);

            // Remove project p2 -> RemovedProjectIds names p2 and Projects updates.
            workspace.Projects.RemoveAll(static p => p.Id == "p2");
            workspace.ItemsByProject.Remove("p2");
            var removedDelta = await client.SyncWorkspaceAsync(new WorkspaceSyncRequestMessage
            {
                AgentsHash = initial.AgentsHash,
                ProjectsHash = initial.ProjectsHash,
                ItemHashes = itemDelta.ItemHashes,
                BotsHash = initial.BotsHash,
                BotGroupsHash = initial.BotGroupsHash,
            }, ct);
            Assert.False(removedDelta.Unchanged);
            Assert.NotNull(removedDelta.Projects);
            Assert.Single(removedDelta.Projects);
            Assert.Equal(["p2"], removedDelta.RemovedProjectIds);
            Assert.Null(removedDelta.Items);
        }
    }

    [Fact]
    public async Task AcpAttach_tier1_resumes_from_ring_buffer_and_omits_unchanged_composer()
    {
        var ct = TestContext.Current.CancellationToken;
        var (service, client, workspace) = await ConnectAsync(ct);
        await using (service)
        await using (client)
        {
            Assert.True(client.SupportsAcpResume);

            // Initial full attach.
            var first = await client.AttachConversationAsync(new AcpAttachMessage { ItemId = "conv-1" }, ct);
            Assert.False(first.Resumed);
            Assert.Equal("epoch-a", first.Epoch);
            Assert.Equal(5, first.Sequence);
            Assert.Equal(2, first.Entries.Count);
            Assert.NotNull(first.ComposerHash);
            Assert.NotNull(first.SwitchableAgentsHash);

            // Record 2 new updates in the conversation's ring buffer.
            workspace.PushConversationUpdate(new AcpUpdateMessage
            {
                ItemId = "conv-1",
                Sequence = 6,
                Upserts = [new AcpEntryMessage { Id = "e3", Kind = AcpEntryKinds.User, Text = "follow up" }],
            });
            workspace.PushConversationUpdate(new AcpUpdateMessage
            {
                ItemId = "conv-1",
                Sequence = 7,
                Upserts = [new AcpEntryMessage { Id = "e4", Kind = AcpEntryKinds.Assistant, Text = "done" }],
                State = AcpStates.Ready,
            });

            // Reattach with Tier 1 resume parameters -> receives only the 2 missed updates and omits composer/switchableAgents.
            var resumed = await client.AttachConversationAsync(new AcpAttachMessage
            {
                ItemId = "conv-1",
                ResumeEpoch = first.Epoch,
                ResumeSequence = first.Sequence,
                KnownComposerHash = first.ComposerHash,
                KnownSwitchableAgentsHash = first.SwitchableAgentsHash,
            }, ct);
            Assert.True(resumed.Resumed);
            Assert.Equal(7, resumed.Sequence);
            Assert.Empty(resumed.Entries);
            Assert.NotNull(resumed.MissedUpdates);
            Assert.Equal(2, resumed.MissedUpdates.Count);
            Assert.Equal(6, resumed.MissedUpdates[0].Sequence);
            Assert.Equal(7, resumed.MissedUpdates[1].Sequence);
            Assert.True(resumed.ComposerUnchanged);
            Assert.Empty(resumed.Composer.Models);
            Assert.True(resumed.SwitchableAgentsUnchanged);
            Assert.Null(resumed.SwitchableAgents);

            // Reattach when already at latest sequence -> zero missed updates.
            var caughtUp = await client.AttachConversationAsync(new AcpAttachMessage
            {
                ItemId = "conv-1",
                ResumeEpoch = resumed.Epoch,
                ResumeSequence = 7,
                KnownComposerHash = first.ComposerHash,
                KnownSwitchableAgentsHash = first.SwitchableAgentsHash,
            }, ct);
            Assert.True(caughtUp.Resumed);
            Assert.Empty(caughtUp.Entries);
            Assert.NotNull(caughtUp.MissedUpdates);
            Assert.Empty(caughtUp.MissedUpdates);
        }
    }

    [Fact]
    public async Task AcpAttach_tier2_omits_unchanged_entries_on_epoch_mismatch()
    {
        var ct = TestContext.Current.CancellationToken;
        var (service, client, workspace) = await ConnectAsync(ct);
        await using (service)
        await using (client)
        {
            var first = await client.AttachConversationAsync(new AcpAttachMessage { ItemId = "conv-1" }, ct);
            var knownHashes = first.Entries.ToDictionary(static e => e.Id, SyncDigest.ComputeEntry, StringComparer.Ordinal);

            // Simulate host restart (epoch changed) + 1 new entry added while e1 & e2 stay identical.
            workspace.RotateConversationEpoch("epoch-b");
            workspace.ConversationEntries.Add(new AcpEntryMessage { Id = "e3", Kind = AcpEntryKinds.User, Text = "after restart" });

            var diff = await client.AttachConversationAsync(new AcpAttachMessage
            {
                ItemId = "conv-1",
                ResumeEpoch = first.Epoch,
                ResumeSequence = first.Sequence,
                KnownComposerHash = first.ComposerHash,
                KnownSwitchableAgentsHash = first.SwitchableAgentsHash,
                KnownEntryHashes = knownHashes,
            }, ct);
            Assert.False(diff.Resumed);
            Assert.Equal("epoch-b", diff.Epoch);
            Assert.Equal(["e1", "e2", "e3"], diff.EntryOrder);
            var onlyNew = Assert.Single(diff.Entries);
            Assert.Equal("e3", onlyNew.Id);
            Assert.True(diff.ComposerUnchanged);
            Assert.True(diff.SwitchableAgentsUnchanged);
        }
    }

    [Fact]
    public async Task BotGroupRead_delta_returns_only_new_and_changed_entries_and_omits_unchanged_approvals()
    {
        var ct = TestContext.Current.CancellationToken;
        var (service, client, workspace) = await ConnectAsync(ct);
        await using (service)
        await using (client)
        {
            Assert.True(client.SupportsBotGroupDelta);

            var full = await client.ReadBotGroupRoomAsync(new BotGroupRoomReadRequestMessage { GroupId = "g1" }, ct);
            Assert.False(full.IsDelta);
            Assert.Equal(2, full.Messages.Count);
            Assert.Single(full.Approvals);
            Assert.NotNull(full.ApprovalsHash);

            var digests = full.Messages.ToDictionary(static m => m.Id, SyncDigest.ComputeBotGroupEntry, StringComparer.Ordinal);

            // Unchanged poll -> zero messages, approvals omitted.
            var idleDelta = await client.ReadBotGroupRoomAsync(new BotGroupRoomReadRequestMessage
            {
                GroupId = "g1",
                AfterSequence = 2,
                KnownGroupRevision = full.Group.Revision,
                KnownEntryDigests = digests,
                KnownApprovalsHash = full.ApprovalsHash,
            }, ct);
            Assert.True(idleDelta.IsDelta);
            Assert.Empty(idleDelta.Messages);
            Assert.True(idleDelta.ApprovalsUnchanged);
            Assert.Empty(idleDelta.Approvals);

            // Streaming update on entry m2 + new entry m3 -> only m2 and m3 are sent (m1 skipped).
            workspace.GroupMessages[1].Turns[0].StreamingPreview = "partial reply...";
            workspace.GroupMessages.Add(new BotGroupEntryDto
            {
                Id = "m3",
                GroupId = "g1",
                Sequence = 3,
                Text = "next message",
            });
            var changedDelta = await client.ReadBotGroupRoomAsync(new BotGroupRoomReadRequestMessage
            {
                GroupId = "g1",
                AfterSequence = 2,
                KnownGroupRevision = full.Group.Revision,
                KnownEntryDigests = digests,
                KnownApprovalsHash = full.ApprovalsHash,
            }, ct);
            Assert.True(changedDelta.IsDelta);
            Assert.Equal(["m2", "m3"], changedDelta.Messages.Select(static m => m.Id).ToList());
            Assert.True(changedDelta.ApprovalsUnchanged);
        }
    }

    [Fact]
    public async Task RelayAccountClient_ListDevicesConditionalAsync_honors_etag_304_and_updates_on_change()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var relay = new FakeRelay();
        using var phoneIdentity = DeviceIdentity.Create();
        var baseUrl = new Uri(relay.Url);

        var phoneLogin = await RelayAccountClient.StartLoginAsync(baseUrl, phoneIdentity, "Ada iPhone", kind: "phone", cancellationToken: ct);
        Assert.True(relay.Approve(phoneLogin.UserCode, "ada"));
        var (_, phoneTokens) = await RelayAccountClient.PollLoginAsync(baseUrl, phoneLogin, phoneIdentity, ct);
        var endpoint = new RelayEndpoint(baseUrl, phoneTokens!.AccessToken);

        // First call returns 200 OK with an ETag.
        var first = await RelayAccountClient.ListDevicesConditionalAsync(endpoint, ifNoneMatch: null, ct);
        Assert.False(first.NotModified);
        Assert.NotNull(first.Devices);
        Assert.Single(first.Devices);
        Assert.False(string.IsNullOrWhiteSpace(first.ETag));

        // Second call with the same ETag returns 304 Not Modified without a body.
        var second = await RelayAccountClient.ListDevicesConditionalAsync(endpoint, first.ETag, ct);
        Assert.True(second.NotModified);
        Assert.Null(second.Devices);
        Assert.Equal(1, relay.DevicesNotModifiedCount);

        // Adding a desktop device invalidates the ETag -> third call returns 200 OK with both devices.
        using var hostIdentity = DeviceIdentity.Create();
        var hostLogin = await RelayAccountClient.StartLoginAsync(baseUrl, hostIdentity, "Studio", kind: "desktop", cancellationToken: ct);
        Assert.True(relay.Approve(hostLogin.UserCode, "ada"));
        await RelayAccountClient.PollLoginAsync(baseUrl, hostLogin, hostIdentity, ct);

        var third = await RelayAccountClient.ListDevicesConditionalAsync(endpoint, first.ETag, ct);
        Assert.False(third.NotModified);
        Assert.NotNull(third.Devices);
        Assert.Equal(2, third.Devices.Count);
        Assert.NotEqual(first.ETag, third.ETag);
    }

    private sealed class FakeSyncWorkspace : IHostWorkspace
    {
        private string _epoch = "epoch-a";
        private long _convSeq = 5;
        private readonly List<AcpUpdateMessage> _journal = [];

        public HostInfoMessage Info { get; } = new() { Name = "Studio", Os = "macos", AppVersion = "1.0", Home = "/tmp" };
        public bool SupportsBotGroups => true;

        public List<AgentMessage> Agents { get; } =
        [
            new() { Id = "claude", Name = "Claude", SupportsAcp = true, Models = [new() { Id = "sonnet", Label = "Sonnet" }] },
        ];

        public List<ProjectMessage> Projects { get; } =
        [
            new() { Id = "p1", Name = "Alpha", Path = "/repo/alpha" },
            new() { Id = "p2", Name = "Beta", Path = "/repo/beta" },
        ];

        public List<ProjectGroupMessage> ProjectGroups { get; } =
        [
            new() { Id = "pg1", Name = "Core", Color = "#5b5bd6" },
        ];

        public Dictionary<string, List<ItemMessage>> ItemsByProject { get; } = new(StringComparer.Ordinal)
        {
            ["p1"] = [new() { Id = "i1", ProjectId = "p1", Title = "Chat 1", Kind = ItemKinds.Agent, Activity = ItemActivities.Idle }],
            ["p2"] = [new() { Id = "i2", ProjectId = "p2", Title = "Chat 2", Kind = ItemKinds.Agent, Activity = ItemActivities.Idle }],
        };

        public List<BotMessage> Bots { get; } =
        [
            new() { Id = "b1", Name = "Helper", HomePath = "/bots/helper" },
        ];

        public List<BotGroupMessageDto> BotGroups { get; } =
        [
            new() { Id = "g1", Name = "Squad", Revision = 2 },
        ];

        public List<BotGroupEntryDto> GroupMessages { get; } =
        [
            new() { Id = "m1", GroupId = "g1", Sequence = 1, Text = "hello" },
            new()
            {
                Id = "m2",
                GroupId = "g1",
                Sequence = 2,
                Text = "status?",
                Turns = [new() { OperationId = "op1", BotId = "b1", BotName = "Helper", Status = "running" }],
            },
        ];

        public List<BotGroupApprovalDto> GroupApprovals { get; } =
        [
            new() { ApprovalId = "ap1", GroupId = "g1", BotId = "b1", BotName = "Helper", ChatId = "c1", Title = "Run tests" },
        ];

        public List<AcpEntryMessage> ConversationEntries { get; } =
        [
            new() { Id = "e1", Kind = AcpEntryKinds.User, Text = "hi" },
            new() { Id = "e2", Kind = AcpEntryKinds.Assistant, Text = "hello there" },
        ];

        public AcpComposerMessage Composer { get; } = new()
        {
            Models = [new() { Id = "sonnet", Label = "Sonnet" }],
            Model = "sonnet",
            Commands = [new() { Name = "review", Description = "Review diff" }],
        };

        public List<AcpSwitchableAgentMessage> SwitchableAgents { get; } =
        [
            new() { Id = "claude", Name = "Claude", IsCurrent = true },
            new() { Id = "codex", Name = "Codex", IsCurrent = false },
        ];

        public void PushConversationUpdate(AcpUpdateMessage update)
        {
            _convSeq = update.Sequence;
            _journal.Add(update);
            foreach (var upsert in update.Upserts)
            {
                var idx = ConversationEntries.FindIndex(e => e.Id == upsert.Id);
                if (idx >= 0) ConversationEntries[idx] = upsert;
                else ConversationEntries.Add(upsert);
            }
        }

        public void RotateConversationEpoch(string nextEpoch)
        {
            _epoch = nextEpoch;
            _journal.Clear();
            _convSeq++;
        }

#pragma warning disable CS0067
        public event Action? Changed;
        public event Action<ItemMessage>? ItemChanged;
#pragma warning restore CS0067

        public Task<IReadOnlyList<ProjectMessage>> ListProjectsAsync() => Task.FromResult<IReadOnlyList<ProjectMessage>>([.. Projects]);
        public Task<IReadOnlyList<ProjectGroupMessage>> ListProjectGroupsAsync() => Task.FromResult<IReadOnlyList<ProjectGroupMessage>>([.. ProjectGroups]);
        public Task<IReadOnlyList<ItemMessage>> ListItemsAsync(string projectId) =>
            Task.FromResult<IReadOnlyList<ItemMessage>>(ItemsByProject.TryGetValue(projectId, out var list) ? [.. list] : []);
        public Task<IReadOnlyList<AgentMessage>> ListAgentsAsync() => Task.FromResult<IReadOnlyList<AgentMessage>>([.. Agents]);
        public Task<IReadOnlyList<BotMessage>> ListBotsAsync() => Task.FromResult<IReadOnlyList<BotMessage>>([.. Bots]);
        public Task<IReadOnlyList<BotGroupMessageDto>> ListBotGroupsAsync() => Task.FromResult<IReadOnlyList<BotGroupMessageDto>>([.. BotGroups]);

        public Task<BotGroupRoomSnapshotMessage> ReadBotGroupRoomAsync(BotGroupRoomReadRequestMessage request) =>
            Task.FromResult(new BotGroupRoomSnapshotMessage
            {
                Group = BotGroups[0],
                ThreadId = request.ThreadId,
                Messages = [.. GroupMessages],
                Approvals = [.. GroupApprovals],
                HasEarlier = false,
            });

        public Task<IAcpAttachment> AttachConversationAsync(string itemId, Action<AcpUpdateMessage> updated)
        {
            var snap = new AcpSnapshotMessage
            {
                ItemId = itemId,
                ProtocolVersion = AcpProtocolVersions.V2,
                Epoch = _epoch,
                Sequence = _convSeq,
                State = AcpStates.Ready,
                AgentId = "claude",
                AgentName = "Claude",
                Entries = [.. ConversationEntries],
                Composer = Composer,
                SwitchableAgents = SwitchableAgents,
            };
            return Task.FromResult<IAcpAttachment>(new FakeAttachment(snap, _epoch, _convSeq, [.. _journal]));
        }

        public Task<ProjectMessage> CreateProjectAsync(CreateProjectMessage request) => throw new NotSupportedException();
        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request) => throw new NotSupportedException();
        public Task RemoveItemAsync(string itemId) => throw new NotSupportedException();
        public Task RenameItemAsync(string itemId, string? title) => throw new NotSupportedException();
        public Task<ISessionAttachment> AttachAsync(string itemId, int columns, int rows, bool nativeSnapshot, bool claimSize, ISessionSink sink) => throw new NotSupportedException();
        public Task RestartAsync(string itemId) => throw new NotSupportedException();
        public Task<string> ResolveAsync(string path) => throw new NotSupportedException();
        public Task<IReadOnlyList<FileEntryMessage>> ListAsync(string directory) => throw new NotSupportedException();
        public Task<bool> ExistsAsync(string path) => throw new NotSupportedException();
        public Task<(byte[] Data, long Size)> ReadAsync(string path, long offset, int length) => throw new NotSupportedException();
        public Task WriteAsync(string path, string upload, byte[] data, bool last) => throw new NotSupportedException();
        public Task CreateFileAsync(string path) => throw new NotSupportedException();
        public Task CreateDirectoryAsync(string path) => throw new NotSupportedException();
        public Task RenameAsync(string path, string newPath) => throw new NotSupportedException();
        public Task DeleteAsync(string path, bool isDirectory) => throw new NotSupportedException();
        public Task<IDisposable> WatchAsync(string folder, Action changed) => throw new NotSupportedException();
        public Task<BrowseFolderResultMessage> BrowseFolderAsync(BrowseFolderMessage request) => throw new NotSupportedException();
        public Task<string> BrowseCreateDirectoryAsync(CreateBrowseFolderMessage request) => throw new NotSupportedException();
        public Task<string> GitAsync(string method, string arguments) => throw new NotSupportedException();

        private sealed class FakeAttachment(
            AcpSnapshotMessage snapshot,
            string epoch,
            long sequence,
            AcpUpdateMessage[] journal) : IAcpAttachment
        {
            public AcpSnapshotMessage Snapshot { get; } = snapshot;

            public bool TryGetMissedUpdates(string resumeEpoch, long resumeSequence, out IReadOnlyList<AcpUpdateMessage> missedUpdates)
            {
                if (!string.Equals(resumeEpoch, epoch, StringComparison.Ordinal) || resumeSequence > sequence)
                {
                    missedUpdates = [];
                    return false;
                }
                if (resumeSequence == sequence)
                {
                    missedUpdates = [];
                    return true;
                }
                var slice = journal.Where(u => u.Sequence > resumeSequence && u.Sequence <= sequence).ToList();
                if (slice.Count == 0 || slice[0].Sequence != resumeSequence + 1 || slice[^1].Sequence != sequence)
                {
                    missedUpdates = [];
                    return false;
                }
                missedUpdates = slice;
                return true;
            }

            public void Dispose() { }
        }
    }
}
