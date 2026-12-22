using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.App.Composition;
using Octopus.App.Remote;
using Octopus.App.Runtime;
using Octopus.App.Services;
using Octopus.App.Terminals;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Core.Terminals;
using Octopus.Platform;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Security;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Octopus.Terminal;
using Xunit;

namespace Octopus.App.Tests;

public sealed class RemoteProjectItemLifecycleTests
{
    [Fact]
    public void Remote_project_OpenTerminalTab_creates_item_on_host_and_attaches_with_host_id()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = RemoteHarness.Create(ct);

        var project = harness.ConnectAndSyncProject(ct);
        harness.Projects.SetCurrent(project.Id);

        // Trigger the exact synchronous UI entry point used by '+' / menu / shortcut.
        var syncReturn = harness.Runtime.OpenTerminalTab(title: "Cloud Shell");
        Assert.Null(syncReturn);

        WaitUntil(
            () => harness.HostWorkspace.CreatedRequests.Count == 1
                && project.Items.Any(i => string.Equals(i.Id, harness.HostWorkspace.LastCreatedId, StringComparison.Ordinal))
                && harness.Runtime.ActiveProjectDock?.Panes.ContainsKey(harness.HostWorkspace.LastCreatedId!) == true,
            TimeSpan.FromSeconds(5),
            ct);

        var createdId = harness.HostWorkspace.LastCreatedId!;
        Assert.DoesNotContain(project.Items, static i => i.Id.StartsWith("term-", StringComparison.Ordinal));
        var req = Assert.Single(harness.HostWorkspace.CreatedRequests);
        Assert.Equal(harness.HostWorkspace.ProjectId, req.ProjectId);
        Assert.Equal(ItemKinds.Terminal, req.Kind);
        Assert.Equal("Cloud Shell", req.Title);

        var pane = harness.Runtime.ActiveProjectDock!.Panes[createdId];
        var termView = Assert.IsType<AwTerminalTabView>(pane.Content);
        Assert.NotNull(termView.State?.ConnectionFactory);

        // Start a connection via the remote factory and verify it attaches to the host item (not "Item not found").
        var conn = termView.State!.ConnectionFactory!.Start(
            new LaunchSpec("sh", [], "/home/octo/workspace", new Dictionary<string, string>()),
            80,
            24);
        var output = ReadFirstChunk(conn, TimeSpan.FromSeconds(5), ct);
        Assert.Contains($"ATTACHED:{createdId}", output, StringComparison.Ordinal);
        Assert.Contains(createdId, harness.HostWorkspace.AttachedItemIds);

