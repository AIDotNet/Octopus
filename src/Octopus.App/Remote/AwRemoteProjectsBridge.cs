using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text;
using Octopus.Agents;
using Octopus.App.Activity;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Common;
using Octopus.App.Common.Icons;
using Octopus.App.Explorer;
using Octopus.App.Files.Live;
using Octopus.App.Localization;
using Octopus.App.Platform;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Core.Terminals;
using Octopus.Git;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;
using Octopus.Runtime.Remote;
using Octopus.Terminal;

namespace Octopus.App.Remote;

/// <summary>
/// Live bridge for remote client mode over <see cref="RemoteClientRuntime"/>:
/// connects to paired remote desktops and Octopus Cloud hosts, mirrors their project lists and items into
/// <see cref="IProjectService"/>, populates the remote Explorer file tree, attaches
/// <see cref="AwRemoteFileWatchBridge"/> for debounced remote FS change pushes, and hosts live
/// <see cref="AwRemoteAgentGuiTabView"/> sessions streaming <see cref="RemoteHostClient.AcpUpdated"/> deltas.
/// </summary>
public sealed class AwRemoteProjectsBridge : IDisposable
{
    private readonly RemoteClientRuntime _clientRuntime;
    private readonly IProjectService _projects;
    private readonly ISessionTelemetryService? _telemetry;
    private readonly AwExplorerPanelState _explorerState;
    private readonly AwRemoteFileWatchBridge? _fileWatchBridge;
    private readonly AwUiDispatcher? _dispatcher;
    private readonly IAgentCatalog? _agentCatalog;
    private readonly IItemActivityService? _activityService;