        WaitFor(conn.DisposeAsync().AsTask(), TimeSpan.FromSeconds(5), ct);
    }

    [Fact]
    public void Remote_project_OpenAgentTab_and_OpenAgentTerminalTab_create_items_on_host_with_expected_surface()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = RemoteHarness.Create(ct);

        var project = harness.ConnectAndSyncProject(ct);
        harness.Projects.SetCurrent(project.Id);

        Assert.Null(harness.Runtime.OpenAgentTab(
            agentId: "claude",
            title: "Cloud Claude",
            launch: new AgentLaunchOptions { Model = "sonnet", Prompt = "hello cloud" }));

        WaitUntil(() => harness.HostWorkspace.CreatedRequests.Count == 1, TimeSpan.FromSeconds(5), ct);
        var guiReq = harness.HostWorkspace.CreatedRequests[0];
        Assert.Equal(ItemKinds.Agent, guiReq.Kind);
        Assert.Equal("claude", guiReq.AgentId);
        Assert.Equal(ItemSurfaces.Gui, guiReq.Surface);
        Assert.Equal("sonnet", guiReq.Model);
        Assert.Equal("hello cloud", guiReq.Prompt);

        Assert.Null(harness.Runtime.OpenAgentTerminalTab(
            agentId: "codex",
            launch: new AgentLaunchOptions { Effort = "high" },
            title: "Cloud Codex CLI"));

        WaitUntil(() => harness.HostWorkspace.CreatedRequests.Count == 2, TimeSpan.FromSeconds(5), ct);
        var cliReq = harness.HostWorkspace.CreatedRequests[1];
        Assert.Equal(ItemKinds.Agent, cliReq.Kind);
        Assert.Equal("codex", cliReq.AgentId);
        Assert.Equal(ItemSurfaces.Terminal, cliReq.Surface);
        Assert.Equal("high", cliReq.Effort);

        Assert.DoesNotContain(project.Items, static i => i.Id.StartsWith("agent-", StringComparison.Ordinal));
        Assert.DoesNotContain(project.Items, static i => i.Id.StartsWith("term-", StringComparison.Ordinal));
    }

    [Fact]
    public void Remote_sync_removes_stale_local_only_items_and_closes_their_dock_tabs_without_calling_host_remove()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = RemoteHarness.Create(ct);

        var project = harness.ConnectAndSyncProject(ct);
        harness.Projects.SetCurrent(project.Id);

        // Simulate a legacy client-only bogus item like "term-f7458934" persisted in the mirrored project.
        var staleItem = new ProjectItem
        {
            Id = "term-f7458934",
            Kind = ProjectItemKind.Terminal,
            Title = "终端",
            RemoteHostId = harness.HostId,
        };
        harness.Projects.AddItem(project, staleItem, activate: true);
        var dock = harness.Runtime.ActiveProjectDock!;
        dock.OpenItem(staleItem, activate: true);
        Assert.True(dock.Panes.ContainsKey("term-f7458934"));

        // Re-sync from the host: the stale local-only item must be pruned and its tab closed,
        // without echoing a bogus RemoveItemAsync back to the host.
        WaitFor(harness.Runtime.RemoteProjectsBridge!.ImportHostProjectsAsync(harness.HostId, ct), TimeSpan.FromSeconds(5), ct);
        WaitUntil(
            () => !project.Items.Any(static i => i.Id == "term-f7458934") && !dock.Panes.ContainsKey("term-f7458934"),
            TimeSpan.FromSeconds(5),
            ct);

        Assert.DoesNotContain("term-f7458934", harness.HostWorkspace.RemovedItemIds);
    }

    [Fact]
    public void Closing_and_renaming_remote_tab_forwards_mutations_to_host()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = RemoteHarness.Create(ct);

        var project = harness.ConnectAndSyncProject(ct);
        harness.Projects.SetCurrent(project.Id);

        var opened = WaitFor(
            harness.Runtime.OpenRemoteItemAsync(project, agentId: null, title: "Initial", cancellationToken: ct),
            TimeSpan.FromSeconds(5),
            ct);
        Assert.NotNull(opened);
        var itemId = opened!.Id;

        harness.Projects.RenameItem(itemId, "Renamed Shell");
        WaitUntil(
            () => harness.HostWorkspace.RenamedItems.Any(r => r.ItemId == itemId && r.Title == "Renamed Shell"),
            TimeSpan.FromSeconds(5),
            ct);

        var closed = WaitFor(
            harness.Runtime.ActiveProjectDock!.CloseTabAsync(itemId, force: true),
            TimeSpan.FromSeconds(5),
            ct);
        Assert.True(closed);

        WaitUntil(
            () => harness.HostWorkspace.RemovedItemIds.Contains(itemId),
            TimeSpan.FromSeconds(5),
            ct);
    }

    [Fact]
    public void Remote_terminal_factory_reports_offline_and_attaches_after_reconnect()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = RemoteHarness.Create(ct);

        var project = harness.ConnectAndSyncProject(ct);
        var created = WaitFor(
            harness.Runtime.RemoteProjectsBridge!.CreateItemAsync(project, cancellationToken: ct),
            TimeSpan.FromSeconds(5),
            ct);
        Assert.NotNull(created);

        var factory = harness.Runtime.RemoteProjectsBridge.CreateRemoteTerminalFactory(project, created!);

        // Disconnect the host first: Start() should produce a clean offline message instead of throwing.
        WaitFor(harness.ClientRuntime.DisconnectAsync(harness.HostId), TimeSpan.FromSeconds(5), ct);
        Assert.Null(harness.ClientRuntime.ClientOf(harness.HostId));

        // Temporarily block reconnect while probing the offline message.
        harness.AllowDial = false;
        var offlineConn = factory.Start(
            new LaunchSpec("sh", [], "/home/octo/workspace", new Dictionary<string, string>()),
            80,
            24);
        var offlineOutput = ReadFirstChunk(offlineConn, TimeSpan.FromSeconds(5), ct);
        Assert.Contains("Cloud-Host", offlineOutput, StringComparison.Ordinal);
        WaitFor(offlineConn.DisposeAsync().AsTask(), TimeSpan.FromSeconds(5), ct);

        // Reconnect and call Start() again (Enter-to-restart): must attach to the live host session.
        harness.AllowDial = true;
        WaitFor(harness.ClientRuntime.ConnectAsync(harness.HostId), TimeSpan.FromSeconds(5), ct);
        var onlineConn = factory.Start(
            new LaunchSpec("sh", [], "/home/octo/workspace", new Dictionary<string, string>()),
            80,
            24);
        var onlineOutput = ReadFirstChunk(onlineConn, TimeSpan.FromSeconds(5), ct);
        Assert.Contains($"ATTACHED:{created!.Id}", onlineOutput, StringComparison.Ordinal);
        WaitFor(onlineConn.DisposeAsync().AsTask(), TimeSpan.FromSeconds(5), ct);
    }

    private static string ReadFirstChunk(ITerminalConnection connection, TimeSpan timeout, CancellationToken ct)
    {
        var task = Task.Run(async () =>
        {
            var sb = new StringBuilder();
            await foreach (var chunk in connection.ReadOutputAsync(ct).ConfigureAwait(false))
            {
                sb.Append(Encoding.UTF8.GetString(chunk.Span));
                if (sb.Length > 0)
                {
                    break;
                }
            }

            return sb.ToString();
        }, ct);

        return WaitFor(task, timeout, ct);
    }

    private static T WaitFor<T>(Task<T> task, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!task.IsCompleted && DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            Thread.Sleep(10);
        }

        Assert.True(task.IsCompleted, "Timed out waiting for async task.");
        return task.GetAwaiter().GetResult();
    }

    private static void WaitFor(Task task, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!task.IsCompleted && DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            Thread.Sleep(10);
        }

        Assert.True(task.IsCompleted, "Timed out waiting for async task.");
        task.GetAwaiter().GetResult();
    }

    private static void WaitUntil(Func<bool> condition, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition() && DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            Thread.Sleep(10);
        }

        Assert.True(condition(), "Timed out waiting for condition.");
    }

    private sealed class RemoteHarness : IDisposable
    {
        private readonly TempAppPaths _paths;
        private readonly DeviceIdentity _cloudHostIdentity;
        private readonly RemoteHostService _cloudHostService;
        private readonly List<Task> _serveTasks = [];

        public IProjectService Projects { get; }

        public RemoteClientRuntime ClientRuntime { get; }

        public AwWorkbenchRuntime Runtime { get; }

        public FakeCloudHostWorkspace HostWorkspace { get; }

        public string HostId { get; }

        public bool AllowDial { get; set; } = true;

        private RemoteHarness(
            TempAppPaths paths,
            DeviceIdentity cloudHostIdentity,
            RemoteHostService cloudHostService,
            IProjectService projects,
            RemoteClientRuntime clientRuntime,
            AwWorkbenchRuntime runtime,
            FakeCloudHostWorkspace hostWorkspace,
            string hostId)
        {
            _paths = paths;
            _cloudHostIdentity = cloudHostIdentity;
            _cloudHostService = cloudHostService;
            Projects = projects;
            ClientRuntime = clientRuntime;
            Runtime = runtime;
            HostWorkspace = hostWorkspace;
            HostId = hostId;
        }

        public static RemoteHarness Create(CancellationToken ct)
        {
            var paths = new TempAppPaths();
            Directory.CreateDirectory(paths.DataDirectory);
            Directory.CreateDirectory(paths.CacheDirectory);
            Directory.CreateDirectory(paths.Home);
            var remoteDir = Path.Combine(paths.DataDirectory, "remote");
            Directory.CreateDirectory(remoteDir);

            AwAppHost.Reset();
            AwAppHost.PlatformBackend = null;
            AwAppHost.ConfigureOverrides = services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAppPaths>(paths));
                services.Replace(ServiceDescriptor.Singleton<IAutoStartService, NoAutoStartService>());
                services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new FileSecretStore(paths)));
                services.Replace(ServiceDescriptor.Singleton(new UserHome(paths.Home)));
                services.Replace(ServiceDescriptor.Singleton(new AgentCustomizationService(paths.Home)));
            };

            var cloudHostIdentity = DeviceIdentity.Create();
            var hello = new HelloMessage
            {
                Protocol = RemoteProtocol.Version,
                MinProtocol = RemoteProtocol.Version,
                MaxProtocol = RemoteProtocol.LatestVersion,
                AppVersion = "2.0.0-test",
                Capabilities =
                [
                    RemoteMethods.CapabilityWorkspace,
                    RemoteMethods.CapabilityAcpGui,
                    RemoteMethods.CapabilityProjectGroups,
                ],
            };

            var hostWorkspace = new FakeCloudHostWorkspace();
            var cloudHostService = new RemoteHostService(
                cloudHostIdentity,
                () => new DeviceDescription("Cloud-Host", DeviceKind.Cloud),
                new PairedPeerStore(Path.Combine(remoteDir, "cloud-devices.json")),
                hostWorkspace,
                hello);
            cloudHostService.OpenPairing(TimeSpan.FromMinutes(2));

            var projects = AwAppHost.Get<IProjectService>();
            var clientRuntime = AwAppHost.Get<RemoteClientRuntime>();
            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            WaitFor(runtime.InitializeAsync(ct), TimeSpan.FromSeconds(10), ct);

            var harness = new RemoteHarness(
                paths,
                cloudHostIdentity,
                cloudHostService,
                projects,
                clientRuntime,
                runtime,
                hostWorkspace,
                cloudHostIdentity.Id);

            clientRuntime.Dial = (_, _) =>
            {
                if (!harness.AllowDial)
                {
                    return Task.FromException<IMessageTransport>(new IOException("Simulated offline host."));
                }

                var (clientTransport, hostTransport) = InMemoryTransport.CreatePair();
                harness._serveTasks.Add(cloudHostService.ServeAsync(hostTransport, cancellationToken: ct));
                return Task.FromResult<IMessageTransport>(clientTransport);
            };

            var pairingLink = cloudHostService.CreatePairingLink(["ws://192.168.1.25:47600/"])!.ToString();
            WaitFor(
                clientRuntime.PairAsync(pairingLink, null, ct),
                TimeSpan.FromSeconds(10),
                ct);

            return harness;
        }

        public Project ConnectAndSyncProject(CancellationToken ct)
        {
            var connected = WaitFor(
                Runtime.RemoteProjectsBridge!.ConnectAndSyncDeviceAsync(HostId, isCloud: false, ct),
                TimeSpan.FromSeconds(5),
                ct);
            Assert.True(connected);

            var project = Projects.Projects.FirstOrDefault(p =>
                string.Equals(p.RemoteHost, HostId, StringComparison.Ordinal)
                && string.Equals(p.RemoteId, HostWorkspace.ProjectId, StringComparison.Ordinal));
            Assert.NotNull(project);
            return project!;
        }

        public void Dispose()
        {
            AwAppHost.Reset();
            _cloudHostService.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _cloudHostIdentity.Dispose();
            _paths.Dispose();
        }
    }

    private sealed class FakeCloudHostWorkspace(string projectId = "cloud-proj-1") : IHostWorkspace
    {
        private readonly ConcurrentDictionary<string, ItemMessage> _items = new(StringComparer.Ordinal);
        private int _nextId;

        public string ProjectId { get; } = projectId;

        public List<CreateItemMessage> CreatedRequests { get; } = [];

        public List<string> AttachedItemIds { get; } = [];

        public List<string> RemovedItemIds { get; } = [];

        public List<(string ItemId, string? Title)> RenamedItems { get; } = [];

        public string? LastCreatedId { get; private set; }

        public HostInfoMessage Info { get; } = new()
        {
            Name = "Cloud-Host",
            Os = "linux",
            AppVersion = "2.0.0-test",
            Home = "/home/octo",
        };

        public event Action? Changed;

        public event Action<ItemMessage>? ItemChanged;

        public Task<IReadOnlyList<ProjectMessage>> ListProjectsAsync() =>
            Task.FromResult<IReadOnlyList<ProjectMessage>>(
            [
                new ProjectMessage
                {
                    Id = ProjectId,
                    Name = "workspace",
                    Path = "/home/octo/workspace",
                },
            ]);

        public Task<ProjectMessage> CreateProjectAsync(CreateProjectMessage request) => throw new NotSupportedException();

        public Task<IReadOnlyList<ItemMessage>> ListItemsAsync(string projectId) =>
            Task.FromResult<IReadOnlyList<ItemMessage>>([.. _items.Values]);

        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request)
        {
            CreatedRequests.Add(request);
            var id = $"hostitem{Interlocked.Increment(ref _nextId):D4}";
            var item = new ItemMessage
            {
                Id = id,
                ProjectId = request.ProjectId,
                Kind = request.Kind,
                Title = string.IsNullOrWhiteSpace(request.Title) ? (request.AgentId ?? "Terminal") : request.Title,
                AgentId = request.AgentId,
                Surface = request.Surface,
                WorkspaceId = request.WorkspaceId,
            };
            _items[id] = item;
            LastCreatedId = id;
            ItemChanged?.Invoke(item);
            Changed?.Invoke();
            return Task.FromResult(item);
        }

        public Task RemoveItemAsync(string itemId)
        {
            RemovedItemIds.Add(itemId);
            _items.TryRemove(itemId, out _);
            Changed?.Invoke();
            return Task.CompletedTask;
        }

        public Task RenameItemAsync(string itemId, string? title)
        {
            RenamedItems.Add((itemId, title));
            if (_items.TryGetValue(itemId, out var existing) && !string.IsNullOrWhiteSpace(title))
            {
                existing.Title = title;
                ItemChanged?.Invoke(existing);
            }

            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<AgentMessage>> ListAgentsAsync() =>
            Task.FromResult<IReadOnlyList<AgentMessage>>(
            [
                new AgentMessage { Id = "claude", Name = "Claude Code", SupportsAcp = true, DefaultSurface = ItemSurfaces.Gui },
                new AgentMessage { Id = "codex", Name = "Codex", SupportsAcp = true, DefaultSurface = ItemSurfaces.Terminal },
            ]);

        public Task<ISessionAttachment> AttachAsync(
            string itemId,
            int columns,
            int rows,
            bool nativeSnapshot,
            bool claimSize,
            ISessionSink sink)
        {
            if (!_items.ContainsKey(itemId))
            {
                throw new RemoteException(RemoteMethods.NotFound, $"Item not found: {itemId}");
            }

            AttachedItemIds.Add(itemId);
            return Task.FromResult<ISessionAttachment>(
                new FakeSessionAttachment(Encoding.UTF8.GetBytes($"ATTACHED:{itemId}\r\n"), columns, rows, claimSize));
        }

        public Task RestartAsync(string itemId) => Task.CompletedTask;
        public Task<string> ResolveAsync(string path) => Task.FromResult(path);
        public Task<IReadOnlyList<FileEntryMessage>> ListAsync(string directory) => Task.FromResult<IReadOnlyList<FileEntryMessage>>([]);
        public Task<bool> ExistsAsync(string path) => Task.FromResult(true);
        public Task<(byte[] Data, long Size)> ReadAsync(string path, long offset, int length) => Task.FromResult((Array.Empty<byte>(), 0L));
        public Task WriteAsync(string path, string upload, byte[] data, bool last) => Task.CompletedTask;
        public Task CreateFileAsync(string path) => Task.CompletedTask;
        public Task CreateDirectoryAsync(string path) => Task.CompletedTask;
        public Task RenameAsync(string path, string newPath) => Task.CompletedTask;
        public Task DeleteAsync(string path, bool isDirectory) => Task.CompletedTask;
        public Task<IDisposable> WatchAsync(string folder, Action changed) => Task.FromResult<IDisposable>(new NoopDisposable());
        public Task<BrowseFolderResultMessage> BrowseFolderAsync(BrowseFolderMessage request) => Task.FromResult(new BrowseFolderResultMessage());
        public Task<string> BrowseCreateDirectoryAsync(CreateBrowseFolderMessage request) => Task.FromResult("/home/octo");
        public Task<string> GitAsync(string method, string arguments) => Task.FromResult("{}");

        private sealed class FakeSessionAttachment : ISessionAttachment
        {
            private byte[]? _snapshot;

            public FakeSessionAttachment(byte[] initialSnapshot, int columns, int rows, bool ownsSize)
            {
                _snapshot = initialSnapshot;
                Position = (ulong)initialSnapshot.Length;
                Columns = columns;
                Rows = rows;
                OwnsSize = ownsSize;
            }

            public ulong Position { get; }
            public bool IsNative => false;
            public int SnapshotLength => _snapshot?.Length ?? 0;
            public int Columns { get; private set; }
            public int Rows { get; private set; }
            public string? Title => "Cloud Shell";
            public bool IsRunning => true;
            public int? ExitCode => null;
            public bool OwnsSize { get; private set; }

            public byte[] TakeSnapshot()
            {
                var data = _snapshot ?? [];
                _snapshot = null;
                return data;
            }

            public void Input(ReadOnlySpan<byte> bytes)
            {
            }

            public (bool Applied, int Columns, int Rows) Resize(int nextColumns, int nextRows, bool claim)
            {
                if (claim)
                {
                    OwnsSize = true;
                }

                if (OwnsSize)
                {
                    Columns = nextColumns;
                    Rows = nextRows;
                    return (true, Columns, Rows);
                }

                return (false, Columns, Rows);
            }

            public (int Columns, int Rows) ReleaseSize()
            {
                OwnsSize = false;
                return (Columns, Rows);
            }

            public void Dispose()
            {
            }
        }

        private sealed class NoopDisposable : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }
}