    private readonly ConcurrentDictionary<string, AttachedHostClient> _attachedHosts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RemoteGitService> _remoteGitServices = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string HostId, string ItemId), RemoteAgentSessionEntry> _remoteSessions = new();
    private readonly Dictionary<string, string?> _customTitles = new(StringComparer.Ordinal);
    private static readonly TimeSpan[] AttachRetryDelays = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8)];

    private readonly CancellationTokenSource _disposeCts = new();
    private long _remoteExplorerGeneration;
    private bool _applying;
    private bool _disposed;

    public AwRemoteProjectsBridge(
        RemoteClientRuntime clientRuntime,
        IProjectService projects,
        AwExplorerPanelState explorerState,
        AwRemoteFileWatchBridge? fileWatchBridge = null,
        AwUiDispatcher? dispatcher = null,
        IAgentCatalog? agentCatalog = null,
        IItemActivityService? activityService = null,
        ISessionTelemetryService? telemetry = null)
    {
        _telemetry = telemetry;
        _clientRuntime = clientRuntime ?? throw new ArgumentNullException(nameof(clientRuntime));
        _projects = projects ?? throw new ArgumentNullException(nameof(projects));
        _explorerState = explorerState ?? throw new ArgumentNullException(nameof(explorerState));
        _fileWatchBridge = fileWatchBridge;
        _dispatcher = dispatcher;
        _agentCatalog = agentCatalog;
        _activityService = activityService;
        _projects.Changed += OnProjectsChanged;
        _clientRuntime.StateChanged += OnHostStateChanged;
    }

    /// <summary>Raised whenever remote host projects, files, or session connection states change.</summary>
    public event EventHandler? Changed;

    /// <summary>
    /// Connects to <paramref name="hostId"/> (using cloud auto-trust when <paramref name="isCloud"/> is true),
    /// attaches <see cref="AwRemoteFileWatchBridge"/>, syncs the host's projects and items, and refreshes the
    /// remote Explorer tree if an active project lives on <paramref name="hostId"/>.
    /// </summary>
    public async Task<bool> ConnectAndSyncDeviceAsync(
        string hostId,
        bool isCloud = false,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(hostId))
        {
            return false;
        }

        var normalizedHostId = hostId.Trim();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, cancellationToken);
        var ct = linked.Token;

        try
        {
            var client = await EnsureConnectedClientAsync(normalizedHostId, isCloud, ct).ConfigureAwait(false);
            if (client is null)
            {
                return false;
            }

            EnsureClientAttached(normalizedHostId, client);
            await ImportHostProjectsCoreAsync(normalizedHostId, client, ct).ConfigureAwait(false);

            var current = _projects.Current;
            if (current is not null
                && string.Equals(current.RemoteHost, normalizedHostId, StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(current.Path))
            {
                await RefreshRemoteExplorerAsync(normalizedHostId, current.Path, ct).ConfigureAwait(false);
            }

            NotifyChanged();
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Fetches the remote host's projects and groups and reconciles them into <see cref="IProjectService"/>.</summary>
    public async Task<RemoteHostSyncResult?> ImportHostProjectsAsync(
        string hostId,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(hostId))
        {
            return null;
        }

        var normalizedHostId = hostId.Trim();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, cancellationToken);
        var ct = linked.Token;

        var client = await EnsureConnectedClientAsync(
            normalizedHostId,
            isCloud: _clientRuntime.IsCloudHost(normalizedHostId),
            ct).ConfigureAwait(false);
        if (client is null)
        {
            return null;
        }

        EnsureClientAttached(normalizedHostId, client);
        var result = await ImportHostProjectsCoreAsync(normalizedHostId, client, ct).ConfigureAwait(false);
        NotifyChanged();
        return result;
    }

    /// <summary>Lists directory entries on a connected remote host.</summary>
    public async Task<IReadOnlyList<FileEntryMessage>> ListFilesAsync(
        string hostId,
        string remotePath,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(hostId) || string.IsNullOrWhiteSpace(remotePath))
        {
            return [];
        }

        var normalizedHostId = hostId.Trim();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, cancellationToken);
        var ct = linked.Token;

        var client = await EnsureConnectedClientAsync(
            normalizedHostId,
            isCloud: _clientRuntime.IsCloudHost(normalizedHostId),
            ct).ConfigureAwait(false);
        if (client is null)
        {
            return [];
        }

        EnsureClientAttached(normalizedHostId, client);
        return await client.ListFolderAsync(remotePath, ct).ConfigureAwait(false);
    }

    /// <summary>Returns a cached <see cref="RemoteGitService"/> executing Git commands on <paramref name="hostId"/>.</summary>
    public IGitService GetGitService(string hostId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostId);
        var normalized = hostId.Trim();
        return _remoteGitServices.GetOrAdd(normalized, id => new RemoteGitService(_clientRuntime, id));
    }

    /// <summary>Reads raw bytes of a file on <paramref name="hostId"/>.</summary>
    public async Task<byte[]?> ReadFileBytesAsync(
        string hostId,
        string remotePath,
        long maxBytes = 20 * 1024 * 1024,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(hostId) || string.IsNullOrWhiteSpace(remotePath))
        {
            return null;
        }

        var normalizedHostId = hostId.Trim();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, cancellationToken);
        var ct = linked.Token;

        var client = await EnsureConnectedClientAsync(
            normalizedHostId,
            isCloud: _clientRuntime.IsCloudHost(normalizedHostId),
            ct).ConfigureAwait(false);
        if (client is null)
        {
            return null;
        }

        EnsureClientAttached(normalizedHostId, client);
        return await client.ReadFileAsync(remotePath, maxBytes, ct).ConfigureAwait(false);
    }

    /// <summary>Reads UTF-8 text of a file on <paramref name="hostId"/>.</summary>
    public async Task<string?> ReadFileTextAsync(
        string hostId,
        string remotePath,
        long maxBytes = 4 * 1024 * 1024,
        CancellationToken cancellationToken = default)
    {
        var bytes = await ReadFileBytesAsync(hostId, remotePath, maxBytes, cancellationToken).ConfigureAwait(false);
        return bytes is null ? null : Encoding.UTF8.GetString(bytes);
    }

    /// <summary>Writes UTF-8 text to a file on <paramref name="hostId"/>.</summary>
    public async Task WriteFileTextAsync(
        string hostId,
        string remotePath,
        string content,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(hostId) || string.IsNullOrWhiteSpace(remotePath))
        {
            throw new IOException("Remote host or file path is empty.");
        }

        var normalizedHostId = hostId.Trim();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, cancellationToken);
        var ct = linked.Token;

        var client = await EnsureConnectedClientAsync(
            normalizedHostId,
            isCloud: _clientRuntime.IsCloudHost(normalizedHostId),
            ct).ConfigureAwait(false)
            ?? throw new IOException(_clientRuntime.ErrorOf(normalizedHostId) ?? $"Remote host '{normalizedHostId}' is offline.");

        EnsureClientAttached(normalizedHostId, client);
        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content ?? string.Empty);
        await client.WriteFileAsync(remotePath, bytes, ct).ConfigureAwait(false);
    }

    /// <summary>Creates an empty file on <paramref name="hostId"/>.</summary>
    public async Task CreateFileAsync(
        string hostId,
        string remotePath,
        CancellationToken cancellationToken = default)
    {
        var client = await RequireConnectedClientAsync(hostId, cancellationToken).ConfigureAwait(false);
        await client.CreateFileAsync(remotePath, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Creates a directory on <paramref name="hostId"/>.</summary>
    public async Task CreateDirectoryAsync(
        string hostId,
        string remotePath,
        CancellationToken cancellationToken = default)
    {
        var client = await RequireConnectedClientAsync(hostId, cancellationToken).ConfigureAwait(false);
        await client.CreateDirectoryAsync(remotePath, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Renames a file or directory on <paramref name="hostId"/>.</summary>
    public async Task RenamePathAsync(
        string hostId,
        string oldPath,
        string newPath,
        CancellationToken cancellationToken = default)
    {
        var client = await RequireConnectedClientAsync(hostId, cancellationToken).ConfigureAwait(false);
        await client.RenameAsync(oldPath, newPath, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes a file or directory on <paramref name="hostId"/>.</summary>
    public async Task DeletePathAsync(
        string hostId,
        string remotePath,
        bool isDirectory,
        CancellationToken cancellationToken = default)
    {
        var client = await RequireConnectedClientAsync(hostId, cancellationToken).ConfigureAwait(false);
        await client.DeleteAsync(remotePath, isDirectory, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Creates a project on <paramref name="hostId"/> and mirrors its host-assigned ID into <see cref="IProjectService"/>.</summary>
    public async Task<Project?> CreateRemoteProjectAsync(
        string hostId,
        string remotePath,
        string? name = null,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(hostId) || string.IsNullOrWhiteSpace(remotePath))
        {
            return null;
        }

        var normalizedHostId = hostId.Trim();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, cancellationToken);
        var ct = linked.Token;

        var client = await RequireConnectedClientAsync(normalizedHostId, ct).ConfigureAwait(false);
        var created = await client.CreateProjectAsync(remotePath.Trim(), string.IsNullOrWhiteSpace(name) ? null : name.Trim(), createFolder: false, ct)
            .ConfigureAwait(false);

        Project? mirrored = null;
        await RunOnUiAsync(() =>
        {
            if (_disposed)
            {
                return;
            }

            _applying = true;
            try
            {
                var displayName = string.IsNullOrWhiteSpace(created.Name) ? ExtractRemoteName(created.Path) : created.Name;
                mirrored = _projects.AddRemoteProject(normalizedHostId, created.Id, created.Path, displayName);
            }
            finally
            {
                _applying = false;
            }
        }, ct).ConfigureAwait(false);

        NotifyChanged();
        return mirrored;
    }

    internal async Task<IReadOnlyList<AwSessionAgentRow>> ListSessionRowsAsync(Project project, CancellationToken cancellationToken)
    {
        if (project.RemoteHost is not { Length: > 0 } hostId) return [];
        var client = await RequireConnectedClientAsync(hostId, cancellationToken).ConfigureAwait(false);
        var agents = await client.ListAgentsAsync(cancellationToken).ConfigureAwait(false);
        var history = new ProjectSessionsMessage();
        if (client.SupportsProjectSessions && project.RemoteId is { Length: > 0 } projectId)
        {
            history = await client.ListProjectSessionsAsync(projectId, cancellationToken).ConfigureAwait(false);
        }

        return BuildSessionRows(project.Id, agents, history);
    }

    internal static IReadOnlyList<AwSessionAgentRow> BuildSessionRows(
        string projectId, IReadOnlyList<AgentMessage> agents, ProjectSessionsMessage history)
    {
        var now = DateTimeOffset.UtcNow;
        var groups = history.Sessions.OrderByDescending(s => s.UpdatedAt).ToLookup(s => s.AgentId, StringComparer.OrdinalIgnoreCase);
        var rows = new List<AwSessionAgentRow>();
        foreach (var agent in agents)
        {
            var items = groups[agent.Id].Select(s => new AwSessionItemRow(
                s.SessionId, agent.Id, string.IsNullOrWhiteSpace(s.Title) ? s.SessionId : s.Title,
                AwRelativeTime.Format(s.UpdatedAt, now), s.Model ?? agent.Name,
                WorkspaceLabel: s.WorkspaceLabel, IsWorktree: s.WorkspaceId is not null,
                WorkspaceId: s.WorkspaceId, RemoteProjectKey: projectId)).ToList();
            var summary = AppLangResources.Format(AppLangResourceKind.AgentGuiSessionHistoryCount, items.Count);
            rows.Add(new AwSessionAgentRow(agent.Id, agent.Name, summary, Sessions: items));
        }
        return rows;
    }

    private async Task<RemoteHostClient> RequireConnectedClientAsync(string hostId, CancellationToken cancellationToken)
    {
        var normalizedHostId = hostId.Trim();
        var client = await EnsureConnectedClientAsync(
            normalizedHostId,
            isCloud: _clientRuntime.IsCloudHost(normalizedHostId),
            cancellationToken).ConfigureAwait(false)
            ?? throw new IOException(_clientRuntime.ErrorOf(normalizedHostId) ?? $"Remote host '{normalizedHostId}' is offline.");
        EnsureClientAttached(normalizedHostId, client);
        return client;
    }

    /// <summary>Refreshes the Explorer panel's root file tree and Git repositories from a remote host directory and starts FS watch pushes.</summary>
    public async Task RefreshRemoteExplorerAsync(
        string hostId,
        string remotePath,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(hostId) || string.IsNullOrWhiteSpace(remotePath))
        {
            return;
        }

        var normalizedHostId = hostId.Trim();
        var refreshGen = Interlocked.Increment(ref _remoteExplorerGeneration);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, cancellationToken);
        var ct = linked.Token;

        await RunOnUiAsync(() =>
        {
            if (_disposed || Volatile.Read(ref _remoteExplorerGeneration) != refreshGen)
            {
                return;
            }

            using (_explorerState.BeginBatchUpdate())
            {
                if (!string.IsNullOrWhiteSpace(_explorerState.ProjectPath) && _explorerState.RootFiles.Count > 0)
                {
                    _explorerState.CaptureExpandedDirectories(_explorerState.ProjectPath);
                }

                _explorerState.ProjectPath = remotePath;
                _explorerState.ProjectName = _projects.Current?.Name ?? ExtractRemoteName(remotePath);
                _explorerState.WorkspaceBranchBanner = null;
                _explorerState.RootFiles.Clear();
                _explorerState.NameSearchResults = [];
                _explorerState.ReplaceGitRepositories([]);
                _explorerState.SearchResults.Clear();
                _explorerState.SearchError = null;
                _explorerState.IsSearchTruncated = false;
                if (_explorerState.Subagent.HasTarget)
                {
                    _explorerState.Subagent.Clear();
                    _explorerState.RestoreTabAfterSubagentClose();
                }

                _explorerState.IsLoadingFiles = true;
                _explorerState.IsLoadingGit = true;
            }
        }, ct).ConfigureAwait(false);

        try
        {
            var client = await EnsureConnectedClientAsync(
                normalizedHostId,
                isCloud: _clientRuntime.IsCloudHost(normalizedHostId),
                ct).ConfigureAwait(false);
            if (client is null || Volatile.Read(ref _remoteExplorerGeneration) != refreshGen)
            {
                return;
            }

            EnsureClientAttached(normalizedHostId, client);
            var entriesTask = client.ListFolderAsync(remotePath, ct);
            var gitTask = LoadRemoteGitRepositoriesAsync(normalizedHostId, remotePath, ct);
            await Task.WhenAll(entriesTask, gitTask).ConfigureAwait(false);

            if (_disposed || Volatile.Read(ref _remoteExplorerGeneration) != refreshGen)
            {
                return;
            }

            var entries = await entriesTask.ConfigureAwait(false);
            var (groups, statusByRemotePath) = await gitTask.ConfigureAwait(false);
            var nodes = BuildRemoteTreeNodes(entries, remotePath, depth: 0, statusByRemotePath);
            var savedExpanded = _explorerState.GetSavedExpandedDirectories(remotePath);
            if (savedExpanded.Count > 0)
            {
                await RestoreRemoteExpandedDirectoriesAsync(
                    client,
                    remotePath,
                    nodes,
                    savedExpanded,
                    statusByRemotePath,
                    ct).ConfigureAwait(false);
            }

            await RunOnUiAsync(() =>
            {
                if (_disposed || Volatile.Read(ref _remoteExplorerGeneration) != refreshGen)
                {
                    return;
                }

                using (_explorerState.BeginBatchUpdate())
                {
                    _explorerState.ReplaceGitRepositories(groups);
                    _explorerState.WorkspaceBranchBanner = groups.FirstOrDefault()?.Branch;
                    _explorerState.RootFiles.Clear();
                    foreach (var node in nodes)
                    {
                        _explorerState.RootFiles.Add(node);
                    }
                }
            }, ct).ConfigureAwait(false);

            try
            {
                await client.WatchFolderAsync(remotePath, ct).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Older hosts or restricted paths may decline watch requests; manual refresh still works.
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
        }
        finally
        {
            await RunOnUiAsync(() =>
            {
                if (!_disposed && Volatile.Read(ref _remoteExplorerGeneration) == refreshGen)
                {
                    _explorerState.IsLoadingFiles = false;
                    _explorerState.IsLoadingGit = false;
                }
            }, CancellationToken.None).ConfigureAwait(false);
            NotifyChanged();
        }
    }

    private async Task<(List<AwGitRepositoryGroup> Groups, Dictionary<string, string> StatusByPath)> LoadRemoteGitRepositoriesAsync(
        string hostId,
        string remotePath,
        CancellationToken cancellationToken)
    {
        var groups = new List<AwGitRepositoryGroup>();
        var statusByPath = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            var git = GetGitService(hostId);
            var repoRoot = await git.FindRepositoryRootAsync(remotePath, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(repoRoot))
            {
                return (groups, statusByPath);
            }

            var statusTask = git.GetStatusAsync(repoRoot, cancellationToken);
            var commitsTask = git.GetLogAsync(repoRoot, count: 10, cancellationToken);
            var stashTask = git.GetStashCountAsync(repoRoot, cancellationToken);
            await Task.WhenAll(statusTask, commitsTask, stashTask).ConfigureAwait(false);

            var status = await statusTask.ConfigureAwait(false);
            var commits = await commitsTask.ConfigureAwait(false);
            var stashCount = await stashTask.ConfigureAwait(false);
            var conflictedPaths = status?.Changes
                .Where(static c => c.Kind == GitChangeKind.Conflicted)
                .Select(static c => c.Path)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var opState = await git.GetOperationStateAsync(repoRoot, conflictedPaths, cancellationToken).ConfigureAwait(false);

            var repoName = ExtractRemoteName(repoRoot);
            var group = new AwGitRepositoryGroup(
                repoId: $"{hostId}:{repoRoot}",
                displayName: string.IsNullOrWhiteSpace(repoName) ? repoRoot : repoName,
                rootPath: repoRoot,
                branch: status?.Branch ?? "HEAD")
            {
                Ahead = status?.Ahead ?? 0,
                Behind = status?.Behind ?? 0,
                StashCount = stashCount,
                OperationState = opState.Kind == GitOperationKind.None ? null : opState.Kind.ToString(),
                OperationDetail = opState.TargetRef,
                CanLoadMoreCommits = commits.Count >= 10,
            };

            if (status is not null)
            {
                var normalizedRepoRoot = NormalizeRemotePath(repoRoot);
                foreach (var change in status.Changes)
                {
                    if (change.IsStaged)
                    {
                        group.StagedChanges.Add(change);
                    }
                    else
                    {
                        group.UnstagedChanges.Add(change);
                    }

                    var changeFullPath = !string.IsNullOrWhiteSpace(change.FullPath)
                        ? NormalizeRemotePath(change.FullPath)
                        : $"{normalizedRepoRoot}/{change.Path.TrimStart('/')}";
                    statusByPath[changeFullPath] = RemoteGitChangeLetter(change.Kind);
                }
            }

            foreach (var commit in commits)
            {
                group.RecentCommits.Add(commit);
            }

            groups.Add(group);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Non-Git remote folder or transient RPC error: leave Git repositories empty rather than leaking stale local state.
        }

        return (groups, statusByPath);
    }

    private static string NormalizeRemotePath(string path) =>
        path.Replace('\\', '/').TrimEnd('/');

    private static string RemoteGitChangeLetter(GitChangeKind kind) => kind switch
    {
        GitChangeKind.Added => "A",
        GitChangeKind.Untracked => "U",
        GitChangeKind.Deleted => "D",
        GitChangeKind.Renamed => "R",
        GitChangeKind.Conflicted => "!",
        _ => "M",
    };

    /// <summary>Lazily expands a remote directory node in <see cref="AwExplorerPanelState"/>.</summary>
    public async Task ExpandRemoteDirectoryAsync(
        string hostId,
        AwFileTreeNode node,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (_disposed || !node.IsDirectory || string.IsNullOrWhiteSpace(hostId))
        {
            return;
        }

        await RunOnUiAsync(() => node.IsLoadingChildren = true, cancellationToken).ConfigureAwait(false);
        try
        {
            var entries = await ListFilesAsync(hostId, node.FullPath, cancellationToken).ConfigureAwait(false);
            var rootPath = _explorerState.ProjectPath ?? string.Empty;
            var children = BuildRemoteTreeNodes(entries, rootPath, node.Depth + 1);

            await RunOnUiAsync(() =>
            {
                node.Children.Clear();
                foreach (var child in children)
                {
                    node.Children.Add(child);
                }

                node.HasUnloadedChildren = false;
                node.IsExpanded = true;
                _explorerState.CaptureExpandedDirectories(_explorerState.ProjectPath);
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
        }
        finally
        {
            await RunOnUiAsync(() => node.IsLoadingChildren = false, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static async Task RestoreRemoteExpandedDirectoriesAsync(
        RemoteHostClient client,
        string remoteRoot,
        List<AwFileTreeNode> rootNodes,
        IReadOnlySet<string> savedExpanded,
        Dictionary<string, string> statusByRemotePath,
        CancellationToken cancellationToken)
    {
        const int maxRestoredDirectories = 24;
        var restoredCount = 0;
        var queue = new Queue<AwFileTreeNode>(rootNodes);

        while (queue.Count > 0 && restoredCount < maxRestoredDirectories)
        {
            var node = queue.Dequeue();
            if (!node.IsDirectory)
            {
                continue;
            }

            var normalized = NormalizeRemotePath(node.FullPath);
            if (!savedExpanded.Contains(normalized))
            {
                continue;
            }

            restoredCount++;
            try
            {
                var childEntries = await client.ListFolderAsync(node.FullPath, cancellationToken).ConfigureAwait(false);
                var children = BuildRemoteTreeNodes(childEntries, remoteRoot, node.Depth + 1, statusByRemotePath);
                node.Children.Clear();
                foreach (var child in children)
                {
                    node.Children.Add(child);
                    if (child.IsDirectory)
                    {
                        queue.Enqueue(child);
                    }
                }

                node.HasUnloadedChildren = false;
                node.IsExpanded = true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // Best-effort restore: skip vanished or inaccessible remote folders.
            }
        }
    }

    /// <summary>
    /// Creates a terminal or agent item on <see cref="Project.RemoteHost"/> via <see cref="RemoteHostClient.CreateItemAsync"/>,
    /// mirrors the created host item into <see cref="IProjectService"/> with the host-assigned ID, and returns it.
    /// </summary>
    /// <param name="activate">False leaves the user where they are.</param>
    public async Task<ProjectItem?> CreateItemAsync(
        Project project,
        string? agentId = null,
        AgentLaunchOptions? launch = null,
        string? workspaceId = null,
        string? title = null,
        bool activate = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (_disposed || string.IsNullOrWhiteSpace(project.RemoteHost))
        {
            return null;
        }

        var hostId = project.RemoteHost.Trim();
        var isCloud = _clientRuntime.IsCloudHost(hostId);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, cancellationToken);
        var ct = linked.Token;

        var client = await EnsureConnectedClientAsync(hostId, isCloud, ct).ConfigureAwait(false)
            ?? throw new IOException(_clientRuntime.ErrorOf(hostId) ?? $"Remote host '{hostId}' is offline.");

        EnsureClientAttached(hostId, client);

        var remoteProjectId = project.RemoteId?.Trim();
        if (string.IsNullOrWhiteSpace(remoteProjectId))
        {
            await ImportHostProjectsCoreAsync(hostId, client, ct).ConfigureAwait(false);
            remoteProjectId = project.RemoteId?.Trim();
        }

        if (string.IsNullOrWhiteSpace(remoteProjectId))
        {
            throw new InvalidOperationException($"Remote project '{project.Name}' is missing its host project id.");
        }

        var normalizedAgentId = string.IsNullOrWhiteSpace(agentId) ? null : agentId.Trim();
        string? requestedSurface = null;
        string? hostBackendRef = null;
        if (normalizedAgentId is not null)
        {
            if (launch?.Surface == AgentSurface.Gui && client.SupportsAcpGui)
            {
                requestedSurface = ItemSurfaces.Gui;
            }
            else if (launch?.Surface == AgentSurface.Terminal)
            {
                requestedSurface = ItemSurfaces.Terminal;
            }
            else if (launch?.Surface is null && client.SupportsAcpGui)
            {
                var remoteAgent = _clientRuntime.AgentsOf(hostId)
                    .FirstOrDefault(a => string.Equals(a.Id, normalizedAgentId, StringComparison.OrdinalIgnoreCase));
                if (remoteAgent is { SupportsAcp: true, DefaultSurface: ItemSurfaces.Gui })
                {
                    requestedSurface = ItemSurfaces.Gui;
                }
            }

            var effectiveRef = launch?.BackendRef;
            if (string.IsNullOrWhiteSpace(effectiveRef)
                && project.AgentBackends is not null
                && project.AgentBackends.TryGetValue(normalizedAgentId, out var projectRef))
            {
                effectiveRef = projectRef;
            }

            if (!AgentBackendRefs.TryParseTunnel(effectiveRef, out _))
            {
                hostBackendRef = HostProviderSettingsHelper.NormalizeHostBackendRef(effectiveRef);
            }
        }

        ItemMessage created;
        if (launch?.SessionId is { Length: > 0 } sessionId && normalizedAgentId is not null)
        {
            created = await client.ResumeProjectSessionAsync(new ResumeProjectSessionRequest
            {
                ProjectId = remoteProjectId,
                AgentId = normalizedAgentId,
                SessionId = sessionId,
                WorkspaceId = workspaceId,
                BackendRef = hostBackendRef,
            }, ct).ConfigureAwait(false);
        }
        else
        {
            created = await client.CreateItemAsync(new CreateItemMessage
            {
                ProjectId = remoteProjectId,
                WorkspaceId = string.IsNullOrWhiteSpace(workspaceId) ? null : workspaceId.Trim(),
                Kind = normalizedAgentId is null ? ItemKinds.Terminal : ItemKinds.Agent,
                AgentId = normalizedAgentId,
                Title = string.IsNullOrWhiteSpace(title) ? null : title.Trim(),
                Model = launch?.Model,
                Effort = launch?.Effort,
                Permission = launch?.Permission,
                Prompt = launch?.Prompt,
                Surface = requestedSurface,
                BackendRef = hostBackendRef,
            }, ct).ConfigureAwait(false);
        }

        ProjectItem? mirrored = null;
        await RunOnUiAsync(() =>
        {
            if (_disposed)
            {
                return;
            }

            _applying = true;
            try
            {
                mirrored = project.Items.FirstOrDefault(i => string.Equals(i.Id, created.Id, StringComparison.Ordinal));
                if (mirrored is null)
                {
                    mirrored = CreateMirroredItem(hostId, created);
                    // In the background it has no tab; its row opens one.
                    mirrored.TabClosed = !activate;
                    _projects.AddItem(project, mirrored, activate);
                }
                else
                {
                    UpdateMirroredItem(mirrored, created, hostId);
                    if (activate) _projects.ActivateItem(mirrored.Id);
                }

                _customTitles[mirrored.Id] = mirrored.CustomTitle;
                _activityService?.ReportRemote(created.Id, MapRemoteActivity(created.Activity));
            }
            finally
            {
                _applying = false;
            }
        }, ct).ConfigureAwait(false);

        NotifyChanged();
        return mirrored;
    }

    /// <summary>
    /// Starts an agent session in <paramref name="workspace"/>, a worktree of a local project on another computer, and
    /// sends its first message. The returned item carries the host's id and is not in the project yet. When it is unknown
    /// whether the message arrived, <c>DeliveryError</c> says why and the session is kept; any earlier failure removes the
    /// session again and is thrown.
    /// </summary>
    public async Task<(ProjectItem Item, string? DeliveryError)> StartDeviceSessionAsync(
        ProjectWorkspace workspace,
        string agentId,
        AgentLaunchOptions launch,
        string? title,
        AwComposerSendPayload payload,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(launch);
        ArgumentNullException.ThrowIfNull(payload);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var device = workspace.Device ?? throw new InvalidOperationException("Not a workspace of another computer.");
        var client = await EnsureConnectedClientAsync(device.HostId, _clientRuntime.IsCloudHost(device.HostId), cancellationToken).ConfigureAwait(false)
            ?? throw new IOException(_clientRuntime.ErrorOf(device.HostId) ?? "Not connected to the host.");
        EnsureClientAttached(device.HostId, client);

        var created = await client.CreateItemAsync(new CreateItemMessage
        {
            ProjectId = device.RemoteProjectId,
            WorkspaceId = device.RemoteWorkspaceId,
            Kind = ItemKinds.Agent,
            AgentId = agentId,
            Title = string.IsNullOrWhiteSpace(title) ? null : title.Trim(),
            Model = launch.Model,
            Effort = launch.Effort,
            Permission = launch.Permission,
            Surface = ItemSurfaces.Gui,
            BackendRef = HostProviderSettingsHelper.NormalizeHostBackendRef(launch.BackendRef),
        }, cancellationToken).ConfigureAwait(false);

        string? deliveryError = null;
        try
        {
            var attachments = await UploadAttachmentsAsync(client, created.Id, payload, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // Not cancellable: from here on the agent may already be at work.
                await client.SendPromptAsync(created.Id, payload.Text.Trim(), attachments, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or TimeoutException)
            {
                deliveryError = e.Message;
            }
        }
        catch (Exception)
        {
            try
            {
                await client.RemoveItemAsync(created.Id, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or RemoteException or ObjectDisposedException)
            {
                // The caller removes the worktree, which takes the session with it.
            }

            throw;
        }

        return (new ProjectItem
        {
            Id = created.Id,
            Kind = ProjectItemKind.Agent,
            AgentId = agentId,
            Title = created.Title,
            Surface = AgentSurface.Gui,
            WorkspaceId = workspace.Id,
            WorkingDirectory = workspace.Path,
            Launch = new AgentLaunchOptions { Model = created.Model ?? launch.Model, Effort = created.Effort ?? launch.Effort, Permission = launch.Permission },
        }, deliveryError);
    }

    /// <summary>
    /// Creates an <see cref="ITerminalConnectionFactory"/> for a remote item that attaches to the live
    /// <see cref="RemoteHostClient"/> on each start and triggers background reconnect when the host is offline.
    /// </summary>
    public ITerminalConnectionFactory CreateRemoteTerminalFactory(Project project, ProjectItem item)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(item);

        var hostId = project.RemoteHost?.Trim() ?? string.Empty;
        return new HostTerminalFactory(this, hostId, item.Id);
    }

    /// <summary>
    /// Creates a live <see cref="AwRemoteAgentGuiTabView"/> tab content handle for an agent session hosted on
    /// <see cref="Project.RemoteHost"/> and attaches to the host's ACP conversation stream.
    /// </summary>
    public IAwTabContent CreateRemoteAgentTabContent(
        Project project,
        ProjectItem item,
        Action? onSwitchToHostDevice = null,
        Action<string>? onCopyMessageText = null,
        Action<string>? onLinkClicked = null,
        Action<AwRemoteAgentGuiTabState>? onFetchBackWorkspace = null,
        Action? onRemoveWorkspace = null,
        Action<AwAgentGuiTabState>? onPickAttachment = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(item);

        var hostId = ExecutionTargets.For(project, item).HostId?.Trim() ?? string.Empty;
        var peer = string.IsNullOrWhiteSpace(hostId) ? null : _clientRuntime.Hosts.Find(hostId);
        var isCloud = _clientRuntime.IsCloudHost(hostId);
        var requestedAgentId = string.IsNullOrWhiteSpace(item.AgentId) ? "claude" : item.AgentId.Trim();
        var definition = _agentCatalog?.Find(requestedAgentId);

        var remoteState = new AwRemoteAgentGuiTabState
        {
            IsCloudHost = isCloud,
            HostName = !string.IsNullOrWhiteSpace(peer?.Name) ? peer.Name : hostId,
            HostConnectionDetail = isCloud ? "Octopus Cloud" : "Paired Remote Host",
            LifecycleState = AwRemoteLifecycleState.Connecting,
        };

        var initialAgentId = definition?.Id ?? requestedAgentId;
        var initialAgentName = definition?.Name ?? item.DisplayTitle;
        remoteState.Session.AgentId = initialAgentId;
        remoteState.Session.AgentName = initialAgentName;
        remoteState.Session.AcpProtocolBadgeText = "ACP";
        remoteState.Session.WorkingDirectory = !string.IsNullOrWhiteSpace(item.WorkingDirectory)
            ? item.WorkingDirectory
            : project.Path;
        remoteState.Session.LocalPathActionsEnabled = false;
        remoteState.Session.Composer.AgentId = initialAgentId;
        remoteState.Session.Composer.AgentName = initialAgentName;
        remoteState.Session.Composer.EnginePicker.SelectedEngineId = initialAgentId;
        remoteState.Session.Composer.EnginePicker.IsLoadingModels = true;
        remoteState.Session.Composer.ShowEffortSelector = false;
        remoteState.Session.Composer.ShowFastToggle = false;
        remoteState.Session.Composer.ShowThinkingToggle = false;
        remoteState.Session.Composer.SetSelectedModel(string.Empty, initialAgentName, initialAgentId, suppressTransportSync: true);

        remoteState.Session.Composer.DevicePicker.ShowFixed(
            hostId, remoteState.HostName, isCloud ? Sidebar.AwDeviceKind.Cloud : Sidebar.AwDeviceKind.Remote);
        var workspace = ExecutionTargets.FindWorkspace(project, item.WorkspaceId);
        var isDeviceWorkspace = workspace?.IsOnOtherDevice() == true;
        if (workspace is not null && isDeviceWorkspace)
        {
            remoteState.HasDeviceWorkspace = true;
            remoteState.WorkspaceBranch = workspace.ShortBranchName;
            remoteState.WorkspaceBaseRef = workspace.InitialHead is { Length: > 8 } sha ? sha[..8] : workspace.InitialHead ?? string.Empty;
            if (workspace.FetchedLocalBranch is { Length: > 0 } fetchedBranch)
            {
                remoteState.WorkspaceSyncStatus = AppLangResources.Format(AppLangResourceKind.SessionDeviceFetchDone, fetchedBranch);
            }
        }

        var sessionKey = (hostId, item.Id);
        var sessionEntry = new RemoteAgentSessionEntry(hostId, item.Id, remoteState);
        sessionEntry.ComposerHandler = (_, e) => HandleRemoteComposerPropertyChanged(sessionEntry, e);
        remoteState.Session.Composer.PropertyChanged += sessionEntry.ComposerHandler;
        _remoteSessions[sessionKey] = sessionEntry;

        PopulateRemoteHostCatalogInPicker(sessionEntry);

        _ = AttachRemoteConversationAsync(sessionEntry, reconnect: false);

        AwRemoteAgentGuiTabView CreateRemoteView() => new()
        {
            State = remoteState,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
            OnSwitchToHostDevice = onSwitchToHostDevice,
            OnCopyMessageText = onCopyMessageText,
            OnLinkClicked = onLinkClicked,
            OnReconnect = () => { _ = AttachRemoteConversationAsync(sessionEntry, reconnect: true); },
            OnReload = () => { _ = AttachRemoteConversationAsync(sessionEntry, reconnect: false); },
            OnFetchBackWorkspace = isDeviceWorkspace && onFetchBackWorkspace is not null ? () => onFetchBackWorkspace(remoteState) : null,
            OnRemoveWorkspace = isDeviceWorkspace ? onRemoveWorkspace : null,
            OnSend = payload => { _ = SendRemotePromptAsync(sessionEntry, payload); },
            OnEnqueue = payload => { _ = SendRemotePromptAsync(sessionEntry, payload); },
            OnStop = () => { _ = CancelRemoteTurnAsync(hostId, item.Id); },
            OnClearQueue = () => { _ = ManageRemoteQueueAsync(sessionEntry, AcpQueueActions.Clear, promptId: null); },
            OnSendQueuedNow = promptId => { _ = ManageRemoteQueueAsync(sessionEntry, AcpQueueActions.SendNow, promptId); },
            OnRemoveQueuedItem = promptId => { _ = ManageRemoteQueueAsync(sessionEntry, AcpQueueActions.Remove, promptId); },
            OnMoveQueuedUp = promptId => { _ = ManageRemoteQueueAsync(sessionEntry, AcpQueueActions.MoveUp, promptId); },
            OnMoveQueuedDown = promptId => { _ = ManageRemoteQueueAsync(sessionEntry, AcpQueueActions.MoveDown, promptId); },
            OnRefreshModels = () => { _ = RefreshRemoteModelsAsync(sessionEntry); },
            OnEngineTabSelected = engineId => PreviewRemoteEngineInPicker(sessionEntry, engineId),
            OnSwitchAgent = (engineId, modelId) => { _ = SwitchRemoteAgentAsync(sessionEntry, engineId, modelId); },
            OnPickAttachment = onPickAttachment is null ? null : () => onPickAttachment(remoteState.Session),
        };

        var view = CreateRemoteView();
        return new AwTabContentHandle(
            item.Id,
            ProjectItemKind.Agent,
            view,
            hasRunningChild: () => Task.FromResult(remoteState.Session.IsBusy),
            onRelease: async () =>
            {
                if (sessionEntry.ComposerHandler is { } handler)
                {
                    remoteState.Session.Composer.PropertyChanged -= handler;
                    sessionEntry.ComposerHandler = null;
                }

                _remoteSessions.TryRemove(sessionKey, out _);
                _telemetry?.Remove(item.Id);
                if (!string.IsNullOrWhiteSpace(hostId) && GetConnectedClient(hostId) is { } activeClient)
                {
                    try
                    {
                        await activeClient.DetachConversationAsync(item.Id, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                    }
                }
            },
            viewFactory: CreateRemoteView,
            onHostVisibleChanged: visible => remoteState.Session.SetHostVisible(visible),
            onFocus: () => remoteState.Session.Composer.RequestFocus());
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _projects.Changed -= OnProjectsChanged;
        _clientRuntime.StateChanged -= OnHostStateChanged;
        try
        {
            _disposeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            _disposeCts.Dispose();
        }

        foreach (var attached in _attachedHosts.Values)
        {
            attached.Dispose();
        }

        _attachedHosts.Clear();
        _remoteSessions.Clear();
    }

    private RemoteHostClient? GetConnectedClient(string hostId) => _clientRuntime.ClientOf(hostId);

    private async Task<RemoteHostClient?> EnsureConnectedClientAsync(
        string hostId,
        bool isCloud,
        CancellationToken cancellationToken)
    {
        if (GetConnectedClient(hostId) is { } existing)
        {
            return existing;
        }

        return isCloud
            ? await _clientRuntime.ConnectCloudAsync(hostId, cancellationToken).ConfigureAwait(false)
            : await _clientRuntime.ConnectAsync(hostId).ConfigureAwait(false);
    }

    private void OnProjectsChanged(object? sender, ProjectChangedEventArgs e)
    {
        // An item that left the project still names its workspace, so a session in a local project's worktree on another
        // computer is found here too.
        if (_disposed || _applying || e.Project is not { } project
            || (e.Item is { } changed ? ExecutionTargets.For(project, changed).HostId : project.RemoteHost) is not { Length: > 0 } rawHostId)
        {
            return;
        }

        var hostId = rawHostId.Trim();
        switch (e.Kind)
        {
            case ProjectChangeKind.Items when e.Item is { } removed && IsRemoteSessionItem(removed) && !project.Items.Contains(removed):
                _customTitles.Remove(removed.Id);
                _ = ForwardToHostAsync(hostId, client => client.RemoveItemAsync(removed.Id, _disposeCts.Token));
                break;

            case ProjectChangeKind.ItemTitle when e.Item is { } renamed && IsRemoteSessionItem(renamed):
                var custom = string.IsNullOrWhiteSpace(renamed.CustomTitle) ? null : renamed.CustomTitle;
                if (_customTitles.TryGetValue(renamed.Id, out var sent) && string.Equals(sent, custom, StringComparison.Ordinal))
                {
                    break;
                }

                _customTitles[renamed.Id] = custom;
                _ = ForwardToHostAsync(hostId, client => client.RenameItemAsync(renamed.Id, custom, _disposeCts.Token));
                break;
        }
    }

    private async Task ForwardToHostAsync(string hostId, Func<RemoteHostClient, Task> action)
    {
        if (_disposed || string.IsNullOrWhiteSpace(hostId))
        {
            return;
        }

        try
        {
            var client = await EnsureConnectedClientAsync(
                hostId,
                isCloud: _clientRuntime.IsCloudHost(hostId),
                _disposeCts.Token).ConfigureAwait(false);
            if (client is null)
            {
                return;
            }

            await action(client).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    private static bool IsRemoteSessionItem(ProjectItem item) =>
        item.Kind is ProjectItemKind.Terminal or ProjectItemKind.Agent;

    private static ProjectItem CreateMirroredItem(string hostId, ItemMessage rm)
    {
        var kind = string.Equals(rm.Kind, ItemKinds.Agent, StringComparison.OrdinalIgnoreCase)
            ? ProjectItemKind.Agent
            : ProjectItemKind.Terminal;
        var surface = string.Equals(rm.Surface, ItemSurfaces.Gui, StringComparison.OrdinalIgnoreCase)
            ? AgentSurface.Gui
            : AgentSurface.Terminal;

        return new ProjectItem
        {
            Id = rm.Id,
            Kind = kind,
            Title = string.IsNullOrWhiteSpace(rm.Title) ? (rm.AgentId ?? rm.Id) : rm.Title,
            AgentId = rm.AgentId,
            Surface = kind == ProjectItemKind.Agent ? surface : null,
            WorkspaceId = rm.WorkspaceId,
            ParentItemId = rm.ParentItemId,
            Launch = kind == ProjectItemKind.Agent && !string.IsNullOrWhiteSpace(rm.Model)
                ? new AgentLaunchOptions { Model = rm.Model }
                : null,
            CollabOriginDevice = rm.OriginDevice,
            CollabOriginDeviceId = rm.OriginDeviceId,
            CollabOriginSession = rm.OriginSession,
            CollabOriginSessionId = rm.OriginSessionId,
            RemoteHostId = hostId,
        };
    }

    private static ProjectWorkspace CreateMirroredWorkspace(WorkspaceMessage ws) => new()
    {
        Id = ws.Id,
        Name = ws.Name,
        Branch = ws.Branch,
        Path = ws.Path,
        BaseRef = ws.BaseRef,
        IsDelegated = ws.IsDelegated,
        OriginDeviceId = ws.OriginDeviceId,
        OriginDeviceName = ws.OriginDevice,
        OriginSessionTitle = ws.OriginSession,
        SyncState = WorkspaceSyncStates.Parse(ws.SyncState),
        FetchedLocalBranch = ws.FetchedLocalBranch,
        OriginFetchedHeadSha = ws.OriginFetchedHeadSha,
        CreatedAt = ws.CreatedAt ?? DateTimeOffset.UtcNow,
        Task = string.IsNullOrWhiteSpace(ws.TaskKind) && string.IsNullOrWhiteSpace(ws.TaskTitle) && string.IsNullOrWhiteSpace(ws.TaskUrl)
            ? null
            : new WorkspaceTaskLink
            {
                Kind = ws.TaskKind switch
                {
                    "issue" => WorkspaceTaskKind.GitHubIssue,
                    "pr" => WorkspaceTaskKind.GitHubPr,
                    "url" => WorkspaceTaskKind.Url,
                    _ => WorkspaceTaskKind.Note,
                },
                Key = ws.TaskKey ?? "",
                Title = ws.TaskTitle ?? "",
                Url = ws.TaskUrl,
            },
    };

    private static bool UpdateMirroredItem(ProjectItem existing, ItemMessage rm, string hostId)
    {
        var changed = false;
        var nextTitle = string.IsNullOrWhiteSpace(rm.Title) ? (rm.AgentId ?? rm.Id) : rm.Title;
        if (!string.Equals(existing.Title, nextTitle, StringComparison.Ordinal))
        {
            existing.Title = nextTitle;
            changed = true;
        }

        if (!string.Equals(existing.AgentId, rm.AgentId, StringComparison.Ordinal))
        {
            existing.AgentId = rm.AgentId;
            changed = true;
        }

        if (existing.Kind == ProjectItemKind.Agent)
        {
            var nextSurface = string.Equals(rm.Surface, ItemSurfaces.Gui, StringComparison.OrdinalIgnoreCase)
                ? AgentSurface.Gui
                : AgentSurface.Terminal;
            if (existing.Surface != nextSurface)
            {
                existing.Surface = nextSurface;
                changed = true;
            }
        }

        if (!string.Equals(existing.WorkspaceId, rm.WorkspaceId, StringComparison.Ordinal))
        {
            existing.WorkspaceId = rm.WorkspaceId;
            changed = true;
        }

        if (!string.Equals(existing.ParentItemId, rm.ParentItemId, StringComparison.Ordinal))
        {
            existing.ParentItemId = rm.ParentItemId;
            changed = true;
        }

        // A host that does not send the model or the origin keeps what is already known here.
        if (existing.Kind == ProjectItemKind.Agent
            && !string.IsNullOrWhiteSpace(rm.Model)
            && !string.Equals(existing.Launch?.Model, rm.Model, StringComparison.Ordinal))
        {
            existing.Launch ??= new AgentLaunchOptions();
            existing.Launch.Model = rm.Model;
            changed = true;
        }

        if (rm.OriginDevice is not null
            && (!string.Equals(existing.CollabOriginDevice, rm.OriginDevice, StringComparison.Ordinal)
                || !string.Equals(existing.CollabOriginDeviceId, rm.OriginDeviceId, StringComparison.Ordinal)
                || !string.Equals(existing.CollabOriginSession, rm.OriginSession, StringComparison.Ordinal)
                || !string.Equals(existing.CollabOriginSessionId, rm.OriginSessionId, StringComparison.Ordinal)))
        {
            existing.CollabOriginDevice = rm.OriginDevice;
            existing.CollabOriginDeviceId = rm.OriginDeviceId;
            existing.CollabOriginSession = rm.OriginSession;
            existing.CollabOriginSessionId = rm.OriginSessionId;
            changed = true;
        }

        if (!string.Equals(existing.RemoteHostId, hostId, StringComparison.Ordinal))
        {
            existing.RemoteHostId = hostId;
            changed = true;
        }

        return changed;
    }

    private void EnsureClientAttached(string hostId, RemoteHostClient client)
    {
        if (_attachedHosts.TryGetValue(hostId, out var existing))
        {
            if (ReferenceEquals(existing.Client, client))
            {
                return;
            }

            if (_attachedHosts.TryRemove(hostId, out var stale))
            {
                stale.Dispose();
            }
        }

        IDisposable? watchAttachment = null;
        if (_fileWatchBridge is not null)
        {
            try
            {
                watchAttachment = _fileWatchBridge.AttachClient(client, hostId);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        Action workspaceChangedHandler = () =>
        {
            if (!_disposed)
            {
                _ = Task.Run(() => ImportHostProjectsAsync(hostId, _disposeCts.Token), CancellationToken.None);
            }
        };

        Action<AcpUpdateMessage> acpUpdatedHandler = update =>
        {
            if (_disposed || update is null || string.IsNullOrWhiteSpace(update.ItemId))
            {
                return;
            }

            if (_remoteSessions.TryGetValue((hostId, update.ItemId), out var entry))
            {
                RunOnUi(() => ApplyAcpUpdate(entry, update));
            }
        };

        Action<ItemMessage> itemChangedHandler = item =>
        {
            if (_disposed || item is null || string.IsNullOrWhiteSpace(item.Id))
            {
                return;
            }

            RunOnUi(() => ApplyRemoteItemChanged(hostId, item));
        };

        Action agentCatalogChangedHandler = () =>
        {
            if (!_disposed)
            {
                _ = Task.Run(() => RefreshHostCatalogForOpenSessionsAsync(hostId, rescan: false), CancellationToken.None);
            }
        };

        client.WorkspaceChanged += workspaceChangedHandler;
        client.AcpUpdated += acpUpdatedHandler;
        client.ItemChanged += itemChangedHandler;
        client.AgentCatalogChanged += agentCatalogChangedHandler;

        var attached = new AttachedHostClient(
            client,
            watchAttachment,
            workspaceChangedHandler,
            acpUpdatedHandler,
            itemChangedHandler,
            agentCatalogChangedHandler);
        if (!_attachedHosts.TryAdd(hostId, attached))
        {
            attached.Dispose();
        }
    }

    private void ApplyRemoteItemChanged(string hostId, ItemMessage item)
    {
        if (_disposed)
        {
            return;
        }

        _activityService?.ReportRemote(item.Id, MapRemoteActivity(item.Activity));
        if (FindClaimingProject(hostId, item.WorkspaceId) is { } claiming)
        {
            UpdateClaimedItem(claiming, item);
            return;
        }

        var mirrorProject = _projects.Projects.FirstOrDefault(p =>
            string.Equals(p.RemoteHost, hostId, StringComparison.Ordinal)
            && string.Equals(p.RemoteId, item.ProjectId, StringComparison.Ordinal));
        if (mirrorProject is null)
        {
            return;
        }

        var existing = mirrorProject.Items.FirstOrDefault(i => string.Equals(i.Id, item.Id, StringComparison.Ordinal));
        if (existing is null)
        {
            return;
        }

        _applying = true;
        try
        {
            if (UpdateMirroredItem(existing, item, hostId))
            {
                _projects.NotifyRemoteItemMetadataChanged(mirrorProject, existing);
                NotifyChanged();
            }
        }
        finally
        {
            _applying = false;
        }
    }

    private async Task<RemoteHostSyncResult> ImportHostProjectsCoreAsync(
        string hostId,
        RemoteHostClient client,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<ProjectMessage> remoteProjects;
        IReadOnlyList<ProjectGroupMessage>? remoteGroups = null;

        try
        {
            var payload = await client.ListProjectsWithGroupsAsync(cancellationToken).ConfigureAwait(false);
            remoteProjects = payload.Projects ?? [];
            remoteGroups = payload.Groups;
        }
        catch (Exception)
        {
            remoteProjects = await client.ListProjectsAsync(cancellationToken).ConfigureAwait(false);
        }

        var projectSnapshots = new List<RemoteProjectSnapshot>(remoteProjects.Count);
        foreach (var rp in remoteProjects)
        {
            if (string.IsNullOrWhiteSpace(rp.Id))
            {
                continue;
            }

            var workspaces = rp.Workspaces?
                // A worktree that host has on yet another computer is only meant for the phone app.
                .Where(ws => string.IsNullOrWhiteSpace(ws.DeviceHostId) && FindClaimingProject(hostId, ws.Id) is null)
                .Select(CreateMirroredWorkspace)
                .ToList();

            var sortMode = string.Equals(rp.ItemSortMode, "manual", StringComparison.OrdinalIgnoreCase)
                ? ProjectItemSortMode.Manual
                : ProjectItemSortMode.Auto;

            projectSnapshots.Add(new RemoteProjectSnapshot(
                RemoteId: rp.Id,
                Path: rp.Path,
                Name: string.IsNullOrWhiteSpace(rp.Name) ? ExtractRemoteName(rp.Path) : rp.Name,
                Color: rp.Color,
                Icon: rp.Icon,
                RemoteImage: rp.Image,
                CachedImage: null,
                RemoteGroupId: rp.GroupId,
                Workspaces: workspaces,
                ItemSortMode: sortMode,
                PinnedItemIds: rp.PinnedItemIds,
                ManualItemOrder: rp.ManualItemOrder));
        }

        IReadOnlyList<RemoteProjectGroupSnapshot>? groupSnapshots = remoteGroups?
            .Where(static g => !string.IsNullOrWhiteSpace(g.Id))
            .Select(static g => new RemoteProjectGroupSnapshot(g.Id, g.Name, g.Color, g.MergeWorkspaces))
            .ToList();

        var syncResult = new RemoteHostSyncResult(0, 0, 0, new Dictionary<string, Project>(StringComparer.Ordinal));
        await RunOnUiAsync(() =>
        {
            if (!_disposed)
            {
                _applying = true;
                try
                {
                    syncResult = _projects.SyncRemoteHost(hostId, projectSnapshots, groupSnapshots);
                }
                finally
                {
                    _applying = false;
                }
            }
        }, cancellationToken).ConfigureAwait(false);

        foreach (var (remoteProjectId, localMirror) in syncResult.ProjectsByRemoteId)
        {
            if (_disposed)
            {
                break;
            }

            try
            {
                var remoteItems = await client.ListItemsAsync(remoteProjectId, cancellationToken).ConfigureAwait(false);
                await RunOnUiAsync(() =>
                {
                    if (_disposed)
                    {
                        return;
                    }

                    SyncMirroredItems(hostId, localMirror, remoteItems);
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        return syncResult;
    }

    /// <summary>The project of this computer that has the host's workspace as one of its own, or null.</summary>
    private Project? FindClaimingProject(string hostId, string? remoteWorkspaceId) => string.IsNullOrWhiteSpace(remoteWorkspaceId)
        ? null
        : _projects.Projects.FirstOrDefault(p =>
            ProjectLocation.IsOnThisComputer(p) && ExecutionTargets.FindDeviceWorkspace(p, hostId, remoteWorkspaceId) is not null);

    private void UpdateClaimedItem(Project project, ItemMessage rm)
    {
        var item = project.Items.FirstOrDefault(i => string.Equals(i.Id, rm.Id, StringComparison.Ordinal));
        if (item is null || string.IsNullOrWhiteSpace(rm.Title) || string.Equals(item.Title, rm.Title, StringComparison.Ordinal))
        {
            return;
        }

        item.Title = rm.Title;
        _projects.NotifyRemoteItemMetadataChanged(project, item);
        NotifyChanged();
    }

    private void SyncMirroredItems(string hostId, Project mirrorProject, IReadOnlyList<ItemMessage> remoteItems)
    {
        _applying = true;
        try
        {
            var existingById = mirrorProject.Items
                .ToDictionary(static i => i.Id, StringComparer.Ordinal);
            var remoteOrder = new List<string>(remoteItems.Count);
            var knownIds = new HashSet<string>(StringComparer.Ordinal);

            foreach (var rm in remoteItems)
            {
                if (string.IsNullOrWhiteSpace(rm.Id))
                {
                    continue;
                }

                if (FindClaimingProject(hostId, rm.WorkspaceId) is { } claiming)
                {
                    // Already listed under the local project that delegated it; a second row would share its id.
                    UpdateClaimedItem(claiming, rm);
                    _activityService?.ReportRemote(rm.Id, MapRemoteActivity(rm.Activity));
                    continue;
                }

                remoteOrder.Add(rm.Id);
                knownIds.Add(rm.Id);

                if (!existingById.TryGetValue(rm.Id, out var existing))
                {
                    var item = CreateMirroredItem(hostId, rm);
                    _projects.AddItem(mirrorProject, item, activate: false);
                    _customTitles[item.Id] = item.CustomTitle;
                }
                else if (UpdateMirroredItem(existing, rm, hostId))
                {
                    _projects.NotifyRemoteItemMetadataChanged(mirrorProject, existing);
                }

                _activityService?.ReportRemote(rm.Id, MapRemoteActivity(rm.Activity));
            }

            // Remove stale session items (e.g. closed on the host or legacy client-only IDs) that no longer exist remotely.
            var staleIds = mirrorProject.Items
                .Where(i => IsRemoteSessionItem(i) && !knownIds.Contains(i.Id))
                .Select(static i => i.Id)
                .ToList();
            foreach (var staleId in staleIds)
            {
                _customTitles.Remove(staleId);
                _projects.RemoveItem(staleId);
            }

            _projects.ReconcileRemoteItemOrder(mirrorProject, remoteOrder);
            _projects.ReconcileRememberedRemoteState(mirrorProject, knownIds);
        }
        finally
        {
            _applying = false;
        }
    }

    private async Task AttachRemoteConversationAsync(
        RemoteAgentSessionEntry sessionEntry,
        bool reconnect)
    {
        var hostId = sessionEntry.HostId;
        var itemId = sessionEntry.ItemId;
        var remoteState = sessionEntry.State;
        if (_disposed || string.IsNullOrWhiteSpace(hostId) || string.IsNullOrWhiteSpace(itemId))
        {
            return;
        }

        RunOnUi(() =>
        {
            remoteState.LifecycleState = AwRemoteLifecycleState.Connecting;
            remoteState.ErrorBanner = null;
            remoteState.Session.ErrorBanner = null;
            if (!sessionEntry.HasLiveModels)
            {
                remoteState.Session.Composer.EnginePicker.IsLoadingModels = true;
            }
        });

        Interlocked.Increment(ref sessionEntry.Attaching);
        var attached = false;
        try
        {
            var ct = _disposeCts.Token;
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    var client = await EnsureConnectedClientAsync(
                        hostId,
                        isCloud: _clientRuntime.IsCloudHost(hostId),
                        ct).ConfigureAwait(false) ?? throw new IOException("Not connected to the host.");

                    EnsureClientAttached(hostId, client);
                    if (_clientRuntime.AgentsOf(hostId).Count == 0)
                    {
                        _ = Task.Run(() => RefreshHostCatalogForOpenSessionsAsync(hostId, rescan: false), CancellationToken.None);
                    }

                    var snapshot = await client.AttachConversationAsync(itemId, tunnelProvider: null, reconnect, ct).ConfigureAwait(false);
                    sessionEntry.AttachedClient = client;
                    attached = true;

                    RunOnUi(() =>
                    {
                        if (_disposed)
                        {
                            return;
                        }

                        ApplyAcpSnapshot(sessionEntry, snapshot);
                    });
                    return;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    // The host is often just not reachable yet (the app was opened a moment ago, a cloud machine is waking,
                    // the relay is still signing in): wait and try again instead of asking the user to click Reconnect.
                    if (!_disposed && attempt < AttachRetryDelays.Length
                        && ex is IOException or Octopus.Remote.Security.HandshakeException or ObjectDisposedException)
                    {
                        try
                        {
                            await Task.Delay(AttachRetryDelays[attempt], ct).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            return;
                        }

                        continue;
                    }

                    RunOnUi(() =>
                    {
                        if (_disposed)
                        {
                            return;
                        }

                        sessionEntry.Resyncing = false;
                        remoteState.LifecycleState = AwRemoteLifecycleState.Offline;
                        remoteState.Session.Composer.EnginePicker.IsLoadingModels = false;
                        remoteState.ErrorBanner = ex.Message;
                        remoteState.Session.ErrorBanner = ex.Message;
                    });
                    return;
                }
            }
        }
        finally
        {
            var remaining = Interlocked.Decrement(ref sessionEntry.Attaching);
            if (!_disposed && remaining == 0)
            {
                if (!attached)
                {
                    RunOnUi(() =>
                    {
                        if (!_disposed)
                        {
                            sessionEntry.Resyncing = false;
                        }
                    });
                }

                if (attached)
                {
                    ScheduleFlushPendingPrompts(sessionEntry);
                }
                else if (!IsSessionReconnecting(sessionEntry))
                {
                    RestorePendingPromptsToComposer(sessionEntry);
                }
            }
        }
    }

    /// <summary>
    /// A host connected (or connected again after a drop): every open conversation of it that is offline, or that was
    /// attached to the connection that is gone, attaches to the live one without the user pressing Reconnect.
    /// When the host disconnects or enters background retry, reflect that state immediately so sends queue or restore.
    /// </summary>
    private void OnHostStateChanged(string hostId)
    {
        if (_disposed)
        {
            return;
        }

        if (_clientRuntime.ClientOf(hostId) is not { } client)
        {
            var hostState = _clientRuntime.StateOf(hostId);
            foreach (var entry in _remoteSessions.Values)
            {
                if (!string.Equals(entry.HostId, hostId, StringComparison.Ordinal))
                {
                    continue;
                }

                entry.AttachedClient = null;
                var nextLifecycle = hostState == RemoteHostState.Connecting
                    ? AwRemoteLifecycleState.Connecting
                    : AwRemoteLifecycleState.Offline;
                RunOnUi(() =>
                {
                    if (!_disposed && entry.State.LifecycleState != AwRemoteLifecycleState.Hibernated)
                    {
                        entry.State.LifecycleState = nextLifecycle;
                    }
                });

                if (hostState == RemoteHostState.Disconnected && Volatile.Read(ref entry.Attaching) == 0)
                {
                    RestorePendingPromptsToComposer(entry);
                }
            }

            return;
        }

        foreach (var entry in _remoteSessions.Values)
        {
            if (!string.Equals(entry.HostId, hostId, StringComparison.Ordinal)
                || ReferenceEquals(entry.AttachedClient, client)
                || Volatile.Read(ref entry.Attaching) > 0)
            {
                continue;
            }

            _ = AttachRemoteConversationAsync(entry, reconnect: false);
        }
    }

    private async Task RefreshRemoteModelsAsync(RemoteAgentSessionEntry sessionEntry)
    {
        if (_disposed)
        {
            return;
        }

        RunOnUi(() => sessionEntry.State.Session.Composer.EnginePicker.IsRefreshing = true);
        try
        {
            await RefreshHostCatalogForOpenSessionsAsync(sessionEntry.HostId, rescan: true).ConfigureAwait(false);
            await AttachRemoteConversationAsync(sessionEntry, reconnect: false).ConfigureAwait(false);
        }
        finally
        {
            RunOnUi(() =>
            {
                if (!_disposed)
                {
                    sessionEntry.State.Session.Composer.EnginePicker.IsRefreshing = false;
                }
            });
        }
    }

    private async Task RefreshHostCatalogForOpenSessionsAsync(string hostId, bool rescan)
    {
        if (_disposed || string.IsNullOrWhiteSpace(hostId))
        {
            return;
        }

        try
        {
            var agents = await _clientRuntime.RefreshAgentsAsync(hostId, rescan, cancellationToken: _disposeCts.Token).ConfigureAwait(false);
            if (_disposed || agents.Count == 0)
            {
                return;
            }

            RunOnUi(() =>
            {
                if (_disposed)
                {
                    return;
                }

                foreach (var entry in _remoteSessions.Values)
                {
                    if (string.Equals(entry.HostId, hostId, StringComparison.Ordinal))
                    {
                        PopulateRemoteHostCatalogInPicker(entry, agents);
                    }
                }
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
        }
    }

    private void PopulateRemoteHostCatalogInPicker(
        RemoteAgentSessionEntry sessionEntry,
        IReadOnlyList<AgentMessage>? explicitAgents = null)
    {
        var agents = explicitAgents ?? _clientRuntime.AgentsOf(sessionEntry.HostId);
        var session = sessionEntry.State.Session;
        var picker = session.Composer.EnginePicker;
        var activeAgentId = session.AgentId;
        var activeAgentName = session.AgentName;

        var acpAgents = agents
            .Where(static a => !string.IsNullOrWhiteSpace(a.Id) && a.SupportsAcp)
            .ToList();

        picker.Engines.Clear();
        var seenEngineIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var agent in acpAgents)
        {
            if (!seenEngineIds.Add(agent.Id))
            {
                continue;
            }

            var isRunning = string.Equals(agent.Id, activeAgentId, StringComparison.OrdinalIgnoreCase);
            picker.Engines.Add(new AwEngineTabItem(
                Id: agent.Id,
                Name: string.IsNullOrWhiteSpace(agent.Name) ? agent.Id : agent.Name,
                AgentId: agent.Id,
                IsRunning: isRunning));
        }

        if (!string.IsNullOrWhiteSpace(activeAgentId) && seenEngineIds.Add(activeAgentId))
        {
            picker.Engines.Insert(0, new AwEngineTabItem(
                Id: activeAgentId,
                Name: string.IsNullOrWhiteSpace(activeAgentName) ? activeAgentId : activeAgentName,
                AgentId: activeAgentId,
                IsRunning: true));
        }

        if (string.IsNullOrWhiteSpace(picker.SelectedEngineId) && !string.IsNullOrWhiteSpace(activeAgentId))
        {
            picker.SelectedEngineId = activeAgentId;
        }

        // Populate catalog models for non-active agents, and as fallback for the active agent before live ACP models arrive.
        foreach (var agent in acpAgents)
        {
            var isActive = string.Equals(agent.Id, activeAgentId, StringComparison.OrdinalIgnoreCase);
            if (isActive && sessionEntry.HasLiveModels)
            {
                continue;
            }

            if (agent.Models.Count == 0)
            {
                continue;
            }

            var currentId = isActive
                ? (!string.IsNullOrWhiteSpace(session.Composer.SelectedModelId) ? session.Composer.SelectedModelId : agent.DefaultModel)
                : agent.DefaultModel;
            ReplaceEngineModels(
                sessionEntry,
                agent.Id,
                agent.Models.Select(static m => (
                    m.Id,
                    string.IsNullOrWhiteSpace(m.Label) ? m.Id : m.Label,
                    (string?)null,
                    (string?)null)),
                currentId,
                updateComposerSelection: isActive);
        }
    }

    private void PreviewRemoteEngineInPicker(RemoteAgentSessionEntry sessionEntry, string engineId)
    {
        if (string.IsNullOrWhiteSpace(engineId))
        {
            return;
        }

        var session = sessionEntry.State.Session;
        var picker = session.Composer.EnginePicker;
        picker.SelectedEngineId = engineId;

        var isSameAsRunning = string.Equals(engineId, session.AgentId, StringComparison.OrdinalIgnoreCase);
        var engineName = picker.Engines.FirstOrDefault(e => string.Equals(e.Id, engineId, StringComparison.OrdinalIgnoreCase))?.Name
            ?? _agentCatalog?.Find(engineId)?.Name
            ?? engineId;
        picker.ShowPreviewHeader = !isSameAsRunning;
        picker.PreviewAgentName = isSameAsRunning ? string.Empty : engineName;
        picker.ShowCarryContext = !isSameAsRunning;
    }

    private async Task SwitchRemoteAgentAsync(RemoteAgentSessionEntry sessionEntry, string targetAgentId, string? targetModelId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(targetAgentId))
        {
            return;
        }

        try
        {
            var ct = _disposeCts.Token;
            var client = await EnsureConnectedClientAsync(
                sessionEntry.HostId,
                isCloud: _clientRuntime.IsCloudHost(sessionEntry.HostId),
                ct).ConfigureAwait(false);
            if (client is null)
            {
                return;
            }

            var carryContext = sessionEntry.State.Session.Composer.EnginePicker.CarryContextOnSwitch;
            await client.SwitchConversationAgentAsync(
                sessionEntry.ItemId,
                targetAgentId,
                carryContext: carryContext,
                action: AcpSwitchAgentActions.Switch,
                cancellationToken: ct,
                targetModelId: string.IsNullOrWhiteSpace(targetModelId) ? null : targetModelId).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            RunOnUi(() =>
            {
                if (!_disposed)
                {
                    sessionEntry.State.ErrorBanner = ex.Message;
                    sessionEntry.State.Session.ErrorBanner = ex.Message;
                }
            });
        }
    }

    private void HandleRemoteComposerPropertyChanged(RemoteAgentSessionEntry sessionEntry, PropertyChangedEventArgs e)
    {
        if (_disposed || sessionEntry.SyncingComposer)
        {
            return;
        }

        var composer = sessionEntry.State.Session.Composer;
        if (composer.IsSuppressingModelTransportSync)
        {
            return;
        }

        switch (e.PropertyName)
        {
            case nameof(AwComposerState.SelectedModelId) when !string.IsNullOrWhiteSpace(composer.SelectedModelId):
                _ = SendRemoteOptionAsync(sessionEntry, AcpOptionKinds.Model, composer.SelectedModelId);
                break;

            case nameof(AwComposerState.SelectedPermissionId) when !string.IsNullOrWhiteSpace(composer.SelectedPermissionId):
                _ = SendRemoteOptionAsync(sessionEntry, AcpOptionKinds.Permission, MapToCorePermission(composer.SelectedPermissionId));
                break;

            case nameof(AwComposerState.SelectedModeId) when !string.IsNullOrWhiteSpace(composer.SelectedModeId):
                _ = SendRemoteOptionAsync(sessionEntry, AcpOptionKinds.Mode, composer.SelectedModeId);
                break;

            case nameof(AwComposerState.SelectedEffortIndex):
                if (composer.SelectedEffortIndex >= 0 && composer.SelectedEffortIndex < sessionEntry.EffortOptionIds.Count)
                {
                    _ = SendRemoteOptionAsync(sessionEntry, AcpOptionKinds.Effort, sessionEntry.EffortOptionIds[composer.SelectedEffortIndex]);
                }

                break;

            case nameof(AwComposerState.FastMode):
                _ = SendRemoteOptionAsync(sessionEntry, AcpOptionKinds.Fast, composer.FastMode ? "true" : "false");
                break;

            case nameof(AwComposerState.ThinkingEnabled):
                _ = SendRemoteOptionAsync(sessionEntry, AcpOptionKinds.Thinking, composer.ThinkingEnabled ? "true" : "false");
                break;
        }
    }

    private async Task SendRemoteOptionAsync(
        RemoteAgentSessionEntry sessionEntry,
        string kind,
        string value,
        string? configId = null)
    {
        if (_disposed || string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        try
        {
            var ct = _disposeCts.Token;
            var client = await EnsureConnectedClientAsync(
                sessionEntry.HostId,
                isCloud: _clientRuntime.IsCloudHost(sessionEntry.HostId),
                ct).ConfigureAwait(false);
            if (client is null)
            {
                return;
            }

            await client.SetConversationOptionAsync(sessionEntry.ItemId, kind, value, configId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
        }
    }

    private async Task SendRemotePromptAsync(
        RemoteAgentSessionEntry sessionEntry,
        AwComposerSendPayload payload)
    {
        if (_disposed || payload is null || (string.IsNullOrWhiteSpace(payload.Text) && payload.Attachments.Count == 0))
        {
            return;
        }

        if (IsSessionReconnecting(sessionEntry) || HasPendingPrompts(sessionEntry))
        {
            EnqueuePendingPrompt(sessionEntry, payload, insertAtFront: false);
            if (!IsSessionReconnecting(sessionEntry))
            {
                ScheduleFlushPendingPrompts(sessionEntry);
            }

            return;
        }

        await DispatchRemotePromptAsync(sessionEntry, payload, queueIfReconnecting: false).ConfigureAwait(false);
    }

    private enum RemotePromptDispatchOutcome
    {
        Sent,
        QueuedForReconnect,
        FailedBeforeSend,
        FailedDuringSend,
        Disposed,
    }

    private async Task<RemotePromptDispatchOutcome> DispatchRemotePromptAsync(
        RemoteAgentSessionEntry sessionEntry,
        AwComposerSendPayload payload,
        bool queueIfReconnecting,
        bool insertQueuedAtFront = false,
        string? existingPendingId = null)
    {
        var hostId = sessionEntry.HostId;
        var itemId = sessionEntry.ItemId;
        var remoteState = sessionEntry.State;
        var ct = _disposeCts.Token;

        RunOnUi(() =>
        {
            if (!_disposed)
            {
                remoteState.ErrorBanner = null;
                remoteState.Session.ErrorBanner = null;
            }
        });

        RemoteHostClient? client;
        try
        {
            client = GetConnectedClient(hostId);
            if (client is null || client.Completion.IsCompleted)
            {
                client = await EnsureConnectedClientAsync(
                    hostId,
                    isCloud: _clientRuntime.IsCloudHost(hostId),
                    ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_disposed)
        {
            return RemotePromptDispatchOutcome.Disposed;
        }
        catch (Exception ex)
        {
            if (queueIfReconnecting && Volatile.Read(ref sessionEntry.Attaching) > 0)
            {
                EnqueuePendingPrompt(sessionEntry, payload, insertQueuedAtFront, existingPendingId);
                return RemotePromptDispatchOutcome.QueuedForReconnect;
            }

            ReportPromptFailureAndRestore(remoteState, payload, ex.Message, markOffline: true);
            return RemotePromptDispatchOutcome.FailedBeforeSend;
        }

        if (client is null || client.Completion.IsCompleted)
        {
            if (queueIfReconnecting && Volatile.Read(ref sessionEntry.Attaching) > 0)
            {
                EnqueuePendingPrompt(sessionEntry, payload, insertQueuedAtFront, existingPendingId);
                return RemotePromptDispatchOutcome.QueuedForReconnect;
            }

            var message = _clientRuntime.ErrorOf(hostId) ?? AppLangResources.Get(AppLangResourceKind.AgentGuiRemoteNotConnected);
            ReportPromptFailureAndRestore(remoteState, payload, message, markOffline: true);
            return RemotePromptDispatchOutcome.FailedBeforeSend;
        }

        EnsureClientAttached(hostId, client);

        List<string> attachmentPaths;
        try
        {
            // The files are on this computer: the host only finds them once they were sent to it.
            attachmentPaths = await UploadAttachmentsAsync(client, itemId, payload, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_disposed)
        {
            return RemotePromptDispatchOutcome.Disposed;
        }
        catch (Exception ex)
        {
            // Upload failed before acp/prompt was sent: safe to queue if a reconnect attach is already underway.
            if (queueIfReconnecting
                && client.Completion.IsCompleted
                && Volatile.Read(ref sessionEntry.Attaching) > 0
                && ex is IOException or ObjectDisposedException or TimeoutException)
            {
                EnqueuePendingPrompt(sessionEntry, payload, insertQueuedAtFront, existingPendingId);
                return RemotePromptDispatchOutcome.QueuedForReconnect;
            }

            ReportPromptFailureAndRestore(remoteState, payload, ex.Message, markOffline: client.Completion.IsCompleted);
            return RemotePromptDispatchOutcome.FailedBeforeSend;
        }

        if (client.Completion.IsCompleted)
        {
            if (queueIfReconnecting && Volatile.Read(ref sessionEntry.Attaching) > 0)
            {
                EnqueuePendingPrompt(sessionEntry, payload, insertQueuedAtFront, existingPendingId);
                return RemotePromptDispatchOutcome.QueuedForReconnect;
            }

            var message = _clientRuntime.ErrorOf(hostId) ?? AppLangResources.Get(AppLangResourceKind.AgentGuiRemoteNotConnected);
            ReportPromptFailureAndRestore(remoteState, payload, message, markOffline: true);
            return RemotePromptDispatchOutcome.FailedBeforeSend;
        }

        try
        {
            var mentions = BuildRemoteMentions(client, payload);
            await client.SendPromptAsync(
                itemId,
                payload.Text,
                attachmentPaths.Count > 0 ? attachmentPaths : null,
                mentions,
                immediate: false,
                ct).ConfigureAwait(false);
            return RemotePromptDispatchOutcome.Sent;
        }
        catch (OperationCanceledException) when (_disposed)
        {
            return RemotePromptDispatchOutcome.Disposed;
        }
        catch (Exception ex)
        {
            // Transport broke or host rejected after SendPromptAsync was invoked: never auto-resend (would risk
            // double-sending if the host accepted before the drop), but restore the draft to the composer (#517).
            var message = ex is OperationCanceledException
                ? AppLangResources.Get(AppLangResourceKind.AgentGuiRemoteNotConnected)
                : ex.Message;
            ReportPromptFailureAndRestore(
                remoteState,
                payload,
                message,
                markOffline: ex is not RemoteException && client.Completion.IsCompleted);
            return RemotePromptDispatchOutcome.FailedDuringSend;
        }
    }

    private static List<AcpMentionMessage>? BuildRemoteMentions(RemoteHostClient client, AwComposerSendPayload payload)
    {
        if (!client.SupportsAcpMentions || payload.Mentions is not { Count: > 0 } mentions)
        {
            return null;
        }

        var text = payload.Text ?? string.Empty;
        var active = mentions
            .Where(m => !string.IsNullOrWhiteSpace(m.DisplayLabel) && text.Contains(m.DisplayLabel, StringComparison.Ordinal))
            .Select(static m => new AcpMentionMessage
            {
                Kind = m.Kind,
                TargetId = m.TargetId,
                Text = m.DisplayLabel,
                AgentId = m.AgentId,
            })
            .ToList();
        return active.Count > 0 ? active : null;
    }

    private bool IsSessionReconnecting(RemoteAgentSessionEntry sessionEntry)
    {
        if (Volatile.Read(ref sessionEntry.Attaching) > 0)
        {
            return true;
        }

        var client = GetConnectedClient(sessionEntry.HostId);
        if (client is null || client.Completion.IsCompleted)
        {
            if (_clientRuntime.StateOf(sessionEntry.HostId) == RemoteHostState.Connecting)
            {
                return true;
            }

            if (sessionEntry.State.LifecycleState == AwRemoteLifecycleState.Connecting)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasPendingPrompts(RemoteAgentSessionEntry sessionEntry)
    {
        lock (sessionEntry.PendingPromptsGate)
        {
            return sessionEntry.PendingPrompts.Count > 0;
        }
    }

    private static bool IsLocalPendingPromptId(string? promptId) =>
        !string.IsNullOrWhiteSpace(promptId)
        && promptId.StartsWith(RemoteAgentSessionEntry.LocalPendingPrefix, StringComparison.Ordinal);

    private void EnqueuePendingPrompt(
        RemoteAgentSessionEntry sessionEntry,
        AwComposerSendPayload payload,
        bool insertAtFront,
        string? existingId = null)
    {
        var id = existingId ?? (RemoteAgentSessionEntry.LocalPendingPrefix + Guid.NewGuid().ToString("N")[..8]);
        var pending = new PendingRemotePrompt(id, payload);
        lock (sessionEntry.PendingPromptsGate)
        {
            if (insertAtFront)
            {
                sessionEntry.PendingPrompts.Insert(0, pending);
            }
            else
            {
                sessionEntry.PendingPrompts.Add(pending);
            }
        }

        RunOnUi(() =>
        {
            if (!_disposed)
            {
                SyncLocalPendingPromptsToQueueUi(sessionEntry);
            }
        });
    }

    private void ScheduleFlushPendingPrompts(RemoteAgentSessionEntry sessionEntry)
    {
        if (_disposed || !HasPendingPrompts(sessionEntry))
        {
            return;
        }

        if (Interlocked.CompareExchange(ref sessionEntry.FlushingPendingPrompts, 1, 0) != 0)
        {
            return;
        }

        _ = FlushPendingPromptsAsync(sessionEntry);
    }

    private async Task FlushPendingPromptsAsync(RemoteAgentSessionEntry sessionEntry)
    {
        try
        {
            while (!_disposed)
            {
                if (IsSessionReconnecting(sessionEntry))
                {
                    break;
                }

                var client = GetConnectedClient(sessionEntry.HostId);
                if (client is null || client.Completion.IsCompleted)
                {
                    if (!IsSessionReconnecting(sessionEntry))
                    {
                        RestorePendingPromptsToComposer(sessionEntry);
                    }

                    break;
                }

                PendingRemotePrompt? next;
                lock (sessionEntry.PendingPromptsGate)
                {
                    if (sessionEntry.PendingPrompts.Count == 0)
                    {
                        break;
                    }

                    next = sessionEntry.PendingPrompts[0];
                    sessionEntry.PendingPrompts.RemoveAt(0);
                }

                RunOnUi(() =>
                {
                    if (!_disposed)
                    {
                        SyncLocalPendingPromptsToQueueUi(sessionEntry);
                    }
                });

                var outcome = await DispatchRemotePromptAsync(
                    sessionEntry,
                    next.Payload,
                    queueIfReconnecting: true,
                    insertQueuedAtFront: true,
                    existingPendingId: next.Id).ConfigureAwait(false);
                if (outcome == RemotePromptDispatchOutcome.Sent)
                {
                    continue;
                }

                if (outcome is RemotePromptDispatchOutcome.Disposed or RemotePromptDispatchOutcome.QueuedForReconnect)
                {
                    break;
                }

                if (!IsSessionReconnecting(sessionEntry)
                    && (GetConnectedClient(sessionEntry.HostId) is not { } live || live.Completion.IsCompleted))
                {
                    RestorePendingPromptsToComposer(sessionEntry);
                    break;
                }
            }
        }
        finally
        {
            Volatile.Write(ref sessionEntry.FlushingPendingPrompts, 0);
            if (!_disposed && HasPendingPrompts(sessionEntry) && !IsSessionReconnecting(sessionEntry))
            {
                var client = GetConnectedClient(sessionEntry.HostId);
                if (client is not null && !client.Completion.IsCompleted)
                {
                    ScheduleFlushPendingPrompts(sessionEntry);
                }
            }
        }
    }

    private void RestorePendingPromptsToComposer(RemoteAgentSessionEntry sessionEntry)
    {
        List<PendingRemotePrompt> pending;
        lock (sessionEntry.PendingPromptsGate)
        {
            if (sessionEntry.PendingPrompts.Count == 0)
            {
                return;
            }

            pending = [.. sessionEntry.PendingPrompts];
            sessionEntry.PendingPrompts.Clear();
        }

        RunOnUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            SyncLocalPendingPromptsToQueueUi(sessionEntry);
            // Restore in reverse order so prepending preserves original FIFO order if multiple prompts were queued.
            for (var i = pending.Count - 1; i >= 0; i--)
            {
                if (!pending[i].Payload.KeepsDraft)
                {
                    sessionEntry.State.Session.Composer.RestoreDraft(pending[i].Payload);
                }
            }

            if (string.IsNullOrWhiteSpace(sessionEntry.State.ErrorBanner))
            {
                var message = _clientRuntime.ErrorOf(sessionEntry.HostId)
                    ?? AppLangResources.Get(AppLangResourceKind.AgentGuiRemoteNotConnected);
                sessionEntry.State.ErrorBanner = message;
                sessionEntry.State.Session.ErrorBanner = message;
            }
        });
    }

    private void ReportPromptFailureAndRestore(
        AwRemoteAgentGuiTabState remoteState,
        AwComposerSendPayload payload,
        string? errorMessage,
        bool markOffline)
    {
        RunOnUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            if (markOffline && remoteState.LifecycleState != AwRemoteLifecycleState.Hibernated)
            {
                remoteState.LifecycleState = AwRemoteLifecycleState.Offline;
            }

            if (!string.IsNullOrWhiteSpace(errorMessage))
            {
                remoteState.ErrorBanner = errorMessage;
                remoteState.Session.ErrorBanner = errorMessage;
            }

            if (!payload.KeepsDraft)
            {
                remoteState.Session.Composer.RestoreDraft(payload);
            }
        });
    }

    private static AwQueuedPromptItem CreateLocalPendingQueueItem(PendingRemotePrompt pending)
    {
        var payload = pending.Payload;
        var raw = payload.Text ?? string.Empty;
        var parsed = AwComposerState.SplitQuotedPrompt(AwBuiltinSkills.Strip(raw));
        var summarySource = !string.IsNullOrWhiteSpace(payload.RawText)
            ? payload.RawText
            : (parsed.HasBody ? parsed.Body : (parsed.HasQuotes ? parsed.Quotes[0].Text : raw));
        var preview = AwAgentGuiTabState.BuildSingleLinePreview(summarySource, 120);
        if (string.IsNullOrWhiteSpace(preview) && payload.Attachments.Count > 0)
        {
            preview = string.Join(", ", payload.Attachments.Select(static a => a.Label));
        }

        return new AwQueuedPromptItem(
            Id: pending.Id,
            PreviewText: preview,
            FullTooltip: AwBuiltinSkills.Strip(raw),
            QuoteCount: payload.Quotes?.Count ?? parsed.Quotes.Count,
            AttachmentCount: payload.Attachments.Count,
            Payload: payload);
    }

    private static void SyncLocalPendingPromptsToQueueUi(RemoteAgentSessionEntry sessionEntry)
    {
        var session = sessionEntry.State.Session;
        var items = session.QueuedPrompts.QueuedPrompts;
        for (var i = items.Count - 1; i >= 0; i--)
        {
            if (IsLocalPendingPromptId(items[i].Id))
            {
                items.RemoveAt(i);
            }
        }

        List<PendingRemotePrompt> snapshot;
        lock (sessionEntry.PendingPromptsGate)
        {
            snapshot = [.. sessionEntry.PendingPrompts];
        }

        foreach (var pending in snapshot)
        {
            items.Add(CreateLocalPendingQueueItem(pending));
        }

        session.Composer.HasQueuedPrompts = items.Count > 0;
        session.QueuedPrompts.NotifyChanged();
    }

    private static Task<List<string>> UploadAttachmentsAsync(
        RemoteHostClient client, string itemId, AwComposerSendPayload payload, CancellationToken cancellationToken) =>
        new AwRemoteConversationEndpoint(client, itemId, static _ => Task.CompletedTask, static _ => Task.CompletedTask)
            .UploadAttachmentsAsync(payload.Attachments, cancellationToken);

    private async Task CancelRemoteTurnAsync(string hostId, string itemId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(hostId) || string.IsNullOrWhiteSpace(itemId))
        {
            return;
        }

        if (GetConnectedClient(hostId) is not { } client)
        {
            return;
        }

        try
        {
            await client.CancelTurnAsync(itemId, _disposeCts.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    private async Task ManageRemoteQueueAsync(RemoteAgentSessionEntry sessionEntry, string action, string? promptId)
    {
        var hostId = sessionEntry.HostId;
        var itemId = sessionEntry.ItemId;
        if (_disposed || string.IsNullOrWhiteSpace(hostId) || string.IsNullOrWhiteSpace(itemId))
        {
            return;
        }

        if (string.Equals(action, AcpQueueActions.Clear, StringComparison.Ordinal))
        {
            lock (sessionEntry.PendingPromptsGate)
            {
                sessionEntry.PendingPrompts.Clear();
            }

            RunOnUi(() =>
            {
                if (!_disposed)
                {
                    SyncLocalPendingPromptsToQueueUi(sessionEntry);
                }
            });
        }
        else if (IsLocalPendingPromptId(promptId))
        {
            lock (sessionEntry.PendingPromptsGate)
            {
                var idx = sessionEntry.PendingPrompts.FindIndex(p => string.Equals(p.Id, promptId, StringComparison.Ordinal));
                if (idx >= 0)
                {
                    switch (action)
                    {
                        case AcpQueueActions.Remove:
                            sessionEntry.PendingPrompts.RemoveAt(idx);
                            break;
                        case AcpQueueActions.MoveUp when idx > 0:
                            (sessionEntry.PendingPrompts[idx - 1], sessionEntry.PendingPrompts[idx]) =
                                (sessionEntry.PendingPrompts[idx], sessionEntry.PendingPrompts[idx - 1]);
                            break;
                        case AcpQueueActions.MoveDown when idx < sessionEntry.PendingPrompts.Count - 1:
                            (sessionEntry.PendingPrompts[idx], sessionEntry.PendingPrompts[idx + 1]) =
                                (sessionEntry.PendingPrompts[idx + 1], sessionEntry.PendingPrompts[idx]);
                            break;
                        case AcpQueueActions.SendNow when idx > 0:
                            var chosen = sessionEntry.PendingPrompts[idx];
                            sessionEntry.PendingPrompts.RemoveAt(idx);
                            sessionEntry.PendingPrompts.Insert(0, chosen);
                            break;
                    }
                }
            }

            RunOnUi(() =>
            {
                if (!_disposed)
                {
                    SyncLocalPendingPromptsToQueueUi(sessionEntry);
                }
            });

            if (string.Equals(action, AcpQueueActions.SendNow, StringComparison.Ordinal) && !IsSessionReconnecting(sessionEntry))
            {
                ScheduleFlushPendingPrompts(sessionEntry);
            }

            return;
        }

        if (GetConnectedClient(hostId) is not { } client)
        {
            return;
        }

        try
        {
            await client.ManageQueueAsync(itemId, action, promptId, _disposeCts.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
            // The next host snapshot restores the real queue, so a failed action is not left half-applied in the mirror.
        }
    }

    private void ApplyAcpSnapshot(RemoteAgentSessionEntry sessionEntry, AcpSnapshotMessage snapshot)
    {
        var remoteState = sessionEntry.State;
        var session = remoteState.Session;
        remoteState.LifecycleState = AwRemoteLifecycleState.Connected;
        sessionEntry.Sequence = snapshot.Sequence;
        sessionEntry.HasSequence = true;
        sessionEntry.Resyncing = false;

        var agentChanged = false;
        if (!string.IsNullOrWhiteSpace(snapshot.AgentId)
            && !string.Equals(session.AgentId, snapshot.AgentId, StringComparison.OrdinalIgnoreCase))
        {
            session.AgentId = snapshot.AgentId;
            session.Composer.AgentId = snapshot.AgentId;
            sessionEntry.HasLiveModels = false;
            agentChanged = true;
        }

        if (!string.IsNullOrWhiteSpace(snapshot.AgentName))
        {
            session.AgentName = snapshot.AgentName;
            session.Composer.AgentName = snapshot.AgentName;
        }

        if (agentChanged)
        {
            session.Composer.MentionPicker.SetWireCommands(null);
        }

        ApplyAcpStateString(remoteState, snapshot.ItemId, snapshot.State, snapshot.StatusDetail, snapshot.ErrorText);

        // One commit for the whole history: the timeline then jumps straight to the bottom instead of
        // laying out rows on the way there, which is most of the cost of opening a long remote session.
        session.BeginMessageBatch();
        try
        {
            session.Messages.Clear();
            foreach (var entry in snapshot.Entries)
            {
                session.Messages.Add(CreateTimelineMessage(entry, sessionEntry));
            }
        }
        finally
        {
            session.EndMessageBatch();
        }

        ApplyRemoteQueuedPrompts(sessionEntry, snapshot.QueuedPrompts);
        ApplyRemoteTasks(session, snapshot.Tasks);

        if (agentChanged || session.Composer.EnginePicker.Engines.Count == 0)
        {
            PopulateRemoteHostCatalogInPicker(sessionEntry);
        }

        if (snapshot.Composer is not null)
        {
            ApplyRemoteComposer(sessionEntry, snapshot.Composer);
        }

        if (snapshot.Telemetry is not null)
        {
            ApplyRemoteTelemetry(sessionEntry, snapshot.Telemetry);
        }

        var isConnecting = string.Equals(snapshot.State, AcpStates.Connecting, StringComparison.OrdinalIgnoreCase);
        session.Composer.EnginePicker.IsLoadingModels = isConnecting && !sessionEntry.HasLiveModels;
    }

    private void ApplyAcpUpdate(RemoteAgentSessionEntry sessionEntry, AcpUpdateMessage update)
    {
        var session = sessionEntry.State.Session;
        sessionEntry.State.LifecycleState = AwRemoteLifecycleState.Connected;

        if (sessionEntry.Resyncing)
        {
            return;
        }

        if (update.Resync)
        {
            sessionEntry.Resyncing = true;
            if (Volatile.Read(ref sessionEntry.Attaching) == 0)
            {
                _ = AttachRemoteConversationAsync(sessionEntry, reconnect: false);
            }

            return;
        }

        if (update.Sequence > 0)
        {
            if (sessionEntry.HasSequence)
            {
                if (update.Sequence <= sessionEntry.Sequence)
                {
                    return;
                }

                if (update.Sequence != sessionEntry.Sequence + 1)
                {
                    // The host skipped a number (for example on a Resync after the desktop app took the
                    // live conversation back): attach again for a fresh snapshot instead of drifting.
                    sessionEntry.Resyncing = true;
                    if (Volatile.Read(ref sessionEntry.Attaching) == 0)
                    {
                        _ = AttachRemoteConversationAsync(sessionEntry, reconnect: false);
                    }

                    return;
                }
            }

            sessionEntry.Sequence = update.Sequence;
            sessionEntry.HasSequence = true;
        }

        var agentChanged = false;
        if (!string.IsNullOrWhiteSpace(update.AgentId)
            && !string.Equals(session.AgentId, update.AgentId, StringComparison.OrdinalIgnoreCase))
        {
            session.AgentId = update.AgentId;
            session.Composer.AgentId = update.AgentId;
            sessionEntry.HasLiveModels = false;
            agentChanged = true;
        }

        if (!string.IsNullOrWhiteSpace(update.AgentName))
        {
            session.AgentName = update.AgentName;
            session.Composer.AgentName = update.AgentName;
        }

        if (agentChanged)
        {
            session.Composer.MentionPicker.SetWireCommands(null);
        }

        if (update.State is not null || update.StatusDetail is not null || update.ErrorText is not null)
        {
            ApplyAcpStateString(sessionEntry.State, update.ItemId, update.State, update.StatusDetail, update.ErrorText);
        }

        if (update.Removed is { Count: > 0 })
        {
            var removedSet = new HashSet<string>(update.Removed, StringComparer.Ordinal);
            for (var i = session.Messages.Count - 1; i >= 0; i--)
            {
                if (removedSet.Contains(session.Messages[i].Id))
                {
                    session.Messages.RemoveAt(i);
                }
            }
        }

        if (update.Upserts is { Count: > 0 })
        {
            foreach (var upsert in update.Upserts)
            {
                UpsertTimelineMessage(sessionEntry, upsert);
            }
        }

        if (update.BlockDeltas is { Count: > 0 })
        {
            foreach (var delta in update.BlockDeltas)
            {
                ApplyBlockDelta(session, delta);
            }
        }

        if (update.QueuedPrompts is not null)
        {
            ApplyRemoteQueuedPrompts(sessionEntry, update.QueuedPrompts);
        }

        if (update.Tasks is not null)
        {
            ApplyRemoteTasks(session, update.Tasks);
        }

        if (agentChanged)
        {
            PopulateRemoteHostCatalogInPicker(sessionEntry);
        }

        if (update.Composer is not null)
        {
            ApplyRemoteComposer(sessionEntry, update.Composer);
        }

        if (update.Telemetry is not null)
        {
            ApplyRemoteTelemetry(sessionEntry, update.Telemetry);
        }

        if (update.State is not null
            && !string.Equals(update.State, AcpStates.Connecting, StringComparison.OrdinalIgnoreCase))
        {
            session.Composer.EnginePicker.IsLoadingModels = false;
        }
    }

    private void ApplyRemoteComposer(RemoteAgentSessionEntry sessionEntry, AcpComposerMessage composer)
    {
        var session = sessionEntry.State.Session;
        var uiComposer = session.Composer;
        var picker = uiComposer.EnginePicker;

        sessionEntry.SyncingComposer = true;
        try
        {
            var activeAgentId = session.AgentId;
            if (!string.IsNullOrWhiteSpace(activeAgentId)
                && !picker.Engines.Any(e => string.Equals(e.Id, activeAgentId, StringComparison.OrdinalIgnoreCase)))
            {
                picker.Engines.Insert(0, new AwEngineTabItem(
                    Id: activeAgentId,
                    Name: string.IsNullOrWhiteSpace(session.AgentName) ? activeAgentId : session.AgentName,
                    AgentId: activeAgentId,
                    IsRunning: true));
            }

            if (composer.Models is { Count: > 0 })
            {
                sessionEntry.HasLiveModels = true;
                ReplaceEngineModels(
                    sessionEntry,
                    activeAgentId,
                    composer.Models.Select(static m => (
                        m.Id,
                        string.IsNullOrWhiteSpace(m.Label) ? m.Id : m.Label,
                        m.Detail,
                        m.Meta)),
                    composer.Model ?? uiComposer.SelectedModelId,
                    updateComposerSelection: true);
                picker.IsLoadingModels = false;
            }
            else if (!string.IsNullOrWhiteSpace(composer.Model))
            {
                var matched = picker.Models.FirstOrDefault(m =>
                    string.Equals(m.EngineId, activeAgentId, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(m.Id, composer.Model, StringComparison.OrdinalIgnoreCase));
                var label = matched?.Label ?? composer.Model;
                var iconKey = matched?.ModelIconKey ?? ModelIcons.KeyFor(composer.Model) ?? activeAgentId;
                uiComposer.SetSelectedModel(composer.Model, label, iconKey, suppressTransportSync: true);
                picker.SelectModel(composer.Model, activeAgentId);
            }

            uiComposer.SetSupportedPermissions(AgentGui.Live.AwConversationAdapter.OfferedPermissions(composer));
            if (!string.IsNullOrWhiteSpace(composer.Permission))
            {
                uiComposer.SelectPermission(MapFromCorePermission(composer.Permission));
            }

            uiComposer.ShowPermissionSelector = composer.Permissions is null || composer.Permissions.Count > 0;

            uiComposer.ModeChoices.Clear();
            if (composer.Modes is { Count: > 1 })
            {
                foreach (var mode in composer.Modes)
                {
                    var label = string.IsNullOrWhiteSpace(mode.Label) ? mode.Id : mode.Label;
                    var isSelected = string.Equals(mode.Id, composer.Mode, StringComparison.OrdinalIgnoreCase);
                    uiComposer.ModeChoices.Add(new AwChoiceItem(
                        Id: mode.Id,
                        Label: label,
                        Description: mode.Detail,
                        IsSelected: isSelected));
                    if (isSelected)
                    {
                        uiComposer.SelectedModeId = mode.Id;
                        uiComposer.SelectedModeLabel = label;
                    }
                }

                uiComposer.ShowModeSelector = true;
            }
            else
            {
                uiComposer.ShowModeSelector = false;
            }

            sessionEntry.EffortOptionIds.Clear();
            uiComposer.EffortLabels.Clear();
            picker.EffortLabels.Clear();
            if (composer.Efforts is { Count: > 0 })
            {
                var selectedIdx = 0;
                for (var i = 0; i < composer.Efforts.Count; i++)
                {
                    var effort = composer.Efforts[i];
                    var label = string.IsNullOrWhiteSpace(effort.Label) ? effort.Id : effort.Label;
                    sessionEntry.EffortOptionIds.Add(effort.Id);
                    uiComposer.EffortLabels.Add(label);
                    picker.EffortLabels.Add(label);
                    if (!string.IsNullOrWhiteSpace(composer.Effort)
                        && string.Equals(effort.Id, composer.Effort, StringComparison.OrdinalIgnoreCase))
                    {
                        selectedIdx = i;
                    }
                }

                uiComposer.SelectedEffortIndex = selectedIdx;
                picker.EffortIndex = selectedIdx;
                uiComposer.ShowEffortSelector = true;
            }
            else
            {
                uiComposer.ShowEffortSelector = false;
            }

            var showFast = composer.ShowFastToggle == true;
            var isFast = composer.FastMode == true;
            uiComposer.ShowFastToggle = showFast;
            picker.SupportsFastMode = showFast;
            uiComposer.FastMode = isFast;
            picker.FastMode = isFast;

            var showThinking = composer.ShowThinkingToggle == true;
            var isThinking = composer.ThinkingEnabled ?? true;
            uiComposer.ShowThinkingToggle = showThinking;
            picker.SupportsThinkingToggle = showThinking;
            uiComposer.ThinkingEnabled = isThinking;
            picker.ThinkingEnabled = isThinking;

            if (composer.CustomOptions is not null)
            {
                uiComposer.CustomConfigOptions.Clear();
                foreach (var opt in composer.CustomOptions)
                {
                    if (string.IsNullOrWhiteSpace(opt.Id))
                    {
                        continue;
                    }

                    var item = new AwCustomConfigOption
                    {
                        Id = opt.Id,
                        Name = string.IsNullOrWhiteSpace(opt.Name) ? opt.Id : opt.Name,
                        Description = opt.Description,
                        IsBoolean = opt.IsBoolean,
                        BoolValue = opt.BoolValue,
                        SelectedChoiceId = opt.SelectedValue ?? string.Empty,
                    };
                    if (opt.Choices is { Count: > 0 })
                    {
                        foreach (var choice in opt.Choices)
                        {
                            item.Choices.Add(new AwChoiceItem(
                                Id: choice.Id,
                                Label: string.IsNullOrWhiteSpace(choice.Label) ? choice.Id : choice.Label,
                                Description: choice.Detail,
                                IsSelected: string.Equals(choice.Id, opt.SelectedValue, StringComparison.Ordinal)));
                        }
                    }

                    uiComposer.CustomConfigOptions.Add(item);
                }
            }

            uiComposer.MentionPicker.SetWireCommands(composer.Commands);

            uiComposer.PromptSuggestion = string.IsNullOrWhiteSpace(composer.PromptSuggestion)
                ? null
                : composer.PromptSuggestion;
        }
        finally
        {
            sessionEntry.SyncingComposer = false;
        }
    }

    private static void ReplaceEngineModels(
        RemoteAgentSessionEntry sessionEntry,
        string engineId,
        IEnumerable<(string Id, string Label, string? Description, string? Meta)> items,
        string? currentModelId,
        bool updateComposerSelection)
    {
        if (string.IsNullOrWhiteSpace(engineId))
        {
            return;
        }

        var session = sessionEntry.State.Session;
        var uiComposer = session.Composer;
        var picker = uiComposer.EnginePicker;

        var pinnedIds = new HashSet<string>(StringComparer.Ordinal);
        for (var i = picker.Models.Count - 1; i >= 0; i--)
        {
            var existing = picker.Models[i];
            if (string.Equals(existing.EngineId, engineId, StringComparison.OrdinalIgnoreCase))
            {
                if (existing.IsPinned)
                {
                    pinnedIds.Add(existing.Id);
                }

                picker.Models.RemoveAt(i);
            }
        }

        var insertIndex = string.Equals(engineId, session.AgentId, StringComparison.OrdinalIgnoreCase)
            ? 0
            : picker.Models.Count;
        AwEngineModelItem? matched = null;
        var insertedCount = 0;
        foreach (var (id, label, description, meta) in items)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            var selected = !string.IsNullOrWhiteSpace(currentModelId)
                && string.Equals(id, currentModelId, StringComparison.OrdinalIgnoreCase);
            var iconKey = ModelIcons.KeyFor(id) ?? ModelIcons.KeyFor(label) ?? engineId;
            var modelItem = new AwEngineModelItem(
                Id: id,
                EngineId: engineId,
                Label: string.IsNullOrWhiteSpace(label) ? id : label,
                Description: description,
                Meta: meta,
                ModelIconKey: iconKey,
                IsPinned: pinnedIds.Contains(id),
                IsSelected: selected);
            picker.Models.Insert(insertIndex++, modelItem);
            insertedCount++;
            if (selected)
            {
                matched = modelItem;
            }
        }

        if (matched is null && insertedCount > 0)
        {
            var firstIndex = insertIndex - insertedCount;
            matched = picker.Models[firstIndex];
            picker.Models[firstIndex] = matched with { IsSelected = true };
        }

        if (updateComposerSelection && matched is not null)
        {
            uiComposer.SetSelectedModel(matched.Id, matched.Label, matched.ModelIconKey ?? engineId, suppressTransportSync: true);
            picker.SelectedEngineId = engineId;
            picker.SelectModel(matched.Id, engineId);
            picker.PreviewEffortModelLabel = matched.Label;
            picker.PreviewEffortModelIconKey = matched.ModelIconKey ?? engineId;
            uiComposer.ShowModelSelector = true;
        }
    }

    private static void ApplyRemoteQueuedPrompts(RemoteAgentSessionEntry sessionEntry, IReadOnlyList<AcpQueuedPromptMessage>? prompts)
    {
        var session = sessionEntry.State.Session;
        session.QueuedPrompts.QueuedPrompts.Clear();
        if (prompts is { Count: > 0 })
        {
            foreach (var q in prompts)
            {
                var preview = q.Text ?? string.Empty;
                session.QueuedPrompts.QueuedPrompts.Add(new AwQueuedPromptItem(
                    Id: q.Id,
                    PreviewText: preview,
                    FullTooltip: preview,
                    AttachmentCount: q.Attachments?.Count ?? 0));
            }
        }

        SyncLocalPendingPromptsToQueueUi(sessionEntry);
    }

    private static void ApplyRemoteTasks(AwAgentGuiTabState session, IReadOnlyList<AcpWorkflowTaskMessage>? tasks)
    {
        session.ActivityTray.WorkflowTasks.Clear();
        if (tasks is { Count: > 0 })
        {
            foreach (var task in tasks)
            {
                session.ActivityTray.WorkflowTasks.Add(new AwWorkflowTaskItem(
                    Id: task.Id,
                    DisplayId: task.Id,
                    DisplayTitle: task.Title,
                    Status: task.Status,
                    ActiveForm: task.ActiveForm,
                    Owner: task.Owner));
            }
        }

        session.ActivityTray.NotifyDerivedChanged();
    }

    private void ApplyRemoteTelemetry(RemoteAgentSessionEntry sessionEntry, AcpTelemetryMessage telemetry)
    {
        var session = sessionEntry.State.Session;
        AwRemoteTelemetry.Apply(session, telemetry);
        _telemetry?.ReportSnapshot(AwRemoteTelemetry.ToSnapshot(sessionEntry.ItemId, session, telemetry));
    }

    private static string MapFromCorePermission(string permission) => permission.Trim().ToLowerInvariant() switch
    {
        "acceptedits" or "accept_edits" or "auto_edit" => "acceptEdits",
        "plan" => "plan",
        "auto" => "auto",
        "dontask" or "dont_ask" => "dontAsk",
        "full" or "full_access" or "bypasspermissions" => "bypassPermissions",
        _ => "default",
    };

    internal static string MapToCorePermission(string permission) => permission.Trim().ToLowerInvariant() switch
    {
        "acceptedits" or "accept_edits" or "auto_edit" => PermissionModes.AcceptEdits,
        "plan" => PermissionModes.Plan,
        "auto" => PermissionModes.Auto,
        "dontask" or "dont_ask" => PermissionModes.DontAsk,
        "full" or "full_access" or "bypasspermissions" => PermissionModes.Full,
        _ => PermissionModes.Default,
    };

    private void ApplyAcpStateString(
        AwRemoteAgentGuiTabState remoteState,
        string itemId,
        string? acpState,
        string? statusDetail,
        string? errorText)
    {
        var session = remoteState.Session;
        if (acpState is not null)
        {
            var isConnecting = string.Equals(acpState, AcpStates.Connecting, StringComparison.OrdinalIgnoreCase);
            var isWorking = string.Equals(acpState, AcpStates.Working, StringComparison.OrdinalIgnoreCase);
            var isWaiting = string.Equals(acpState, AcpStates.Waiting, StringComparison.OrdinalIgnoreCase);
            session.IsBusy = isConnecting || isWorking;
            session.Composer.IsTurnActive = isWorking || isWaiting;
            if (!isWorking && !isWaiting)
            {
                session.Composer.IsCancelling = false;
            }

            if (_activityService is not null)
            {
                var mapped = string.Equals(acpState, AcpStates.Working, StringComparison.OrdinalIgnoreCase)
                    ? ItemActivity.Working
                    : string.Equals(acpState, AcpStates.Waiting, StringComparison.OrdinalIgnoreCase)
                        ? ItemActivity.Waiting
                        : string.Equals(acpState, AcpStates.Error, StringComparison.OrdinalIgnoreCase)
                            ? ItemActivity.Error
                            : ItemActivity.Idle;
                _activityService.ReportRemote(itemId, mapped);
            }
        }

        if (statusDetail is not null)
        {
            session.StatusText = statusDetail;
        }

        if (errorText is not null)
        {
            var normalizedError = string.IsNullOrWhiteSpace(errorText) ? null : errorText;
            remoteState.ErrorBanner = normalizedError;
            session.ErrorBanner = normalizedError;
        }
    }

    private void UpsertTimelineMessage(RemoteAgentSessionEntry sessionEntry, AcpEntryMessage entry)
    {
        var session = sessionEntry.State.Session;
        var existingIndex = -1;
        for (var i = 0; i < session.Messages.Count; i++)
        {
            if (string.Equals(session.Messages[i].Id, entry.Id, StringComparison.Ordinal))
            {
                existingIndex = i;
                break;
            }
        }

        var mapped = CreateTimelineMessage(entry, sessionEntry);
        if (existingIndex >= 0)
        {
            session.Messages[existingIndex] = mapped;
            return;
        }

        if (!string.IsNullOrWhiteSpace(entry.AfterId))
        {
            for (var i = 0; i < session.Messages.Count; i++)
            {
                if (string.Equals(session.Messages[i].Id, entry.AfterId, StringComparison.Ordinal))
                {
                    session.Messages.Insert(i + 1, mapped);
                    return;
                }
            }
        }

        session.Messages.Add(mapped);
    }

    private static void ApplyBlockDelta(AwAgentGuiTabState session, AcpBlockDeltaMessage delta)
    {
        if (string.IsNullOrWhiteSpace(delta.EntryId) || string.IsNullOrEmpty(delta.AppendText))
        {
            return;
        }

        var target = session.Messages.FirstOrDefault(m => string.Equals(m.Id, delta.EntryId, StringComparison.Ordinal));
        if (target is null)
        {
            target = new AwTimelineMessageItem
            {
                Id = delta.EntryId,
                Kind = AwTimelineItemKind.Assistant,
                AgentId = session.AgentId,
                AuthorName = session.AgentName,
                IsStreaming = delta.IsStreaming ?? true,
            };
            session.Messages.Add(target);
        }

        if (string.Equals(delta.Kind, AcpBlockKinds.Thought, StringComparison.OrdinalIgnoreCase))
        {
            target.ThinkingText += delta.AppendText;
        }
        else
        {
            target.MarkdownText += delta.AppendText;
            target.Text += delta.AppendText;
        }

        if (delta.IsStreaming is { } streaming)
        {
            target.IsStreaming = streaming;
        }
    }

    private async Task RespondToApprovalAsync(RemoteAgentSessionEntry sessionEntry, AcpRespondMessage answer)
    {
        var session = sessionEntry.State.Session;
        var card = session.Messages.FirstOrDefault(m => m.Id == answer.EntryId)?.Approval;
        if (_disposed || card is null || !sessionEntry.Responding.Add(answer.EntryId)) return;

        card.IsResolved = true;
        try
        {
            var ct = _disposeCts.Token;
            var client = await EnsureConnectedClientAsync(
                sessionEntry.HostId, _clientRuntime.IsCloudHost(sessionEntry.HostId), ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.AgentGuiRemoteNotConnected));

            await client.RespondAsync(answer, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_disposed)
        {
        }
        catch (Exception ex)
        {
            RunOnUi(() =>
            {
                if (_disposed) return;
                card.IsResolved = false;
                card.ResolutionText = string.Empty;
                session.ErrorBanner = ex.Message;
            });
        }
        finally
        {
            RunOnUi(() => sessionEntry.Responding.Remove(answer.EntryId));
        }
    }

    private AwTimelineMessageItem CreateTimelineMessage(AcpEntryMessage entry, RemoteAgentSessionEntry sessionEntry) =>
        CreateTimelineMessage(entry, sessionEntry.State.Session, sessionEntry.ItemId,
            answer => _ = RespondToApprovalAsync(sessionEntry, answer),
            payload => _ = SendRemotePromptAsync(sessionEntry, payload));

    internal static AwTimelineMessageItem CreateTimelineMessage(
        AcpEntryMessage entry, AwAgentGuiTabState session, string itemId, Action<AcpRespondMessage> respond, Action<AwComposerSendPayload> sendPrompt)
    {
        var kind = entry.Kind switch
        {
            AcpEntryKinds.User => AwTimelineItemKind.User,
            AcpEntryKinds.Permission or AcpEntryKinds.Question => AwTimelineItemKind.Approval,
            AcpEntryKinds.AgentSwitch => AwTimelineItemKind.System,
            _ => !string.IsNullOrWhiteSpace(entry.ErrorText) ? AwTimelineItemKind.Error : AwTimelineItemKind.Assistant,
        };

        var markdown = BuildEntryMarkdown(entry);
        var thinking = BuildEntryThinking(entry);
        return new AwTimelineMessageItem
        {
            Id = string.IsNullOrWhiteSpace(entry.Id) ? Guid.NewGuid().ToString("N")[..8] : entry.Id,
            Kind = kind,
            AgentId = entry.AgentId ?? session.AgentId,
            AuthorName = kind == AwTimelineItemKind.User ? "You" : (entry.AgentName ?? session.AgentName),
            Text = entry.Text ?? markdown,
            MarkdownText = markdown,
            ThinkingText = thinking,
            IsStreaming = entry.IsStreaming,
            LiveStatusText = entry.Duration ?? string.Empty,
            Approval = AwConversationAdapter.BuildApprovalCard(entry, entry.Id, session, itemId, respond, sendPrompt),
        };
    }

    private static string BuildEntryMarkdown(AcpEntryMessage entry)
    {
        if (entry.Blocks is { Count: > 0 })
        {
            var sb = new StringBuilder();
            foreach (var block in entry.Blocks)
            {
                if (string.Equals(block.Kind, AcpBlockKinds.Markdown, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrEmpty(block.Text))
                {
                    if (sb.Length > 0)
                    {
                        sb.Append("\n\n");
                    }

                    sb.Append(block.Text);
                }
            }

            if (sb.Length > 0)
            {
                return sb.ToString();
            }
        }

        if (!string.IsNullOrWhiteSpace(entry.Text))
        {
            return entry.Text;
        }

        return entry.ErrorText ?? string.Empty;
    }

    private static string BuildEntryThinking(AcpEntryMessage entry)
    {
        if (entry.Blocks is { Count: > 0 })
        {
            var sb = new StringBuilder();
            foreach (var block in entry.Blocks)
            {
                if (string.Equals(block.Kind, AcpBlockKinds.Thought, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrEmpty(block.Text))
                {
                    if (sb.Length > 0)
                    {
                        sb.Append('\n');
                    }

                    sb.Append(block.Text);
                }
            }

            if (sb.Length > 0)
            {
                return sb.ToString();
            }
        }

        return entry.Thought ?? string.Empty;
    }

    private static List<AwFileTreeNode> BuildRemoteTreeNodes(
        IReadOnlyList<FileEntryMessage> entries,
        string rootPath,
        int depth,
        Dictionary<string, string>? statusByRemotePath = null)
    {
        var normalizedRoot = rootPath.TrimEnd('/', '\\');
        var sorted = entries
            .OrderByDescending(static e => e.IsDirectory)
            .ThenBy(static e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var nodes = new List<AwFileTreeNode>(sorted.Count);
        foreach (var entry in sorted)
        {
            var fullPath = string.IsNullOrWhiteSpace(entry.Path)
                ? (string.IsNullOrWhiteSpace(normalizedRoot) ? entry.Name : $"{normalizedRoot}/{entry.Name}")
                : entry.Path;
            var relativePath = fullPath.StartsWith(normalizedRoot + "/", StringComparison.Ordinal)
                ? fullPath[(normalizedRoot.Length + 1)..]
                : entry.Name;
            string? gitStatusLetter = null;
            statusByRemotePath?.TryGetValue(NormalizeRemotePath(fullPath), out gitStatusLetter);

            var node = new AwFileTreeNode(
                fullPath: fullPath,
                name: entry.Name,
                relativePath: relativePath,
                isDirectory: entry.IsDirectory,
                depth: depth,
                gitStatusLetter: gitStatusLetter)
            {
                HasUnloadedChildren = entry.IsDirectory,
            };
            nodes.Add(node);
        }

        return nodes;
    }

    private static ItemActivity MapRemoteActivity(string? activity)
    {
        if (string.Equals(activity, ItemActivities.Working, StringComparison.OrdinalIgnoreCase))
        {
            return ItemActivity.Working;
        }

        if (string.Equals(activity, ItemActivities.Waiting, StringComparison.OrdinalIgnoreCase))
        {
            return ItemActivity.Waiting;
        }

        if (string.Equals(activity, ItemActivities.Error, StringComparison.OrdinalIgnoreCase))
        {
            return ItemActivity.Error;
        }

        return ItemActivity.Idle;
    }

    private static string ExtractRemoteName(string remotePath)
    {
        var trimmed = remotePath.TrimEnd('/', '\\');
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return remotePath;
        }

        var idx = trimmed.LastIndexOfAny(['/', '\\']);
        return idx >= 0 && idx + 1 < trimmed.Length ? trimmed[(idx + 1)..] : trimmed;
    }

    private void RunOnUi(Action action)
    {
        if (_dispatcher is null || _dispatcher.CheckAccess())
        {
            action();
            return;
        }

        _dispatcher.Post(action);
    }

    private Task RunOnUiAsync(Action action, CancellationToken cancellationToken)
    {
        if (_dispatcher is null || _dispatcher.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        return _dispatcher.InvokeAsync(action, cancellationToken);
    }

    private void NotifyChanged() => Changed?.Invoke(this, EventArgs.Empty);

    private sealed record PendingRemotePrompt(string Id, AwComposerSendPayload Payload);

    private sealed class RemoteAgentSessionEntry(string hostId, string itemId, AwRemoteAgentGuiTabState state)
    {
        public const string LocalPendingPrefix = "local-pending-";

        public string HostId { get; } = hostId;

        public string ItemId { get; } = itemId;

        public AwRemoteAgentGuiTabState State { get; } = state;

        public HashSet<string> Responding { get; } = new(StringComparer.Ordinal);

        public bool SyncingComposer { get; set; }

        /// <summary>Sequence of the last applied snapshot or update; gaps mean updates were missed and a fresh attach is needed.</summary>
        public long Sequence { get; set; }

        /// <summary>True once a snapshot established <see cref="Sequence"/>; updates before that are applied without gap checks.</summary>
        public bool HasSequence { get; set; }

        /// <summary>True while a gap-triggered reattach is in flight; updates of the old attachment are ignored until its snapshot arrives.</summary>
        public bool Resyncing { get; set; }

        /// <summary>The connection the conversation was last attached over; a different live one means it must attach again.</summary>
        public volatile RemoteHostClient? AttachedClient;

        /// <summary>Attach calls in flight, so a host's state change does not start a second one.</summary>
        public int Attaching;

        /// <summary>Prompts submitted while reconnecting; flushed in order once attached or restored on failure (#517).</summary>
        public Lock PendingPromptsGate { get; } = new();

        public List<PendingRemotePrompt> PendingPrompts { get; } = [];

        public int FlushingPendingPrompts;

        public bool HasLiveModels { get; set; }

        public List<string> EffortOptionIds { get; } = [];

        public PropertyChangedEventHandler? ComposerHandler { get; set; }
    }

    private sealed class HostTerminalFactory(
        AwRemoteProjectsBridge owner,
        string hostId,
        string itemId) : ITerminalConnectionFactory
    {
        private readonly Lock _gate = new();
        private RemoteHostClient? _client;
        private ITerminalConnectionFactory? _inner;

        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows) =>
            // Connects (and connects again after a drop) by itself: a host that is not up yet is waited for instead of
            // ending the terminal, which would leave "press Enter" to the user.
            new AwReconnectingTerminalConnection(
                (cols, rws, ct) => OpenAsync(spec, cols, rws, ct),
                columns,
                rows,
                AppLangResources.Get(AppLangResourceKind.TerminalRemoteConnecting),
                AppLangResources.Get(AppLangResourceKind.TerminalRemoteReconnecting));

        private async Task<AwTerminalLink> OpenAsync(LaunchSpec spec, int columns, int rows, CancellationToken cancellationToken)
        {
            if (owner._disposed || string.IsNullOrWhiteSpace(hostId))
            {
                throw new IOException("Not connected to the host.");
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(owner._disposeCts.Token, cancellationToken);
            RemoteHostClient client;
            try
            {
                client = await owner.EnsureConnectedClientAsync(hostId, owner._clientRuntime.IsCloudHost(hostId), linked.Token).ConfigureAwait(false)
                    ?? throw new IOException("Not connected to the host.");
            }
            catch (Exception e) when (e is ObjectDisposedException or Octopus.Remote.Security.HandshakeException or RemoteException)
            {
                throw new IOException(e.Message, e);
            }
            catch (IOException e)
            {
                var hostName = owner._clientRuntime.HostName(hostId);
                throw new IOException($"{hostName}: {owner._clientRuntime.ErrorOf(hostId) ?? e.Message}", e);
            }

            ITerminalConnectionFactory inner;
            lock (_gate)
            {
                if (!ReferenceEquals(client, _client))
                {
                    (_client, _inner) = (client, client.OpenTerminal(itemId, supportsClipboardWrite: true));
                }

                inner = _inner!;
            }

            return new AwTerminalLink(inner.Start(spec, columns, rows), client.Completion);
        }
    }

    private sealed class AttachedHostClient(
        RemoteHostClient client,
        IDisposable? watchAttachment,
        Action workspaceChangedHandler,
        Action<AcpUpdateMessage> acpUpdatedHandler,
        Action<ItemMessage> itemChangedHandler,
        Action agentCatalogChangedHandler) : IDisposable
    {
        public RemoteHostClient Client { get; } = client;

        public void Dispose()
        {
            Client.WorkspaceChanged -= workspaceChangedHandler;
            Client.AcpUpdated -= acpUpdatedHandler;
            Client.ItemChanged -= itemChangedHandler;
            Client.AgentCatalogChanged -= agentCatalogChangedHandler;
            watchAttachment?.Dispose();
        }
    }
}
