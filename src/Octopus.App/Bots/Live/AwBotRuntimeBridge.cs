using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.App.Bots.Calendar;
using Octopus.App.Bots.Channels;
using Octopus.App.Bots.Groups;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Platform;
using Octopus.App.Remote;
using Octopus.App.Sidebar;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Bots.Channels;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;
using Octopus.Storage;

namespace Octopus.App.Bots.Live;

/// <summary>
/// Live bridge connecting <see cref="IBotService"/> (<see cref="BotService"/>), <see cref="BotHomeManager"/>,
/// <see cref="IBotStore"/>, and optional <see cref="IBotGroupService"/> to AwAUI Bot workspace, detail, group,
/// and calendar views. Enforces #391 (closed chats are never passively reopened) and #394 (deleting a bot clears
/// its disk manifest mirror and flushes persistence so it cannot resurrect on restart).
/// </summary>
public sealed partial class AwBotRuntimeBridge : ObservableObject, IDisposable
{
    private readonly IBotService _bots;
    private readonly IBotStore _botStore;
    private readonly IBotGroupService? _groups;
    private readonly IBotGroupRemoteRuntime? _remoteGroups;
    private readonly AwSidebarState? _sidebarState;
    private readonly AwUiDispatcher? _dispatcher;
    private readonly TimeProvider _timeProvider;
    private readonly BotChannelRuntime? _channelRuntime;
    private readonly ISecretStore? _secretStore;
    private readonly BotScheduler? _scheduler;
    private readonly BotScheduleMcpServer? _botScheduleMcp;
    private BotScheduleMcpServer? _resolvedBotScheduleMcp;
    private BotScheduleMcpServer? _ownedBotScheduleMcp;
    private bool _botScheduleMcpStarted;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, List<BotDefinition>> _remoteBotsByHost = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string State, string? LastError)> _remoteChannelStatuses = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AwRemoteBotSyncState> _remoteHostSyncStates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _remoteSyncVersions = new(StringComparer.Ordinal);
    private string _currentDeviceKey = "local";
    private string? _activeRemoteHostName;
    private bool _activeRemoteHostIsCloud;
    private string? _selectedRemoteBotId;
    private string? _selectedRemoteChatId;
    private bool _disposed;

    public AwBotRuntimeBridge(
        IBotService bots,
        IBotStore botStore,
        IBotGroupService? groups = null,
        AwSidebarState? sidebarState = null,
        AwUiDispatcher? dispatcher = null,
        TimeProvider? timeProvider = null,
        BotChannelRuntime? channelRuntime = null,
        ISecretStore? secretStore = null,
        BotScheduler? scheduler = null,
        BotScheduleMcpServer? botScheduleMcp = null,
        IBotGroupRemoteRuntime? remoteGroups = null)
    {
        _bots = bots ?? throw new ArgumentNullException(nameof(bots));
        _botStore = botStore ?? throw new ArgumentNullException(nameof(botStore));
        _groups = groups;
        _remoteGroups = remoteGroups;
        _sidebarState = sidebarState;
        _dispatcher = dispatcher;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _channelRuntime = channelRuntime;
        _secretStore = secretStore;
        _scheduler = scheduler;
        _botScheduleMcp = botScheduleMcp;

        _bots.Changed += OnBotServiceChanged;
        _groups?.Changed += OnBotGroupServiceChanged;
        _channelRuntime?.StatusChanged += OnChannelRuntimeStatusChanged;

        SyncSnapshots();
    }

    public IBotService BotService => _bots;

    public BotHomeManager Home => _bots.Home;

    public IBotStore BotStore => _botStore;

    public IBotGroupService? GroupService => _groups ?? (AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<IBotGroupService>() : null);

    public BotChannelRuntime? ChannelRuntime => _channelRuntime ?? (AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<BotChannelRuntime>() : null);

    public ISecretStore? SecretStore => _secretStore ?? (AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<ISecretStore>() : null);

    public BotScheduler? Scheduler => _scheduler ?? (AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<BotScheduler>() : null);

    public BotScheduleMcpServer? BotScheduleMcp =>
        _botScheduleMcp
        ?? _resolvedBotScheduleMcp
        ?? _ownedBotScheduleMcp
        ?? (AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<BotScheduleMcpServer>() : null);

    public Octopus.App.Bots.Remote.CrossHostBotDelegationService? CrossHostDelegation =>
        AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<Octopus.App.Bots.Remote.CrossHostBotDelegationService>() : null;

    /// <summary>Optional delegate resolving a connected <see cref="RemoteHostClient"/> from a Bot's <see cref="BotDefinition.HostDeviceKey"/>.</summary>
    public Func<string?, RemoteHostClient?>? RemoteHostClientResolver { get; set; }

    /// <summary>Optional delegate resolving a human-friendly display name for a remote host device key.</summary>
    public Func<string?, string?>? RemoteHostDisplayNameResolver { get; set; }

    /// <summary>Optional delegate resolving this desktop device's id and display name for cross-host delegation target lists.</summary>
    public Func<CancellationToken, Task<(string DeviceId, string DeviceName)?>>? LocalDeviceIdentityResolver { get; set; }

    /// <summary>
    /// Optional delegate fetching <see cref="BotMessage"/> snapshots for a remote or Octopus Cloud host id.
    /// Defaults to resolving a connected <see cref="RemoteHostClient"/> and invoking <see cref="RemoteHostClient.ListBotsAsync"/>.
    /// </summary>
    public Func<string, CancellationToken, Task<IReadOnlyList<BotMessage>>>? RemoteBotsFetcher { get; set; }

    /// <summary>
    /// Optional delegate invoked to reconnect and resync a remote or Octopus Cloud host when retrying a failed Bot fetch.
    /// </summary>
    public Func<string, bool, CancellationToken, Task<bool>>? RemoteHostReconnectHandler { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<BotDefinition> Bots { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<AwBotGroupEntry> Groups { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<AwBotChannelEntry> Channels { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<AwRemoteBotSyncState> RemoteHostSyncStates { get; private set; } = [];

    [ObservableProperty]
    public partial string ActiveDeviceKey { get; private set; } = "local";

    [ObservableProperty]
    public partial bool IsBotMode { get; private set; }

    [ObservableProperty]
    public partial string ActiveMode { get; private set; } = "bot";

    [ObservableProperty]
    public partial string? SelectedBotId { get; private set; }

    [ObservableProperty]
    public partial string? SelectedChatId { get; private set; }

    [ObservableProperty]
    public partial string? SelectedGroupId { get; private set; }

    [ObservableProperty]
    public partial string? SelectedGroupThreadId { get; private set; }

    [ObservableProperty]
    public partial BotCalendarSnapshot? CalendarSnapshot { get; private set; }

    public bool IsActiveDeviceRemote =>
        IsRemoteDeviceKey(ActiveDeviceKey)
        || _sidebarState?.CurrentDevice is { Kind: AwDeviceKind.Remote or AwDeviceKind.Cloud };

    public string? ActiveRemoteHostId
    {
        get
        {
            if (IsRemoteDeviceKey(ActiveDeviceKey))
            {
                var normalized = NormalizeRemoteHostId(ActiveDeviceKey);
                return string.IsNullOrWhiteSpace(normalized) ? null : normalized;
            }

            if (_sidebarState?.CurrentDevice is { Kind: AwDeviceKind.Remote or AwDeviceKind.Cloud } device
                && !string.IsNullOrWhiteSpace(device.Id))
            {
                var normalized = NormalizeRemoteHostId(device.Id);
                return string.IsNullOrWhiteSpace(normalized) ? null : normalized;
            }

            return null;
        }
    }

    public string ActiveRemoteHostName
    {
        get
        {
            var hostId = ActiveRemoteHostId;
            if (string.IsNullOrWhiteSpace(hostId))
            {
                return string.Empty;
            }

            if (!string.IsNullOrWhiteSpace(_activeRemoteHostName))
            {
                return _activeRemoteHostName;
            }

            return FormatHostDisplayName(hostId);
        }
    }

    public bool ActiveRemoteHostIsCloud
    {
        get
        {
            if (_activeRemoteHostIsCloud || _sidebarState?.CurrentDevice is { Kind: AwDeviceKind.Cloud })
            {
                return true;
            }

            var hostId = ActiveRemoteHostId;
            return !string.IsNullOrWhiteSpace(hostId)
                && RemoteHostSyncStates.Any(s => string.Equals(s.HostId, hostId, StringComparison.Ordinal) && s.IsCloud);
        }
    }

    public AwRemoteBotSyncState? ActiveRemoteHostSyncState
    {
        get
        {
            var hostId = ActiveRemoteHostId;
            if (string.IsNullOrWhiteSpace(hostId))
            {
                return null;
            }

            var existing = RemoteHostSyncStates.FirstOrDefault(s => string.Equals(s.HostId, hostId, StringComparison.Ordinal));
            return existing ?? new AwRemoteBotSyncState(
                HostId: hostId,
                HostName: ActiveRemoteHostName,
                IsCloud: ActiveRemoteHostIsCloud,
                IsSyncing: false,
                HasSynced: false,
                BotCount: 0);
        }
    }

    public BotDefinition? SelectedBot
    {
        get
        {
            if (IsActiveDeviceRemote)
            {
                if (string.IsNullOrWhiteSpace(SelectedBotId))
                {
                    return null;
                }

                return Bots.FirstOrDefault(b =>
                    string.Equals(b.Id, SelectedBotId, StringComparison.Ordinal)
                    && MatchesActiveRemoteHost(b));
            }

            return Bots.FirstOrDefault(b => string.Equals(b.Id, SelectedBotId, StringComparison.Ordinal))
                ?? _bots.CurrentBot
                ?? Bots.FirstOrDefault();
        }
    }

    public AwBotGroupEntry? SelectedGroup =>
        Groups.FirstOrDefault(g => string.Equals(g.Id, SelectedGroupId, StringComparison.Ordinal))
        ?? Groups.FirstOrDefault();

    public event EventHandler? Changed;

    /// <summary>Loads persisted bots and bot groups from disk and projects live view snapshots.</summary>
    public void Load()
    {
        ThrowIfDisposed();
        _bots.Load();
        _groups?.Load();
        if (_botScheduleMcp is not null || (_bots.Bots.Count > 0 && (BotScheduleMcp is not null || Scheduler is not null)))
        {
            EnsureBotScheduleMcpStarted();
        }

        SyncSnapshots();
    }

    /// <summary>
    /// Resolves (or lazily creates) and starts the local <see cref="BotScheduleMcpServer"/> so desktop Bot ACP
    /// sessions can invoke <c>octopus-bot</c> schedule, calendar, work-item, and channel tools. Guarded against
    /// headless/test socket conflicts so it never crashes startup.
    /// </summary>
    public bool EnsureBotScheduleMcpStarted()
    {
        BotScheduleMcpServer? server;
        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            server = _botScheduleMcp
                ?? _resolvedBotScheduleMcp
                ?? _ownedBotScheduleMcp
                ?? (AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<BotScheduleMcpServer>() : null);

            if (server is null && AwAppHost.IsInitialized)
            {
                server = AwAppHost.TryGet<BotScheduleMcpServer>();
                _resolvedBotScheduleMcp = server;
            }

            if (server is null && Scheduler is { } scheduler)
            {
                _ownedBotScheduleMcp = new BotScheduleMcpServer(
                    _bots,
                    scheduler,
                    _timeProvider,
                    () => ChannelRuntime,
                    agentCatalog: () => AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<Octopus.Agents.IAgentCatalog>() : null,
                    agentScanner: () => AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<Octopus.Agents.IAgentScanner>() : null);
                server = _ownedBotScheduleMcp;
            }

            if (server is null)
            {
                return false;
            }

            if (_botScheduleMcpStarted)
            {
                return true;
            }
        }

        try
        {
            var started = server.Start();
            if (started)
            {
                lock (_gate)
                {
                    if (!_disposed)
                    {
                        _botScheduleMcpStarted = true;
                    }
                }
            }

            return started;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException or System.Net.Sockets.SocketException)
        {
            return false;
        }
    }

    /// <summary>
    /// Builds the <c>octopus-bot</c> <see cref="AcpMcpServerConfig"/> for a Bot session (matching
    /// <c>HeadlessAcpConversation.cs</c>). Accepts either a <paramref name="botId"/> with an optional
    /// <paramref name="chatId"/>, or a chat id passed directly as the first argument.
    /// </summary>
    public AcpMcpServerConfig? BuildBotScheduleMcpConfig(string botId, string? chatId = null)
    {
        if (_disposed || (string.IsNullOrWhiteSpace(botId) && string.IsNullOrWhiteSpace(chatId)))
        {
            return null;
        }

        if (!EnsureBotScheduleMcpStarted() || BotScheduleMcp is not { } server)
        {
            return null;
        }

        var resolvedChatId = ResolveBotScheduleChatId(botId, chatId);
        if (string.IsNullOrWhiteSpace(resolvedChatId))
        {
            return null;
        }

        try
        {
            return server.BuildAcpServerConfig(resolvedChatId);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Returns the extra session-scoped MCP server list (including <c>octopus-bot</c>) to pass into
    /// <see cref="Octopus.App.AgentGui.Live.AwAcpSessionController.ExtraMcpServersProvider"/>.
    /// </summary>
    public IReadOnlyList<AcpMcpServerConfig> BuildBotExtraMcpServers(string botId, string? chatId = null) =>
        BuildBotScheduleMcpConfig(botId, chatId) is { } config ? [config] : [];

    private string? ResolveBotScheduleChatId(string botId, string? chatId)
    {
        if (!string.IsNullOrWhiteSpace(chatId))
        {
            return chatId.Trim();
        }

        var candidate = botId.Trim();
        if (_bots.FindBotByChatId(candidate) is not null)
        {
            return candidate;
        }

        var bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, candidate, StringComparison.Ordinal));
        if (bot is null)
        {
            return null;
        }

        var active = !string.IsNullOrWhiteSpace(bot.ActiveChatId)
            ? bot.Chats.FirstOrDefault(c =>
                string.Equals(c.Id, bot.ActiveChatId, StringComparison.Ordinal)
                && c.Status != BotChatStatus.Closed
                && (c.IsOpen || c.Kind == BotChatKind.GroupMember))
            : null;
        if (active is not null)
        {
            return active.Id;
        }

        var firstEligible = bot.Chats.FirstOrDefault(static c =>
            c.Status != BotChatStatus.Closed
            && (c.IsOpen || c.Kind == BotChatKind.GroupMember));
        return firstEligible?.Id;
    }

    /// <summary>
    /// Refreshes UI projections from the underlying services without mutating chat open state (#391).
    /// Closed chats stay closed across passive refreshes and remounts.
    /// </summary>
    public void PassiveSync()
    {
        if (_disposed)
        {
            return;
        }

        SyncSnapshots();
    }

    public void SetBotMode(bool enabled)
    {
        ThrowIfDisposed();
        _bots.SetBotMode(enabled);
        SyncSnapshots();
    }

    public BotDefinition CreateBot(NewBotRequest request)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);
        var created = _bots.CreateBot(request);
        _botStore.Flush();
        SyncSnapshots();
        return created;
    }

    public void SelectBot(string botId)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(botId);

        var isLocal = _bots.Bots.Any(b => string.Equals(b.Id, botId, StringComparison.Ordinal));
        if (isLocal)
        {
            lock (_gate)
            {
                _selectedRemoteBotId = null;
                _selectedRemoteChatId = null;
            }

            _bots.SelectBot(botId);
            SyncSnapshots();
            return;
        }

        BotDefinition? remoteBot;
        lock (_gate)
        {
            remoteBot = FindRemoteBotLocked(botId);
            if (remoteBot is not null)
            {
                _selectedRemoteBotId = remoteBot.Id;
                _selectedRemoteChatId = ResolvePreferredChatId(remoteBot);
            }
        }

        if (remoteBot is not null)
        {
            _bots.SetBotMode(true);
            SyncSnapshots();
        }
    }

    public void SetBotExpanded(string botId, bool expanded)
    {
        ThrowIfDisposed();
        if (_bots.Bots.Any(b => string.Equals(b.Id, botId, StringComparison.Ordinal)))
        {
            _bots.SetBotExpanded(botId, expanded);
            return;
        }

        // Expansion is local to this client. MapRemoteBot carries it forward on the next host refresh.
        lock (_gate)
        {
            if (FindRemoteBotLocked(botId) is not { } remote || remote.IsExpanded == expanded) return;
            remote.IsExpanded = expanded;
        }

        DispatchSync();
    }

    public void RenameBot(string botId, string name)
    {
        ThrowIfDisposed();
        if (_bots.Bots.Any(b => string.Equals(b.Id, botId, StringComparison.Ordinal)))
        {
            _bots.RenameBot(botId, name);
            _botStore.Flush();
            SyncSnapshots();
            return;
        }

        BotDefinition? remoteBot;
        lock (_gate)
        {
            remoteBot = FindRemoteBotLocked(botId);
            if (remoteBot is not null && !string.IsNullOrWhiteSpace(name))
            {
                remoteBot.Name = name.Trim();
            }
        }

        if (remoteBot is not null && !string.IsNullOrWhiteSpace(name))
        {
            SyncSnapshots();
            var client = ResolveRemoteClient(remoteBot.HostDeviceKey);
            if (client is not null)
            {
                _ = UpdateRemoteBotBestEffortAsync(client, new UpdateBotMessage { BotId = remoteBot.Id, Name = name.Trim() });
            }
        }
    }

    public void SetBotPaused(string botId, bool paused)
    {
        ThrowIfDisposed();
        if (_bots.Bots.Any(b => string.Equals(b.Id, botId, StringComparison.Ordinal)))
        {
            _bots.SetBotPaused(botId, paused);
            _botStore.Flush();
            SyncSnapshots();
            return;
        }

        BotDefinition? remoteBot;
        lock (_gate)
        {
            remoteBot = FindRemoteBotLocked(botId);
            remoteBot?.IsPaused = paused;
        }

        if (remoteBot is not null)
        {
            SyncSnapshots();
            var client = ResolveRemoteClient(remoteBot.HostDeviceKey);
            if (client is not null)
            {
                _ = UpdateRemoteBotBestEffortAsync(client, new UpdateBotMessage { BotId = remoteBot.Id, IsPaused = paused });
            }
        }
    }

    public void UpdateBotSettings(string botId, Action<BotDefinition> mutate, bool modelExplicit = false)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(botId);
        ArgumentNullException.ThrowIfNull(mutate);
        if (_bots.Bots.Any(b => string.Equals(b.Id, botId, StringComparison.Ordinal)))
        {
            _bots.UpdateBotSettings(botId, mutate, modelExplicit);
            _botStore.Flush();
            SyncSnapshots();
            return;
        }

        UpdateRemoteBotSettings(botId, mutate);
    }

    /// <summary>
    /// Remote and cloud Bots live on their host, so the local store knows nothing about them: send the edit there.
    /// Settings the protocol cannot carry are left alone rather than shown as saved.
    /// </summary>
    private void UpdateRemoteBotSettings(string botId, Action<BotDefinition> mutate)
    {
        BotDefinition? remoteBot;
        lock (_gate)
        {
            remoteBot = FindRemoteBotLocked(botId);
        }

        if (remoteBot is null)
        {
            return;
        }

        if (ResolveRemoteClient(remoteBot.HostDeviceKey) is not { } client)
        {
            ReportRemoteFailure(remoteBot, HostOfflineMessage);
            return;
        }

        var before = CopyRemoteSettings(remoteBot);
        var after = CopyRemoteSettings(remoteBot);
        mutate(after);
        var update = DiffRemoteSettings(before, after);
        if (update is null)
        {
            return;
        }

        ApplyRemoteSettings(remoteBot, after, update);
        SyncSnapshots();
        _ = SendRemoteBotSettingsAsync(client, remoteBot, before, update);
    }

    private async Task SendRemoteBotSettingsAsync(RemoteHostClient client, BotDefinition remoteBot, BotDefinition before, UpdateBotMessage update)
    {
        var hostId = NormalizeRemoteHostId(remoteBot.HostDeviceKey);
        try
        {
            // The reply is the host's truth: it resets the model on an agent change, and an old host ignores newer fields.
            var saved = await client.UpdateBotAsync(update, CancellationToken.None).ConfigureAwait(false);
            lock (_gate)
            {
                if (_remoteBotsByHost.TryGetValue(hostId, out var bots)
                    && bots.FindIndex(b => string.Equals(b.Id, saved.Id, StringComparison.Ordinal)) is var index and >= 0)
                {
                    bots[index] = MapRemoteBot(hostId, saved, bots[index]);
                }

                if (saved.ShareLink is { Length: > 0 } link)
                {
                    _remoteShareLinks[saved.Id] = link;
                }
            }
        }
        catch (Exception ex) when (IsRemoteFailure(ex))
        {
            // Put the control back so it does not claim a change the host never made.
            ReportRemoteFailure(remoteBot, ex.Message);
            lock (_gate)
            {
                if (FindRemoteBotLocked(remoteBot.Id) is { } current)
                {
                    ApplyRemoteSettings(current, before, update);
                }
            }
        }

        DispatchSync();
    }

    private static BotDefinition CopyRemoteSettings(BotDefinition bot) => new()
    {
        Id = bot.Id,
        AgentId = bot.AgentId,
        Model = bot.Model,
        Effort = bot.Effort,
        BackendRef = bot.BackendRef,
        PermissionMode = bot.PermissionMode,
        WhoCanAsk = bot.WhoCanAsk,
        LookAroundEnabled = bot.LookAroundEnabled,
        LookAroundIntervalHours = bot.LookAroundIntervalHours,
        TidyUpMemoryEnabled = bot.TidyUpMemoryEnabled,
        StaleAfterDays = bot.StaleAfterDays,
        NotifyNeedsPermission = bot.NotifyNeedsPermission,
        NotifyTaskCompleted = bot.NotifyTaskCompleted,
        NotifyUnableToComplete = bot.NotifyUnableToComplete,
        Color = bot.Color,
        Icon = bot.Icon,
        Image = bot.Image,
    };

    private static UpdateBotMessage? DiffRemoteSettings(BotDefinition before, BotDefinition after)
    {
        var update = new UpdateBotMessage
        {
            BotId = before.Id,
            AgentId = after.AgentId != before.AgentId ? after.AgentId : null,
            // On the wire an empty string clears an override and null leaves it alone.
            Model = after.Model != before.Model ? after.Model ?? string.Empty : null,
            Effort = after.Effort != before.Effort ? after.Effort ?? string.Empty : null,
            BackendRef = after.BackendRef != before.BackendRef ? after.BackendRef ?? string.Empty : null,
            PermissionMode = after.PermissionMode != before.PermissionMode ? after.PermissionMode : null,
            WhoCanAsk = after.WhoCanAsk != before.WhoCanAsk ? after.WhoCanAsk : null,
            LookAroundEnabled = after.LookAroundEnabled != before.LookAroundEnabled ? after.LookAroundEnabled : null,
            LookAroundIntervalHours = after.LookAroundIntervalHours != before.LookAroundIntervalHours ? after.LookAroundIntervalHours : null,
            TidyUpMemoryEnabled = after.TidyUpMemoryEnabled != before.TidyUpMemoryEnabled ? after.TidyUpMemoryEnabled : null,
            StaleAfterDays = after.StaleAfterDays != before.StaleAfterDays ? after.StaleAfterDays : null,
            NotifyNeedsPermission = after.NotifyNeedsPermission != before.NotifyNeedsPermission ? after.NotifyNeedsPermission : null,
            NotifyTaskCompleted = after.NotifyTaskCompleted != before.NotifyTaskCompleted ? after.NotifyTaskCompleted : null,
            NotifyUnableToComplete = after.NotifyUnableToComplete != before.NotifyUnableToComplete ? after.NotifyUnableToComplete : null,
        };

        var changed = update.AgentId is not null || update.Model is not null || update.Effort is not null || update.BackendRef is not null
            || update.PermissionMode is not null || update.WhoCanAsk is not null || update.LookAroundEnabled is not null
            || update.LookAroundIntervalHours is not null || update.TidyUpMemoryEnabled is not null || update.StaleAfterDays is not null
            || update.NotifyNeedsPermission is not null || update.NotifyTaskCompleted is not null || update.NotifyUnableToComplete is not null;
        return changed ? update : null;
    }

    /// <summary>Copies from <paramref name="source"/> only the settings that <paramref name="update"/> changes.</summary>
    private static void ApplyRemoteSettings(BotDefinition target, BotDefinition source, UpdateBotMessage update)
    {
        if (update.AgentId is not null) target.AgentId = source.AgentId;
        if (update.Model is not null) target.Model = source.Model;
        if (update.Effort is not null) target.Effort = source.Effort;
        if (update.BackendRef is not null) target.BackendRef = source.BackendRef;
        if (update.PermissionMode is not null) target.PermissionMode = source.PermissionMode;
        if (update.WhoCanAsk is not null) target.WhoCanAsk = source.WhoCanAsk;
        if (update.LookAroundEnabled is not null) target.LookAroundEnabled = source.LookAroundEnabled;
        if (update.LookAroundIntervalHours is not null) target.LookAroundIntervalHours = source.LookAroundIntervalHours;
        if (update.TidyUpMemoryEnabled is not null) target.TidyUpMemoryEnabled = source.TidyUpMemoryEnabled;
        if (update.StaleAfterDays is not null) target.StaleAfterDays = source.StaleAfterDays;
        if (update.NotifyNeedsPermission is not null) target.NotifyNeedsPermission = source.NotifyNeedsPermission;
        if (update.NotifyTaskCompleted is not null) target.NotifyTaskCompleted = source.NotifyTaskCompleted;
        if (update.NotifyUnableToComplete is not null) target.NotifyUnableToComplete = source.NotifyUnableToComplete;
        if (update.Color is not null) target.Color = source.Color;
        if (update.Icon is not null) target.Icon = source.Icon;
        if (update.ClearImage == true) target.Image = null;
    }

    public void SetBotAppearance(string botId, string color, string? icon, string? image)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(botId);

        BotDefinition? remoteBot;
        lock (_gate)
        {
            remoteBot = FindRemoteBotLocked(botId);
        }

        if (remoteBot is not null)
        {
            if (ResolveRemoteClient(remoteBot.HostDeviceKey) is not { } client)
            {
                ReportRemoteFailure(remoteBot, HostOfflineMessage);
                return;
            }

            var before = CopyRemoteSettings(remoteBot);
            var nextColor = string.IsNullOrWhiteSpace(color) ? remoteBot.Color : color.Trim();
            var nextIcon = string.IsNullOrWhiteSpace(icon) ? null : icon.Trim();
            var clearImage = string.IsNullOrWhiteSpace(image) && !string.IsNullOrWhiteSpace(remoteBot.Image);
            var update = new UpdateBotMessage
            {
                BotId = remoteBot.Id,
                Color = nextColor,
                Icon = nextIcon ?? string.Empty,
                ClearImage = clearImage ? true : null,
            };
            remoteBot.Color = nextColor;
            remoteBot.Icon = nextIcon;
            if (clearImage)
            {
                remoteBot.Image = null;
            }

            SyncSnapshots();
            _ = SendRemoteBotSettingsAsync(client, remoteBot, before, update);
            return;
        }

        _bots.SetBotAppearance(botId, color, icon, image);
        _botStore.Flush();
        SyncSnapshots();
    }

    public IReadOnlyList<AwBotAuthorizedRoot> GetAuthorizedRoots(string botId)
    {
        var bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal));
        if (bot is null)
        {
            return [];
        }

        var isRemote = AwBotUiHelpers.IsRemote(bot);
        var defaultScope = AwBotUiHelpers.FormatHostLabel(bot.HostDeviceKey);
        var filePath = GetAuthorizedRootsFilePath(bot);
        if (File.Exists(filePath))
        {
            try
            {
                var raw = File.ReadAllText(filePath, Encoding.UTF8);
                if (JsonNode.Parse(raw) is JsonArray arr)
                {
                    var loaded = new List<AwBotAuthorizedRoot>(arr.Count);
                    foreach (var node in arr)
                    {
                        if (node is not JsonObject obj)
                        {
                            continue;
                        }

                        var path = obj["path"]?.GetValue<string>()?.Trim();
                        if (string.IsNullOrWhiteSpace(path))
                        {
                            continue;
                        }

                        var scope = obj["scope"]?.GetValue<string>() is { Length: > 0 } sc ? sc : defaultScope;
                        var readOnly = obj["readOnly"]?.GetValue<bool>() ?? false;
                        var exists = !isRemote && Directory.Exists(path);
                        loaded.Add(new AwBotAuthorizedRoot(path, scope, readOnly, exists));
                    }

                    if (loaded.Count > 0)
                    {
                        return loaded;
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
            }
        }

        if (string.IsNullOrWhiteSpace(bot.WorkingDirectory))
        {
            return [];
        }

        var primary = bot.WorkingDirectory.Trim();
        var primaryReadOnly = string.Equals(bot.PermissionMode, "read_only", StringComparison.OrdinalIgnoreCase);
        return [new AwBotAuthorizedRoot(primary, defaultScope, primaryReadOnly, !isRemote && Directory.Exists(primary))];
    }

    public void SaveAuthorizedRoots(string botId, IReadOnlyList<AwBotAuthorizedRoot> roots)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(botId);
        ArgumentNullException.ThrowIfNull(roots);

        var bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal));
        if (bot is null)
        {
            return;
        }

        var normalized = roots
            .Where(r => !string.IsNullOrWhiteSpace(r.Path))
            .GroupBy(r => r.Path.Trim(), StringComparer.Ordinal)
            .Select(g => g.First() with { Path = g.Key })
            .ToList();

        var primary = normalized.FirstOrDefault();
        var primaryPath = primary?.Path;

        _bots.UpdateBotSettings(botId, target =>
        {
            target.WorkingDirectory = primaryPath;
            if (primary is { ReadOnly: true })
            {
                target.PermissionMode = "read_only";
            }
            else if (primary is not null && string.Equals(target.PermissionMode, "read_only", StringComparison.OrdinalIgnoreCase))
            {
                target.PermissionMode = "same_as_chat";
            }
        });

        try
        {
            var filePath = GetAuthorizedRootsFilePath(bot);
            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            if (normalized.Count == 0)
            {
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                }
            }
            else
            {
                var arr = new JsonArray();
                foreach (var root in normalized)
                {
                    var obj = new JsonObject
                    {
                        ["path"] = root.Path,
                        ["scope"] = root.Scope,
                        ["readOnly"] = root.ReadOnly,
                    };
                    arr.Add((JsonNode)obj);
                }

                File.WriteAllText(filePath, arr.ToJsonString(), Encoding.UTF8);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }

        _botStore.Flush();
        SyncSnapshots();
    }

    /// <summary>Returns true when <paramref name="botId"/> refers to a remote/Cloud Bot rather than a local Bot.</summary>
    public bool IsRemoteBot(string? botId) =>
        !string.IsNullOrWhiteSpace(botId) && FindRemoteOnlyBot(botId) is not null;

    /// <summary>
    /// Permanently deletes <paramref name="botId"/> from the registry, removes its disk <c>bot.json</c> manifest
    /// mirror (#394), and flushes <see cref="IBotStore"/> so restarts cannot resurrect it. When
    /// <paramref name="deleteHomeDirectory"/> is true, removes the bot's entire home folder on disk as well.
    /// For remote/Cloud Bots, dispatches deletion to the remote host (returning <see langword="false"/> and raising
    /// <see cref="RemoteActionFailed"/> if the host is offline or does not support Bot deletion).
    /// </summary>
    public bool DeleteBot(string botId, bool deleteHomeDirectory = false)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(botId))
        {
            return false;
        }

        var existing = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal));
        if (existing is null)
        {
            // The host keeps a remote Bot's home folder; only the request travels.
            return TryStartRemoteBotDelete(botId, out _);
        }

        DeleteLocalBot(existing, deleteHomeDirectory);
        return true;
    }

    /// <summary>
    /// Deletes a local or remote/Cloud Bot and awaits host confirmation when the Bot lives on a remote host (#494).
    /// Raises <see cref="RemoteActionFailed"/> with a user-visible reason whenever remote deletion cannot complete.
    /// </summary>
    public Task<bool> DeleteBotAsync(
        string botId,
        bool deleteHomeDirectory = false,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(botId))
        {
            return Task.FromResult(false);
        }

        var existing = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal));
        if (existing is null)
        {
            return TryStartRemoteBotDelete(botId, out var pending, cancellationToken)
                ? pending!
                : Task.FromResult(false);
        }

        DeleteLocalBot(existing, deleteHomeDirectory);
        return Task.FromResult(true);
    }

    private void DeleteLocalBot(BotDefinition existing, bool deleteHomeDirectory)
    {
        var homePath = _bots.GetHomePath(existing);
        _bots.DeleteBot(existing.Id);

        // Enforce #394 disk cleanup: ensure the Octopus-owned bot.json mirror is gone and registry is flushed.
        _bots.Home.DeleteManifest(existing);
        if (deleteHomeDirectory && Directory.Exists(homePath))
        {
            try
            {
                Directory.Delete(homePath, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Best-effort home cleanup; manifest deletion and registry removal already prevent resurrection.
            }
        }

        _botStore.Flush();
        SyncSnapshots();
    }

    /// <summary>
    /// Checks whether a bot home folder on disk would be eligible for orphan recovery (#394):
    /// recovery is allowed ONLY when the registry file (<c>bots.json</c>) itself is missing AND <c>bot.json</c> exists.
    /// </summary>
    public bool CanRecoverOrphanFromDisk(string registryFilePath, BotDefinition bot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(registryFilePath);
        ArgumentNullException.ThrowIfNull(bot);
        if (File.Exists(registryFilePath))
        {
            return false;
        }

        return File.Exists(_bots.Home.GetManifestPath(bot));
    }

    public BotChat? CreateChat(string botId, string? agentId = null, string? title = null, bool activate = true)
    {
        ThrowIfDisposed();
        if (_bots.Bots.Any(b => string.Equals(b.Id, botId, StringComparison.Ordinal)))
        {
            var chat = _bots.CreateChat(botId, agentId, title, activate);
            _botStore.Flush();
            SyncSnapshots();
            return chat;
        }

        BotDefinition? remoteBot;
        lock (_gate)
        {
            remoteBot = FindRemoteBotLocked(botId);
        }

        if (remoteBot is not null)
        {
            var client = ResolveRemoteClient(remoteBot.HostDeviceKey);
            if (client is not null)
            {
                _ = CreateRemoteBotChatBestEffortAsync(client, remoteBot, agentId, title);
            }
        }

        return null;
    }

    /// <summary>Explicitly closes a bot chat (#391, #413) and flushes persistence so passive operations or remote sync cannot reopen it.</summary>
    public void CloseChat(string botId, string chatId)
    {
        ThrowIfDisposed();
        var bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal));
        if (bot is not null)
        {
            _bots.CloseChat(botId, chatId);
            _botStore.Flush();
            SyncSnapshots();
        }
        else
        {
            lock (_gate)
            {
                bot = FindRemoteBotLocked(botId);
                var remoteChat = bot?.Chats.FirstOrDefault(c => string.Equals(c.Id, chatId, StringComparison.Ordinal));
                if (remoteChat is not null)
                {
                    remoteChat.IsOpen = false;
                    remoteChat.Status = BotChatStatus.Closed;
                    remoteChat.ClosedAt = _timeProvider.GetUtcNow();
                }

                if (bot is not null && string.Equals(_selectedRemoteChatId, chatId, StringComparison.Ordinal))
                {
                    _selectedRemoteChatId = ResolvePreferredChatId(bot);
                }
            }

            if (bot is not null)
            {
                SyncSnapshots();
            }
        }

        if (bot is not null && AwBotUiHelpers.IsRemote(bot))
        {
            var client = ResolveRemoteClient(bot.HostDeviceKey);
            if (client is not null)
            {
                _ = CloseRemoteBotChatBestEffortAsync(client, bot.Id, chatId);
            }
        }
    }

    private RemoteHostClient? ResolveRemoteClient(string? hostDeviceKey)
    {
        if (string.IsNullOrWhiteSpace(hostDeviceKey))
        {
            return null;
        }

        if (RemoteHostClientResolver is { } resolver)
        {
            return resolver(hostDeviceKey);
        }

        var runtime = AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<RemoteClientRuntime>() : null;
        if (runtime is null)
        {
            return null;
        }

        var trimmed = hostDeviceKey.Trim();
        if (runtime.ClientOf(trimmed) is { } direct)
        {
            return direct;
        }

        var normalized = NormalizeRemoteHostId(trimmed);
        return !string.Equals(normalized, trimmed, StringComparison.Ordinal)
            ? runtime.ClientOf(normalized)
            : null;
    }

    private static async Task CloseRemoteBotChatBestEffortAsync(RemoteHostClient client, string botId, string chatId)
    {
        try
        {
            await client.CloseBotChatAsync(botId, chatId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException
            or InvalidOperationException
            or TimeoutException
            or OperationCanceledException
            or RemoteException)
        {
            // Best-effort remote notification: local closed state is already persisted.
        }
    }

    private static async Task OpenRemoteBotChatBestEffortAsync(RemoteHostClient client, string botId, string chatId)
    {
        try
        {
            await client.OpenBotChatAsync(botId, chatId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException
            or InvalidOperationException
            or TimeoutException
            or OperationCanceledException
            or RemoteException)
        {
        }
    }

    private static async Task UpdateRemoteBotBestEffortAsync(RemoteHostClient client, UpdateBotMessage update)
    {
        try
        {
            await client.UpdateBotAsync(update, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException
            or InvalidOperationException
            or TimeoutException
            or OperationCanceledException
            or RemoteException)
        {
        }
    }

    private async Task CreateRemoteBotChatBestEffortAsync(
        RemoteHostClient client,
        BotDefinition remoteBot,
        string? agentId,
        string? title)
    {
        try
        {
            var created = await client.CreateBotChatAsync(
                new CreateBotChatMessage
                {
                    BotId = remoteBot.Id,
                    AgentId = string.IsNullOrWhiteSpace(agentId) ? remoteBot.AgentId : agentId.Trim(),
                    Title = string.IsNullOrWhiteSpace(title) ? null : title.Trim(),
                },
                CancellationToken.None).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(created.Id))
            {
                lock (_gate)
                {
                    _selectedRemoteBotId = remoteBot.Id;
                    _selectedRemoteChatId = created.Id;
                }
            }

            var hostId = NormalizeRemoteHostId(remoteBot.HostDeviceKey);
            if (!string.IsNullOrWhiteSpace(hostId))
            {
                await SyncRemoteHostBotsAsync(hostId, FormatHostDisplayName(remoteBot.HostDeviceKey), cancellationToken: CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException
            or InvalidOperationException
            or TimeoutException
            or OperationCanceledException
            or RemoteException)
        {
        }
    }

    /// <summary>
    /// Clears a bot chat's persisted session id and preview state (including Home Chat) and notifies the remote host
    /// so the host resets its ACP conversation and never replays old messages on reconnect.
    /// </summary>
    public void ClearChat(string botId, string chatId)
    {
        ThrowIfDisposed();
        var bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal));
        if (bot is not null)
        {
            _bots.ClearChat(botId, chatId);
            _botStore.Flush();
            SyncSnapshots();
        }
        else
        {
            lock (_gate)
            {
                bot = FindRemoteBotLocked(botId);
                var remoteChat = bot?.Chats.FirstOrDefault(c => string.Equals(c.Id, chatId, StringComparison.Ordinal));
                if (remoteChat is not null)
                {
                    remoteChat.SessionId = null;
                    remoteChat.AcpSessionId = null;
                }
            }

            if (bot is not null)
            {
                SyncSnapshots();
            }
        }

        if (bot is not null && AwBotUiHelpers.IsRemote(bot))
        {
            var client = ResolveRemoteClient(bot.HostDeviceKey);
            if (client is not null)
            {
                _ = ClearRemoteBotChatBestEffortAsync(client, bot.Id, chatId);
            }
        }
    }

    private static async Task ClearRemoteBotChatBestEffortAsync(RemoteHostClient client, string botId, string chatId)
    {
        try
        {
            await client.ClearBotChatAsync(botId, chatId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException
            or InvalidOperationException
            or TimeoutException
            or OperationCanceledException
            or RemoteException)
        {
            // Best-effort remote notification: local cleared state is already persisted.
        }
    }

    /// <summary>Explicit user-initiated reopen of a previously closed bot chat (#391).</summary>
    public void OpenChatExplicitly(string botId, string chatId)
    {
        ThrowIfDisposed();
        if (_bots.Bots.Any(b => string.Equals(b.Id, botId, StringComparison.Ordinal)))
        {
            lock (_gate)
            {
                _selectedRemoteBotId = null;
                _selectedRemoteChatId = null;
            }

            _bots.OpenChat(botId, chatId);
            _botStore.Flush();
            SyncSnapshots();
            return;
        }

        BotDefinition? remoteBot;
        lock (_gate)
        {
            remoteBot = FindRemoteBotLocked(botId);
            if (remoteBot is not null)
            {
                _selectedRemoteBotId = remoteBot.Id;
                _selectedRemoteChatId = chatId;
                remoteBot.ActiveChatId = chatId;
                var remoteChat = remoteBot.Chats.FirstOrDefault(c => string.Equals(c.Id, chatId, StringComparison.Ordinal));
                if (remoteChat is not null)
                {
                    remoteChat.IsOpen = true;
                    if (remoteChat.Status == BotChatStatus.Closed)
                    {
                        remoteChat.Status = BotChatStatus.Idle;
                    }

                    remoteChat.ClosedAt = null;
                }
            }
        }

        if (remoteBot is not null)
        {
            _bots.SetBotMode(true);
            SyncSnapshots();
            var client = ResolveRemoteClient(remoteBot.HostDeviceKey);
            if (client is not null)
            {
                _ = OpenRemoteBotChatBestEffortAsync(client, remoteBot.Id, chatId);
            }
        }
    }

    /// <summary>
    /// Passive attach path used by reconnecting views or dock remounts (#391).
    /// Returns <see langword="false"/> without mutating state whenever the chat is closed, ensuring passive attach
    /// never resurrects a user-closed chat.
    /// </summary>
    public bool TryPassiveAttachChat(string botId, string chatId, out ProjectItem? backingItem)
    {
        backingItem = null;
        if (_disposed || string.IsNullOrWhiteSpace(botId) || string.IsNullOrWhiteSpace(chatId))
        {
            return false;
        }

        var bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal));
        var chat = bot?.Chats.FirstOrDefault(c => string.Equals(c.Id, chatId, StringComparison.Ordinal));
        if (bot is null || chat is null || !chat.IsOpen || chat.Status == BotChatStatus.Closed)
        {
            return false;
        }

        backingItem = _bots.FindItem(chatId)
            ?? _bots.GetBackingProject(bot).Items.FirstOrDefault(i => string.Equals(i.Id, chatId, StringComparison.Ordinal));
        return backingItem is not null;
    }

    /// <summary>
    /// Returns the backing <see cref="ProjectItem"/> (including its resolved <see cref="AgentLaunchOptions"/>
    /// inherited from the Bot's saved provider/model/permission settings) for a local Bot chat (#533).
    /// </summary>
    public ProjectItem? FindBackingChatItem(string botId, string chatId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(botId) || string.IsNullOrWhiteSpace(chatId))
        {
            return null;
        }

        var bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal));
        if (bot is null)
        {
            return null;
        }

        return _bots.FindItem(chatId)
            ?? _bots.GetBackingProject(bot).Items.FirstOrDefault(i => string.Equals(i.Id, chatId, StringComparison.Ordinal));
    }

    /// <summary>
    /// Persists a per-session MCP server allowlist onto a local Bot chat and its backing item without modifying
    /// global MCP configuration (#529).
    /// </summary>
    public bool UpdateChatMcpServers(string botId, string chatId, IReadOnlyList<string>? mcpServers)
    {
        if (_disposed || string.IsNullOrWhiteSpace(botId) || string.IsNullOrWhiteSpace(chatId))
        {
            return false;
        }

        var bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal));
        var chat = bot?.Chats.FirstOrDefault(c => string.Equals(c.Id, chatId, StringComparison.Ordinal));
        if (bot is null || chat is null)
        {
            return false;
        }

        chat.McpServers = mcpServers is not null ? [.. mcpServers] : null;
        if (FindBackingChatItem(botId, chatId) is { } backing)
        {
            backing.Launch ??= new AgentLaunchOptions();
            backing.Launch.McpServers = mcpServers is not null ? [.. mcpServers] : null;
        }

        _botStore.Flush();
        SyncSnapshots();
        return true;
    }

    public BotGroupDefinition? CreateGroup(CreateBotGroupRequest request)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);
        var groups = GroupService;
        if (groups is null)
        {
            return null;
        }

        if (request.Members is null)
        {
            var (ids, members) = NameRemoteMembers(request.BotIds);
            request = request with { BotIds = ids, Members = members };
        }

        var created = groups.CreateGroup(request);
        SyncSnapshots();
        return created;
    }

    public async Task<BotGroupDefinition?> UpdateGroupAsync(UpdateBotGroupRequest request, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);
        var groups = GroupService;
        if (groups is null)
        {
            return null;
        }

        if (request.Members is null && request.BotIds is { } botIds)
        {
            var (ids, members) = NameRemoteMembers(botIds);
            request = request with { BotIds = ids, Members = members };
        }

        var updated = await groups.UpdateGroupAsync(request, cancellationToken).ConfigureAwait(false);
        DispatchSync();
        return updated;
    }

    public async Task<BotGroupThread?> CreateGroupThreadAsync(string groupId, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        var groups = GroupService;
        if (groups is null)
        {
            return null;
        }

        var thread = await groups.CreateThreadAsync(groupId, cancellationToken).ConfigureAwait(false);
        DispatchSync();
        return thread;
    }

    public async Task DeleteGroupThreadAsync(string groupId, string threadId, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        var groups = GroupService;
        if (groups is null)
        {
            return;
        }

        await groups.DeleteThreadAsync(groupId, threadId, cancellationToken).ConfigureAwait(false);
        DispatchSync();
    }

    public async Task DeleteGroupAsync(string groupId, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var groups = GroupService;
        if (groups is null)
        {
            return;
        }

        await groups.DeleteGroupAsync(groupId, cancellationToken).ConfigureAwait(false);
        DispatchSync();
    }

    public void SelectGroup(string groupId, string? threadId = null)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        _bots.SelectGroup(groupId, threadId);
        GroupService?.SelectGroup(groupId, threadId);
        SyncSnapshots();
    }

    public void OpenCalendar(string? botId = null)
    {
        ThrowIfDisposed();
        _bots.OpenCalendar(botId);
        SyncSnapshots();
    }

    public void CloseCalendar()
    {
        ThrowIfDisposed();
        _bots.CloseCalendar();
        SyncSnapshots();
    }

    public BotWorkItem? AddWorkItem(
        string botId,
        string title,
        BotWorkItemStatus status = BotWorkItemStatus.Planned,
        DateTimeOffset? startAt = null,
        DateTimeOffset? dueAt = null,
        bool isAllDay = false,
        BotWorkItemPriority priority = BotWorkItemPriority.Normal,
        int? progress = null,
        string? question = null,
        IReadOnlyList<string>? options = null,
        string? chatId = null,
        string? meta = null)
    {
        ThrowIfDisposed();
        if (FindRemoteOnlyBot(botId) is { } remote)
        {
            return AddRemoteWorkItem(remote, title, status, question, options, chatId, meta);
        }

        var item = _bots.AddWorkItem(
            botId,
            title,
            status: status,
            question: question,
            options: options,
            chatId: chatId,
            meta: meta,
            startAt: startAt,
            dueAt: dueAt,
            isAllDay: isAllDay,
            priority: priority,
            progress: progress);
        _botStore.Flush();
        SyncSnapshots();
        return item;
    }

    public BotWorkItem? UpdateWorkItem(
        string botId,
        string itemId,
        string? title = null,
        BotWorkItemStatus? status = null,
        string? question = null,
        bool updateQuestion = false,
        DateTimeOffset? startAt = null,
        bool updateStartAt = false,
        DateTimeOffset? dueAt = null,
        bool updateDueAt = false,
        bool? isAllDay = null,
        BotWorkItemPriority? priority = null,
        int? progress = null,
        bool updateProgress = false)
    {
        ThrowIfDisposed();
        if (FindRemoteOnlyBot(botId) is { } remote)
        {
            return UpdateRemoteWorkItem(remote, itemId, title, status, question, updateQuestion);
        }

        var updated = _bots.UpdateWorkItem(
            botId,
            itemId,
            title: title,
            status: status,
            question: question,
            updateQuestion: updateQuestion,
            startAt: startAt,
            updateStartAt: updateStartAt,
            dueAt: dueAt,
            updateDueAt: updateDueAt,
            isAllDay: isAllDay,
            priority: priority,
            progress: progress,
            updateProgress: updateProgress);
        if (updated is not null)
        {
            _botStore.Flush();
            SyncSnapshots();
        }

        return updated;
    }

    public BotWorkItem? SetWorkItemStatus(string botId, string itemId, BotWorkItemStatus status)
    {
        ThrowIfDisposed();
        if (FindRemoteOnlyBot(botId) is { } remote)
        {
            return UpdateRemoteWorkItem(remote, itemId, title: null, status, question: null, updateQuestion: false);
        }

        var updated = _bots.SetWorkItemStatus(botId, itemId, status);
        _botStore.Flush();
        SyncSnapshots();
        return updated;
    }

    public bool DeleteWorkItem(string botId, string itemId)
    {
        ThrowIfDisposed();
        if (FindRemoteOnlyBot(botId) is { } remote)
        {
            return SendToHost(remote, client => client.DeleteBotItemAsync(botId, itemId));
        }

        var removed = _bots.DeleteWorkItem(botId, itemId);
        if (removed)
        {
            _botStore.Flush();
            SyncSnapshots();
        }

        return removed;
    }

    /// <summary>Adds or updates a <see cref="BotSchedule"/> on <paramref name="botId"/> and refreshes calendar projections.</summary>
    public bool UpsertSchedule(string botId, BotSchedule schedule)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(botId);
        ArgumentNullException.ThrowIfNull(schedule);

        var changed = _bots.MutateSchedules(botId, schedules =>
        {
            var idx = schedules.FindIndex(s => string.Equals(s.Id, schedule.Id, StringComparison.Ordinal));
            if (idx >= 0)
            {
                schedules[idx] = schedule;
            }
            else
            {
                schedules.Add(schedule);
            }

            return true;
        });

        if (changed)
        {
            _botStore.Flush();
            SyncSnapshots();
        }

        return changed;
    }

    public bool SetScheduleEnabled(string botId, string scheduleId, bool enabled)
    {
        ThrowIfDisposed();
        if (Scheduler is { } scheduler)
        {
            var schedule = _bots.Bots.FirstOrDefault(b => b.Id == botId)?.Schedules.FirstOrDefault(s => s.Id == scheduleId);
            if (schedule is null || schedule.Enabled == enabled) return false;

            // Built-ins are derived from bot settings. Editing just the schedule would be undone on the next settings change.
            scheduler.SetEnabled(botId, scheduleId, enabled);
            _botStore.Flush();
            SyncSnapshots();
            return true;
        }

        var changed = _bots.MutateSchedules(botId, schedules =>
        {
            var target = schedules.FirstOrDefault(s => string.Equals(s.Id, scheduleId, StringComparison.Ordinal));
            if (target is null || target.Enabled == enabled)
            {
                return false;
            }

            target.Enabled = enabled;
            return true;
        });

        if (changed)
        {
            _botStore.Flush();
            SyncSnapshots();
        }

        return changed;
    }

    public BotSchedule CreateSchedule(
        string botId,
        string prompt,
        string? cron,
        DateTimeOffset? runAt,
        string? title = null,
        string? deliverToChannel = null,
        string? workItemId = null)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(botId);

        BotSchedule created;
        if (Scheduler is { } scheduler)
        {
            created = scheduler.Create(
                botId,
                prompt,
                cron,
                runAt,
                title: title,
                createdBy: "user",
                deliverToChannel: deliverToChannel,
                workItemId: workItemId);
            _botStore.Flush();
            SyncSnapshots();
            return created;
        }

        var now = _timeProvider.GetUtcNow();
        var hasCron = !string.IsNullOrWhiteSpace(cron);
        if (hasCron && !CronExpression.TryParse(cron, out _))
        {
            throw new ArgumentException($"'{cron}' is not a valid 5-field cron expression.");
        }

        created = new BotSchedule
        {
            Kind = BotScheduleKinds.Custom,
            Title = string.IsNullOrWhiteSpace(title) ? null : title.Trim(),
            Prompt = prompt.Trim(),
            Cron = hasCron ? cron!.Trim() : null,
            RunAt = hasCron ? null : runAt,
            DeliverToChannel = string.IsNullOrWhiteSpace(deliverToChannel) ? null : deliverToChannel.Trim(),
            WorkItemId = string.IsNullOrWhiteSpace(workItemId) ? null : workItemId.Trim(),
            CreatedBy = "user",
            CreatedAt = now,
            Enabled = true,
        };
        created.NextRunAt = BotScheduler.ComputeNext(created, now, _timeProvider.LocalTimeZone);
        UpsertSchedule(botId, created);
        return created;
    }

    public BotSchedule UpdateSchedule(
        string botId,
        string scheduleId,
        string? title,
        string prompt,
        string? cron,
        DateTimeOffset? runAt,
        bool enabled,
        string? deliverToChannel = null)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(botId);
        ArgumentException.ThrowIfNullOrWhiteSpace(scheduleId);

        if (Scheduler is { } scheduler)
        {
            var hasCron = !string.IsNullOrWhiteSpace(cron);
            var updated = scheduler.Update(
                botId,
                scheduleId,
                title: title,
                updateTitle: true,
                prompt: prompt,
                cron: hasCron ? cron!.Trim() : null,
                updateCron: true,
                runAt: hasCron ? null : runAt,
                updateRunAt: true,
                enabled: enabled,
                deliverToChannel: deliverToChannel,
                updateDeliverToChannel: deliverToChannel is not null);
            _botStore.Flush();
            SyncSnapshots();
            return updated;
        }

        var now = _timeProvider.GetUtcNow();
        BotSchedule? result = null;
        var changed = _bots.MutateSchedules(botId, list =>
        {
            var target = list.FirstOrDefault(s => string.Equals(s.Id, scheduleId, StringComparison.Ordinal));
            if (target is null)
            {
                return false;
            }

            target.Title = string.IsNullOrWhiteSpace(title) ? null : title.Trim();
            target.Prompt = prompt.Trim();
            var hasCron = !string.IsNullOrWhiteSpace(cron);
            target.Cron = hasCron ? cron!.Trim() : null;
            target.RunAt = hasCron ? null : runAt;
            target.Enabled = enabled;
            if (deliverToChannel is not null)
            {
                target.DeliverToChannel = string.IsNullOrWhiteSpace(deliverToChannel) ? null : deliverToChannel.Trim();
            }

            target.NextRunAt = enabled ? BotScheduler.ComputeNext(target, now, _timeProvider.LocalTimeZone) : null;
            result = target;
            return true;
        });

        if (changed)
        {
            _botStore.Flush();
            SyncSnapshots();
        }

        return result ?? throw new ArgumentException($"Schedule '{scheduleId}' not found.");
    }

    public async Task<bool> RunScheduleNowAsync(string botId, string scheduleId)
    {
        ThrowIfDisposed();
        if (Scheduler is { } scheduler)
        {
            var ok = await scheduler.RunNowAsync(botId, scheduleId).ConfigureAwait(false);
            _botStore.Flush();
            SyncSnapshots();
            return ok;
        }

        var now = _timeProvider.GetUtcNow();
        var ran = _bots.MutateSchedules(botId, list =>
        {
            var target = list.FirstOrDefault(s => string.Equals(s.Id, scheduleId, StringComparison.Ordinal));
            if (target is null)
            {
                return false;
            }

            target.LastRunAt = now;
            target.LastRunStatus = BotScheduleRunStatus.Sent;
            target.LastRunError = null;
            target.RunCount++;
            target.RecentRuns.Add(new BotScheduleRunRecord
            {
                ScheduledAt = now,
                ExecutedAt = now,
                Status = BotScheduleRunStatus.Sent,
            });
            if (target.RecentRuns.Count > BotScheduler.MaxRecentRuns)
            {
                target.RecentRuns.RemoveRange(0, target.RecentRuns.Count - BotScheduler.MaxRecentRuns);
            }

            return true;
        });

        if (ran)
        {
            _botStore.Flush();
            SyncSnapshots();
        }

        return ran;
    }

    public bool RemoveSchedule(string botId, string scheduleId)
    {
        ThrowIfDisposed();
        var changed = Scheduler is { } scheduler
            ? scheduler.Delete(botId, scheduleId)
            : _bots.MutateSchedules(botId, schedules =>
                schedules.RemoveAll(s => string.Equals(s.Id, scheduleId, StringComparison.Ordinal)) > 0);

        if (changed)
        {
            _botStore.Flush();
            SyncSnapshots();
        }

        return changed;
    }

    // ---------------------------------------------------------------- Channels runtime & ISecretStore

    public BotChannelBinding? FindChannelBinding(string? botId, string? bindingId)
    {
        if (string.IsNullOrWhiteSpace(bindingId))
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(botId))
        {
            var bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal)) ?? FindRemoteOnlyBot(botId);
            return bot?.Channels.FirstOrDefault(c => string.Equals(c.Id, bindingId, StringComparison.Ordinal));
        }

        foreach (var bot in _bots.Bots)
        {
            var match = bot.Channels.FirstOrDefault(c => string.Equals(c.Id, bindingId, StringComparison.Ordinal));
            if (match is not null)
            {
                return match;
            }
        }

        return FindRemoteChannelOwner(bindingId)?.Channels.FirstOrDefault(c => string.Equals(c.Id, bindingId, StringComparison.Ordinal));
    }

    public async Task<AwChannelVerifyResult> VerifyChannelCredentialsAsync(
        string providerId,
        IReadOnlyDictionary<string, string> credentials,
        string? botId = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var runtime = ChannelRuntime;
        if (botId is not null && FindRemoteOnlyBot(botId) is { } remote)
        {
            var remoteProvider = runtime?.FindProvider(providerId)?.ProviderId ?? providerId;
            return await VerifyRemoteChannelAsync(remote, remoteProvider, credentials, cancellationToken).ConfigureAwait(false);
        }

        if (runtime is null)
        {
            return new AwChannelVerifyResult(Ok: true);
        }

        try
        {
            var payload = new JsonObject();
            foreach (var (key, value) in credentials)
            {
                if (!string.IsNullOrWhiteSpace(key))
                {
                    payload[key] = value.Trim();
                }
            }

            var res = await runtime.VerifyCredentialsAsync(providerId, payload, cancellationToken).ConfigureAwait(false);
            var ok = res["ok"]?.GetValue<bool>() ?? false;
            var accountObj = res["account"] as JsonObject;
            var accountId = accountObj?["handle"]?.GetValue<string>()
                ?? accountObj?["id"]?.GetValue<string>()
                ?? res["accountId"]?.GetValue<string>();
            var displayName = accountObj?["name"]?.GetValue<string>()
                ?? res["displayName"]?.GetValue<string>();
            var error = res["error"]?.GetValue<string>();
            return new AwChannelVerifyResult(ok, accountId, displayName, error);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new AwChannelVerifyResult(Ok: false, Error: ex.Message);
        }
    }

    public async Task<AwChannelQrSession> StartChannelQrLoginAsync(
        string providerId,
        string? botId = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var runtime = ChannelRuntime;
        if (botId is not null && FindRemoteOnlyBot(botId) is { } remote)
        {
            var remoteProvider = runtime?.FindProvider(providerId)?.ProviderId ?? providerId;
            return await StartRemoteChannelQrAsync(remote, remoteProvider, cancellationToken).ConfigureAwait(false);
        }

        if (runtime is null)
        {
            return new AwChannelQrSession(string.Empty, string.Empty, 0, "Channel runtime is unavailable.");
        }

        try
        {
            var res = await runtime.StartQrLoginAsync(providerId, cancellationToken).ConfigureAwait(false);
            var sessionId = res["sessionId"]?.GetValue<string>() ?? string.Empty;
            var qrUrl = res["qrUrl"]?.GetValue<string>() ?? res["qrText"]?.GetValue<string>() ?? string.Empty;
            var expiresIn = res["expiresInSec"]?.GetValue<int>() ?? 180;
            var error = res["error"]?.GetValue<string>();
            return new AwChannelQrSession(sessionId, qrUrl, expiresIn, error);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new AwChannelQrSession(string.Empty, string.Empty, 0, ex.Message);
        }
    }

    public async Task<AwChannelQrPollResult> PollChannelQrLoginAsync(
        string providerId,
        string sessionId,
        string? botId = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var runtime = ChannelRuntime;
        if (botId is not null && FindRemoteOnlyBot(botId) is { } remote)
        {
            var remoteProvider = runtime?.FindProvider(providerId)?.ProviderId ?? providerId;
            return await PollRemoteChannelQrAsync(remote, remoteProvider, sessionId, cancellationToken).ConfigureAwait(false);
        }

        if (runtime is null)
        {
            return new AwChannelQrPollResult("failed", Message: "Channel runtime is unavailable.");
        }

        try
        {
            var poll = await runtime.PollQrLoginAsync(providerId, sessionId, cancellationToken).ConfigureAwait(false);
            var state = (poll["state"]?.GetValue<string>() ?? "waiting").ToLowerInvariant();
            var message = poll["message"]?.GetValue<string>();
            var creds = new Dictionary<string, string>(StringComparer.Ordinal);
            if (poll["credentials"] is JsonObject credsObj)
            {
                foreach (var (k, v) in credsObj)
                {
                    if (v is JsonValue jv && jv.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
                    {
                        creds[k] = s;
                    }
                }
            }

            var token = poll["token"]?.GetValue<string>() ?? poll["botToken"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(token) && !creds.ContainsKey("token"))
            {
                creds["token"] = token;
            }

            string? accountId;
            string? displayName = null;
            if (poll["account"] is JsonObject accObj)
            {
                accountId = accObj["handle"]?.GetValue<string>() ?? accObj["id"]?.GetValue<string>();
                displayName = accObj["name"]?.GetValue<string>();
            }
            else
            {
                accountId = poll["accountId"]?.GetValue<string>();
            }

            ChannelIdentity? owner = null;
            if (poll["owner"] is JsonObject ownerObj && ownerObj["id"]?.GetValue<string>() is { Length: > 0 } ownerId)
            {
                owner = new ChannelIdentity
                {
                    Id = ownerId.Trim(),
                    Name = ownerObj["name"]?.GetValue<string>() ?? ownerId.Trim(),
                };
            }

            return new AwChannelQrPollResult(state, accountId, displayName, message, creds, owner);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new AwChannelQrPollResult("failed", Message: ex.Message);
        }
    }

    public async Task<AwCreatedChannelResult> CreateChannelAsync(
        string botId,
        string providerId,
        string displayName,
        string streamMode,
        string groupPolicy,
        string permissionMode,
        IReadOnlyDictionary<string, string> credentials,
        string? accountId = null,
        ChannelIdentity? owner = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(botId);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);

        var runtime = ChannelRuntime;
        var provider = runtime?.FindProvider(providerId);
        var resolvedProviderId = provider?.ProviderId ?? providerId.Trim();
        if (FindRemoteOnlyBot(botId) is { } remote)
        {
            var request = new CreateBotChannelMessage
            {
                BotId = botId,
                ProviderId = resolvedProviderId,
                DisplayName = displayName,
                AccountId = accountId,
                Permission = permissionMode,
                GroupPolicy = groupPolicy,
                StreamMode = streamMode,
                Owner = owner is { Id.Length: > 0 }
                    ? new BotChannelIdentityMessage { Id = owner.Id, Name = owner.Name, Handle = owner.Handle }
                    : null,
                Credentials = new(credentials, StringComparer.Ordinal),
            };
            return await CreateRemoteChannelAsync(remote, request, cancellationToken).ConfigureAwait(false);
        }

        var binding = new BotChannelBinding
        {
            ProviderId = resolvedProviderId,
            DisplayName = string.IsNullOrWhiteSpace(displayName)
                ? provider?.Title ?? AwBotUiHelpers.FormatChannelPlatformTitle(providerId)
                : displayName.Trim(),
            AccountId = string.IsNullOrWhiteSpace(accountId) ? null : accountId.Trim(),
            Enabled = true,
            Permission = ChannelPermissions.Normalize(permissionMode),
            Access = new ChannelAccess
            {
                GroupPolicy = ChannelGroupPolicies.Normalize(groupPolicy),
            },
            Delivery = new ChannelDelivery
            {
                StreamMode = ChannelStreamModes.Normalize(streamMode),
            },
        };

        if (owner is { Id.Length: > 0 })
        {
            binding.Access.Owners.Add(owner);
        }

        var cleanedSecrets = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in credentials)
        {
            if (!string.IsNullOrWhiteSpace(k) && !string.IsNullOrWhiteSpace(v))
            {
                cleanedSecrets[k.Trim()] = v.Trim();
            }
        }

        if (cleanedSecrets.Count > 0)
        {
            if (runtime is not null)
            {
                await runtime.SaveCredentialsAsync(binding.Id, cleanedSecrets, cancellationToken).ConfigureAwait(false);
            }
            else if (SecretStore is { } secrets)
            {
                await JsonBotChannelStore.SaveCredentialsBundleAsync(secrets, binding.Id, cleanedSecrets, cancellationToken).ConfigureAwait(false);
            }
        }

        _bots.MutateChannels(botId, list =>
        {
            list.Add(binding);
            return true;
        });

        var pairingCode = string.Empty;
        string? pairingDeepLink = null;
        var isPaired = binding.Access.Owners.Count > 0;
        if (!isPaired)
        {
            ChannelPendingRequest? pairingReq = null;
            if (runtime is not null)
            {
                pairingReq = runtime.CreateHostPairingCode(botId, binding.Id);
            }
            else
            {
                _bots.MutateChannels(botId, list =>
                {
                    var target = list.FirstOrDefault(c => string.Equals(c.Id, binding.Id, StringComparison.Ordinal));
                    if (target is null)
                    {
                        return false;
                    }

                    pairingReq = ChannelPairingManager.CreateHostIssuedCode(target.Access, _timeProvider.GetUtcNow());
                    return true;
                });
            }

            pairingCode = pairingReq?.Code ?? string.Empty;
            pairingDeepLink = BuildPairingDeepLink(resolvedProviderId, binding.AccountId, pairingCode);
        }

        _botStore.Flush();

        if (runtime is not null)
        {
            _ = EnsureChannelRuntimeAndRestartAsync(runtime, binding.Id);
        }

        SyncSnapshots();

        var bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal));
        var entry = ProjectChannel(bot, binding);
        return new AwCreatedChannelResult(entry, pairingCode, pairingDeepLink, isPaired);
    }

    public async Task<bool> UpdateChannelAsync(
        string botId,
        string bindingId,
        Action<BotChannelBinding> mutate,
        bool restartRuntime = false,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(botId);
        ArgumentException.ThrowIfNullOrWhiteSpace(bindingId);
        ArgumentNullException.ThrowIfNull(mutate);
        if (FindRemoteOnlyBot(botId) is { } remote)
        {
            return await UpdateRemoteChannelAsync(remote, bindingId, mutate, cancellationToken).ConfigureAwait(false);
        }

        var changed = _bots.MutateChannels(botId, list =>
        {
            var target = list.FirstOrDefault(c => string.Equals(c.Id, bindingId, StringComparison.Ordinal));
            if (target is null)
            {
                return false;
            }

            mutate(target);
            return true;
        });

        if (changed)
        {
            _botStore.Flush();
            if (restartRuntime && ChannelRuntime is { } runtime)
            {
                await EnsureChannelRuntimeAndRestartAsync(runtime, bindingId, cancellationToken).ConfigureAwait(false);
            }

            SyncSnapshots();
        }

        return changed;
    }

    public async Task ReconnectChannelAsync(string bindingId, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(bindingId);
        if (FindRemoteChannelOwner(bindingId) is { } remote && FindRemoteOnlyBot(remote.Id) is not null)
        {
            SendToHost(remote, client => client.ReconnectBotChannelAsync(remote.Id, bindingId, cancellationToken));
            return;
        }

        if (ChannelRuntime is { } runtime)
        {
            await runtime.RestartChannelAsync(bindingId, cancellationToken).ConfigureAwait(false);
        }

        SyncSnapshots();
    }

    public async Task<bool> DeleteChannelAsync(
        string botId,
        string bindingId,
        string? providerId = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(botId);
        ArgumentException.ThrowIfNullOrWhiteSpace(bindingId);

        if (FindRemoteOnlyBot(botId) is { } remote)
        {
            return SendToHost(remote, client => client.RemoveBotChannelAsync(botId, bindingId, cancellationToken));
        }

        var existingProviderId = providerId ?? FindChannelBinding(botId, bindingId)?.ProviderId;
        var changed = _bots.MutateChannels(botId, list =>
            list.RemoveAll(c => string.Equals(c.Id, bindingId, StringComparison.Ordinal)) > 0);

        if (ChannelRuntime is { } runtime)
        {
            await runtime.CleanupBindingAsync(bindingId, existingProviderId, cancellationToken).ConfigureAwait(false);
        }
        else if (SecretStore is { } secrets)
        {
            await JsonBotChannelStore.DeleteCredentialsBundleAsync(secrets, bindingId, cancellationToken).ConfigureAwait(false);
        }

        if (changed)
        {
            _botStore.Flush();
            SyncSnapshots();
        }

        return changed;
    }

    public ChannelPendingRequest? CreateChannelPairingCode(string botId, string bindingId)
    {
        ThrowIfDisposed();
        if (FindRemoteOnlyBot(botId) is not null)
        {
            // Only the host can issue a code for an existing channel, and the protocol has no request for it.
            return null;
        }

        if (ChannelRuntime is { } runtime)
        {
            var code = runtime.CreateHostPairingCode(botId, bindingId);
            _botStore.Flush();
            SyncSnapshots();
            return code;
        }

        ChannelPendingRequest? created = null;
        var changed = _bots.MutateChannels(botId, list =>
        {
            var target = list.FirstOrDefault(c => string.Equals(c.Id, bindingId, StringComparison.Ordinal));
            if (target is null)
            {
                return false;
            }

            created = ChannelPairingManager.CreateHostIssuedCode(target.Access, _timeProvider.GetUtcNow());
            return true;
        });

        if (changed)
        {
            _botStore.Flush();
            SyncSnapshots();
        }

        return created;
    }

    public bool ApproveChannelPendingRequest(string botId, string bindingId, string code, bool asOwner = false)
    {
        ThrowIfDisposed();
        if (FindRemoteOnlyBot(botId) is { } remote)
        {
            return DecideRemotePairing(remote, bindingId, code, approve: true, asOwner);
        }

        var ok = ChannelRuntime is { } runtime
            ? runtime.ApprovePendingRequest(botId, bindingId, code, asOwner)
            : _bots.MutateChannels(botId, list =>
            {
                var target = list.FirstOrDefault(c => string.Equals(c.Id, bindingId, StringComparison.Ordinal));
                var req = target?.Access.PendingRequests.FirstOrDefault(r => string.Equals(r.Code, code, StringComparison.OrdinalIgnoreCase));
                if (target is null || req is null)
                {
                    return false;
                }

                target.Access.PendingRequests.Remove(req);
                if (!string.IsNullOrWhiteSpace(req.Sender.Id))
                {
                    if (asOwner || target.Access.Owners.Count == 0)
                    {
                        if (!target.Access.IsOwner(req.Sender.Id))
                        {
                            target.Access.Owners.Add(req.Sender);
                        }
                    }
                    else if (!target.Access.IsAllowed(req.Sender.Id))
                    {
                        target.Access.Allowed.Add(req.Sender);
                    }
                }

                return true;
            });

        if (ok)
        {
            _botStore.Flush();
            SyncSnapshots();
        }

        return ok;
    }

    public bool RejectChannelPendingRequest(string botId, string bindingId, string code)
    {
        ThrowIfDisposed();
        if (FindRemoteOnlyBot(botId) is { } remote)
        {
            return DecideRemotePairing(remote, bindingId, code, approve: false, asOwner: false);
        }

        var ok = ChannelRuntime is { } runtime
            ? runtime.RejectPendingRequest(botId, bindingId, code)
            : _bots.MutateChannels(botId, list =>
            {
                var target = list.FirstOrDefault(c => string.Equals(c.Id, bindingId, StringComparison.Ordinal));
                return target is not null
                    && target.Access.PendingRequests.RemoveAll(r => string.Equals(r.Code, code, StringComparison.OrdinalIgnoreCase)) > 0;
            });

        if (ok)
        {
            _botStore.Flush();
            SyncSnapshots();
        }

        return ok;
    }

    // ---------------------------------------------------------------- Bot Share & Import via BotShareCodec

    public BotShareBundle? ExportShareBundle(string botId, bool includeMemory = false, string? setupNotes = null)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(botId))
        {
            return null;
        }

        var bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal));
        if (bot is null)
        {
            // The host builds the link for its own Bots; it carries neither memory nor notes typed here.
            string? link;
            lock (_gate)
            {
                _remoteShareLinks.TryGetValue(botId, out link);
            }

            return DecodeShareBundle(link).Bundle;
        }

        if (setupNotes is not null)
        {
            var trimmed = string.IsNullOrWhiteSpace(setupNotes) ? null : setupNotes.Trim();
            if (!string.Equals(bot.SetupNotes, trimmed, StringComparison.Ordinal))
            {
                _bots.UpdateBotSettings(bot.Id, target => target.SetupNotes = trimmed);
                _botStore.Flush();
            }
        }

        var payload = BotShareCodec.BuildPayload(bot, _bots.Home, includeMemory);
        var shareUri = BotShareCodec.Encode(payload);
        var json = JsonSerializer.Serialize(payload, OctopusJsonContext.FileTypeInfo<BotSharePayload>());
        var findings = _bots.Home.RunSecurityCheck(bot, includeMemory);
        var soulLines = _bots.Home.CountSoulLines(bot);
        var skillCount = _bots.Home.CountSkillEntries(bot);
        var connectorCount = payload.Connectors.Count;

        return new BotShareBundle(
            Payload: payload,
            ShareUri: shareUri,
            Json: json,
            SecurityFindings: findings,
            SoulLineCount: soulLines,
            SkillCount: skillCount,
            ConnectorCount: connectorCount,
            HasMemory: !string.IsNullOrWhiteSpace(payload.MemoryMarkdown));
    }

    public (BotShareBundle? Bundle, string? Error) PreviewImport(string rawInputOrFilePath) =>
        DecodeShareBundle(rawInputOrFilePath);

    public static (BotShareBundle? Bundle, string? Error) DecodeShareBundle(string? rawInputOrFilePath)
    {
        if (string.IsNullOrWhiteSpace(rawInputOrFilePath))
        {
            return (null, "Share link or JSON file path is empty.");
        }

        var trimmed = rawInputOrFilePath.Trim();
        BotSharePayload? payload;
        if (trimmed.StartsWith("octopus://", StringComparison.OrdinalIgnoreCase))
        {
            if (!BotShareCodec.TryDecodeString(trimmed, out payload, out var decodeError) || payload is null)
            {
                return (null, decodeError ?? "Invalid octopus://bot/import link.");
            }
        }
        else
        {
            var jsonText = trimmed;
            if (!trimmed.StartsWith('{') && File.Exists(trimmed))
            {
                try
                {
                    jsonText = File.ReadAllText(trimmed, Encoding.UTF8).Trim();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return (null, ex.Message);
                }
            }

            if (jsonText.StartsWith("octopus://", StringComparison.OrdinalIgnoreCase))
            {
                if (!BotShareCodec.TryDecodeString(jsonText, out payload, out var decodeError) || payload is null)
                {
                    return (null, decodeError ?? "Invalid octopus://bot/import link.");
                }
            }
            else
            {
                try
                {
                    payload = JsonSerializer.Deserialize(jsonText, OctopusJsonContext.FileTypeInfo<BotSharePayload>());
                }
                catch (JsonException ex)
                {
                    return (null, ex.Message);
                }

                if (payload is null || string.IsNullOrWhiteSpace(payload.Name))
                {
                    return (null, "Invalid Bot bundle JSON.");
                }
            }
        }

        var shareUri = BotShareCodec.Encode(payload);
        var json = JsonSerializer.Serialize(payload, OctopusJsonContext.FileTypeInfo<BotSharePayload>());
        var findings = BotShareCodec.ScanPayloadForSecrets(payload);
        var soulLines = string.IsNullOrWhiteSpace(payload.SoulMarkdown)
            ? 0
            : payload.SoulMarkdown.Split('\n').Count(static l => !string.IsNullOrWhiteSpace(l));
        return (new BotShareBundle(
            Payload: payload,
            ShareUri: shareUri,
            Json: json,
            SecurityFindings: findings,
            SoulLineCount: soulLines,
            SkillCount: 0,
            ConnectorCount: payload.Connectors.Count,
            HasMemory: !string.IsNullOrWhiteSpace(payload.MemoryMarkdown)), null);
    }

    public BotDefinition CommitImport(BotShareBundle bundle, string hostDeviceKey = "local")
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(bundle);
        var imported = _bots.ImportBot(bundle.Payload, hostDeviceKey);
        _botStore.Flush();
        SyncSnapshots();
        return imported;
    }

    /// <summary>
    /// Normalizes a host device key such as <c>remote:&lt;id&gt;</c>, <c>cloud:&lt;id&gt;</c>, or <c>host:&lt;id&gt;</c>
    /// into its bare host id.
    /// </summary>
    public static string NormalizeRemoteHostId(string? hostDeviceKey)
    {
        if (string.IsNullOrWhiteSpace(hostDeviceKey))
        {
            return string.Empty;
        }

        var trimmed = hostDeviceKey.Trim();
        if (trimmed.StartsWith("remote:", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed["remote:".Length..];
        }

        if (trimmed.StartsWith("cloud:", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed["cloud:".Length..];
        }

        if (trimmed.StartsWith("host:", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed["host:".Length..];
        }

        return trimmed;
    }

    /// <summary>Returns true when <paramref name="deviceKey"/> identifies a paired remote or Octopus Cloud host rather than local or SSH.</summary>
    public static bool IsRemoteDeviceKey(string? deviceKey)
    {
        if (string.IsNullOrWhiteSpace(deviceKey))
        {
            return false;
        }

        var trimmed = deviceKey.Trim();
        return !string.Equals(trimmed, "local", StringComparison.OrdinalIgnoreCase)
            && !trimmed.StartsWith("ssh:", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Returns a user-friendly display name for a bot's host device key.</summary>
    public string FormatHostDisplayName(string? hostDeviceKey)
    {
        if (string.IsNullOrWhiteSpace(hostDeviceKey) || string.Equals(hostDeviceKey.Trim(), "local", StringComparison.OrdinalIgnoreCase))
        {
            return AwBotUiHelpers.L(AppLangResourceKind.DeviceSectionLocal);
        }

        var normalized = NormalizeRemoteHostId(hostDeviceKey);
        if (!string.IsNullOrWhiteSpace(normalized))
        {
            var synced = RemoteHostSyncStates.FirstOrDefault(s => string.Equals(s.HostId, normalized, StringComparison.Ordinal));
            if (synced is not null && !string.IsNullOrWhiteSpace(synced.HostName))
            {
                return synced.HostName;
            }

            var resolved = RemoteHostDisplayNameResolver?.Invoke(hostDeviceKey);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                return resolved;
            }

            if (_sidebarState is not null)
            {
                var device = _sidebarState.Devices.FirstOrDefault(d =>
                    string.Equals(NormalizeRemoteHostId(d.Id), normalized, StringComparison.Ordinal));
                if (device is not null && !string.IsNullOrWhiteSpace(device.Name))
                {
                    return device.Name;
                }
            }
        }

        return AwBotUiHelpers.FormatHostLabel(hostDeviceKey);
    }

    /// <summary>Returns true when <paramref name="bot"/> belongs to the currently active remote or Octopus Cloud host.</summary>
    public bool MatchesActiveRemoteHost(BotDefinition? bot) =>
        bot is not null
        && AwBotUiHelpers.IsRemote(bot)
        && ActiveRemoteHostId is { Length: > 0 } activeHostId
        && string.Equals(NormalizeRemoteHostId(bot.HostDeviceKey), activeHostId, StringComparison.Ordinal);

    /// <summary>Updates the currently selected host device context so Bots views reflect active remote/cloud device switches.</summary>
    public void SetActiveDevice(string? deviceKey, string? hostDisplayName = null, bool isCloud = false)
    {
        if (_disposed)
        {
            return;
        }

        var normalizedKey = string.IsNullOrWhiteSpace(deviceKey) ? "local" : deviceKey.Trim();
        lock (_gate)
        {
            _currentDeviceKey = normalizedKey;
            if (IsRemoteDeviceKey(normalizedKey))
            {
                var hostId = NormalizeRemoteHostId(normalizedKey);
                _activeRemoteHostName = !string.IsNullOrWhiteSpace(hostDisplayName)
                    ? hostDisplayName.Trim()
                    : (_remoteHostSyncStates.TryGetValue(hostId, out var existing) ? existing.HostName : null);
                _activeRemoteHostIsCloud = isCloud
                    || (_remoteHostSyncStates.TryGetValue(hostId, out var existingCloud) && existingCloud.IsCloud);

                var hostBots = _remoteBotsByHost.TryGetValue(hostId, out var list) ? list : null;
                var currentRemoteMatch = !string.IsNullOrWhiteSpace(_selectedRemoteBotId) && hostBots is not null
                    ? hostBots.FirstOrDefault(b => string.Equals(b.Id, _selectedRemoteBotId, StringComparison.Ordinal))
                    : null;
                var nextRemoteBot = currentRemoteMatch ?? hostBots?.FirstOrDefault();
                _selectedRemoteBotId = nextRemoteBot?.Id;
                _selectedRemoteChatId = nextRemoteBot is not null ? ResolvePreferredChatId(nextRemoteBot) : null;
            }
            else
            {
                _activeRemoteHostName = null;
                _activeRemoteHostIsCloud = false;
                _selectedRemoteBotId = null;
                _selectedRemoteChatId = null;
            }
        }

        DispatchSync();
    }

    /// <summary>Returns true when <paramref name="hostId"/> has already synced or is currently syncing its remote bots.</summary>
    public bool HasSyncedOrSyncingRemoteHost(string hostId)
    {
        var normalized = NormalizeRemoteHostId(hostId);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return false;
        }

        lock (_gate)
        {
            // A failed refresh keeps HasSynced from the sync before it; the host must still be asked again once it is back (#476).
            return _remoteHostSyncStates.TryGetValue(normalized, out var state)
                && (state.IsSyncing || (state.HasSynced && string.IsNullOrWhiteSpace(state.Error)));
        }
    }

    /// <summary>
    /// Applies a fresh snapshot of remote <see cref="BotMessage"/> entries for <paramref name="hostId"/>
    /// without persisting them to local <c>bots.json</c>.
    /// </summary>
    public void ApplyRemoteHostBots(
        string hostId,
        IReadOnlyList<BotMessage> messages,
        string? hostDisplayName = null,
        bool isCloud = false)
    {
        if (_disposed)
        {
            return;
        }

        ArgumentNullException.ThrowIfNull(messages);
        var normalizedHostId = NormalizeRemoteHostId(hostId);
        if (string.IsNullOrWhiteSpace(normalizedHostId))
        {
            return;
        }

        var resolvedName = ResolveFriendlyHostName(normalizedHostId, hostDisplayName);
        var now = _timeProvider.GetUtcNow();

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            var previousById = _remoteBotsByHost.TryGetValue(normalizedHostId, out var existingBots)
                ? existingBots.ToDictionary(static b => b.Id, StringComparer.Ordinal)
                : new Dictionary<string, BotDefinition>(StringComparer.Ordinal);

            var mapped = new List<BotDefinition>(messages.Count);
            foreach (var message in messages)
            {
                if (message is null || string.IsNullOrWhiteSpace(message.Id))
                {
                    continue;
                }

                previousById.TryGetValue(message.Id, out var previous);
                mapped.Add(MapRemoteBot(normalizedHostId, message, previous));
                if (message.ShareLink is { Length: > 0 } link)
                {
                    _remoteShareLinks[message.Id] = link;
                }
            }

            var resolvedIsCloud = isCloud
                || (_remoteHostSyncStates.TryGetValue(normalizedHostId, out var prevState) && prevState.IsCloud);

            _remoteBotsByHost[normalizedHostId] = mapped;
            _remoteHostSyncStates[normalizedHostId] = new AwRemoteBotSyncState(
                HostId: normalizedHostId,
                HostName: resolvedName,
                IsCloud: resolvedIsCloud,
                IsSyncing: false,
                HasSynced: true,
                BotCount: mapped.Count,
                Error: null,
                LastSyncedAt: now);

            if (string.Equals(NormalizeRemoteHostId(_currentDeviceKey), normalizedHostId, StringComparison.Ordinal))
            {
                _activeRemoteHostName = resolvedName;
                _activeRemoteHostIsCloud = resolvedIsCloud;
            }
        }

        DispatchSync();
    }

    /// <summary>Records a visible sync error for <paramref name="hostId"/> so the Bots panel surfaces an error and Retry action.</summary>
    public void ReportRemoteHostSyncError(string hostId, string? hostDisplayName, bool isCloud, string error)
    {
        if (_disposed)
        {
            return;
        }

        var normalizedHostId = NormalizeRemoteHostId(hostId);
        if (string.IsNullOrWhiteSpace(normalizedHostId))
        {
            return;
        }

        var resolvedName = ResolveFriendlyHostName(normalizedHostId, hostDisplayName);
        var message = string.IsNullOrWhiteSpace(error)
            ? AwBotUiHelpers.L(AppLangResourceKind.BotChannelsRemoteOfflineHint)
            : error.Trim();

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _remoteHostSyncStates.TryGetValue(normalizedHostId, out var prev);
            var resolvedIsCloud = isCloud || prev?.IsCloud == true;
            _remoteHostSyncStates[normalizedHostId] = new AwRemoteBotSyncState(
                HostId: normalizedHostId,
                HostName: resolvedName,
                IsCloud: resolvedIsCloud,
                IsSyncing: false,
                HasSynced: prev?.HasSynced == true,
                BotCount: prev?.BotCount ?? (_remoteBotsByHost.TryGetValue(normalizedHostId, out var cached) ? cached.Count : 0),
                Error: message,
                LastSyncedAt: prev?.LastSyncedAt);
        }

        DispatchSync();
    }

    /// <summary>Removes cached remote bots and sync state for an unpaired or deleted host.</summary>
    public void RemoveRemoteHost(string hostId)
    {
        if (_disposed)
        {
            return;
        }

        var normalizedHostId = NormalizeRemoteHostId(hostId);
        if (string.IsNullOrWhiteSpace(normalizedHostId))
        {
            return;
        }

        var changed = false;
        lock (_gate)
        {
            if (_remoteBotsByHost.Remove(normalizedHostId))
            {
                changed = true;
            }

            if (_remoteHostSyncStates.Remove(normalizedHostId))
            {
                changed = true;
            }

            _remoteSyncVersions.Remove(normalizedHostId);
        }

        if (changed)
        {
            DispatchSync();
        }
    }

    /// <summary>
    /// Fetches and merges Bots from <paramref name="hostId"/> via <see cref="RemoteBotsFetcher"/>
    /// or <see cref="RemoteHostClient.ListBotsAsync"/>.
    /// </summary>
    public async Task<bool> SyncRemoteHostBotsAsync(
        string hostId,
        string? hostDisplayName = null,
        bool isCloud = false,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(hostId))
        {
            return false;
        }

        var normalizedHostId = NormalizeRemoteHostId(hostId);
        if (string.IsNullOrWhiteSpace(normalizedHostId))
        {
            return false;
        }

        var resolvedName = ResolveFriendlyHostName(normalizedHostId, hostDisplayName);
        int version;
        bool resolvedIsCloud;

        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            version = _remoteSyncVersions.GetValueOrDefault(normalizedHostId) + 1;
            _remoteSyncVersions[normalizedHostId] = version;
            _remoteHostSyncStates.TryGetValue(normalizedHostId, out var prev);
            resolvedIsCloud = isCloud || prev?.IsCloud == true;
            _remoteHostSyncStates[normalizedHostId] = new AwRemoteBotSyncState(
                HostId: normalizedHostId,
                HostName: resolvedName,
                IsCloud: resolvedIsCloud,
                IsSyncing: true,
                HasSynced: prev?.HasSynced == true,
                BotCount: prev?.BotCount ?? (_remoteBotsByHost.TryGetValue(normalizedHostId, out var cached) ? cached.Count : 0),
                Error: null,
                LastSyncedAt: prev?.LastSyncedAt);
        }

        DispatchSync();

        try
        {
            IReadOnlyList<BotMessage> messages;
            if (RemoteBotsFetcher is { } fetcher)
            {
                messages = await fetcher(normalizedHostId, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var client = ResolveRemoteClient(normalizedHostId);
                if (client is null)
                {
                    SetRemoteSyncFailureIfCurrent(
                        normalizedHostId,
                        version,
                        resolvedName,
                        resolvedIsCloud,
                        AwBotUiHelpers.L(AppLangResourceKind.BotChannelsRemoteOfflineHint));
                    return false;
                }

                if (!client.SupportsBots)
                {
                    SetRemoteSyncFailureIfCurrent(
                        normalizedHostId,
                        version,
                        resolvedName,
                        resolvedIsCloud,
                        AwBotUiHelpers.L(AppLangResourceKind.BotChannelsRemoteUnsupportedHint));
                    return false;
                }

                messages = await client.ListBotsAsync(cancellationToken).ConfigureAwait(false);
            }

            if (_disposed || !IsCurrentRemoteSyncVersion(normalizedHostId, version))
            {
                return false;
            }

            ApplyRemoteHostBots(normalizedHostId, messages, resolvedName, resolvedIsCloud);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ClearRemoteSyncingIfCurrent(normalizedHostId, version);
            return false;
        }
        catch (Exception ex) when (ex is IOException
            or RemoteException
            or TimeoutException
            or InvalidOperationException
            or NotSupportedException
            or ObjectDisposedException
            or OperationCanceledException)
        {
            var errorText = string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message;
            SetRemoteSyncFailureIfCurrent(normalizedHostId, version, resolvedName, resolvedIsCloud, errorText);
            return false;
        }
    }

    /// <summary>Syncs Bots from the currently active remote or Octopus Cloud host, if one is active.</summary>
    public Task<bool> SyncActiveRemoteHostAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || ActiveRemoteHostId is not { Length: > 0 } hostId)
        {
            return Task.FromResult(false);
        }

        return SyncRemoteHostBotsAsync(hostId, ActiveRemoteHostName, ActiveRemoteHostIsCloud, cancellationToken);
    }

    /// <summary>
    /// Retries syncing Bots for <paramref name="hostId"/> (or the active/errored remote host),
    /// reconnecting the host first if needed.
    /// </summary>
    public async Task<bool> RetryRemoteHostSyncAsync(string? hostId = null, CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return false;
        }

        var targetHostId = !string.IsNullOrWhiteSpace(hostId)
            ? NormalizeRemoteHostId(hostId)
            : (ActiveRemoteHostId
                ?? RemoteHostSyncStates.FirstOrDefault(static s => !string.IsNullOrWhiteSpace(s.Error))?.HostId);

        if (string.IsNullOrWhiteSpace(targetHostId))
        {
            return false;
        }

        var existingState = RemoteHostSyncStates.FirstOrDefault(s => string.Equals(s.HostId, targetHostId, StringComparison.Ordinal));
        var isCloud = existingState?.IsCloud == true
            || (string.Equals(targetHostId, ActiveRemoteHostId, StringComparison.Ordinal) && ActiveRemoteHostIsCloud);
        var hostName = !string.IsNullOrWhiteSpace(existingState?.HostName)
            ? existingState.HostName
            : ResolveFriendlyHostName(targetHostId, null);

        if (RemoteBotsFetcher is null && ResolveRemoteClient(targetHostId) is null && RemoteHostReconnectHandler is { } reconnect)
        {
            var version = MarkRemoteSyncing(targetHostId, hostName, isCloud);
            try
            {
                var reconnected = await reconnect(targetHostId, isCloud, cancellationToken).ConfigureAwait(false);
                if (!reconnected)
                {
                    if (IsCurrentRemoteSyncVersion(targetHostId, version) && ResolveRemoteClient(targetHostId) is null)
                    {
                        SetRemoteSyncFailureIfCurrent(
                            targetHostId,
                            version,
                            hostName,
                            isCloud,
                            AwBotUiHelpers.L(AppLangResourceKind.BotChannelsRemoteOfflineHint));
                    }

                    return false;
                }

                // Reconnect handler may already have synced bots cleanly; if not, fetch explicitly below.
                if (RemoteHostSyncStates.FirstOrDefault(s => string.Equals(s.HostId, targetHostId, StringComparison.Ordinal)) is
                    { HasSynced: true, IsSyncing: false, Error: null })
                {
                    return true;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                ClearRemoteSyncingIfCurrent(targetHostId, version);
                return false;
            }
            catch (Exception ex) when (ex is IOException
                or RemoteException
                or TimeoutException
                or InvalidOperationException
                or ObjectDisposedException)
            {
                SetRemoteSyncFailureIfCurrent(targetHostId, version, hostName, isCloud, ex.Message);
                return false;
            }
        }

        return await SyncRemoteHostBotsAsync(targetHostId, hostName, isCloud, cancellationToken).ConfigureAwait(false);
    }

    private int MarkRemoteSyncing(string normalizedHostId, string hostName, bool isCloud)
    {
        int version;
        lock (_gate)
        {
            version = _remoteSyncVersions.GetValueOrDefault(normalizedHostId) + 1;
            _remoteSyncVersions[normalizedHostId] = version;
            _remoteHostSyncStates.TryGetValue(normalizedHostId, out var prev);
            _remoteHostSyncStates[normalizedHostId] = new AwRemoteBotSyncState(
                HostId: normalizedHostId,
                HostName: hostName,
                IsCloud: isCloud || prev?.IsCloud == true,
                IsSyncing: true,
                HasSynced: prev?.HasSynced == true,
                BotCount: prev?.BotCount ?? (_remoteBotsByHost.TryGetValue(normalizedHostId, out var cached) ? cached.Count : 0),
                Error: null,
                LastSyncedAt: prev?.LastSyncedAt);
        }

        DispatchSync();
        return version;
    }

    private bool IsCurrentRemoteSyncVersion(string normalizedHostId, int version)
    {
        lock (_gate)
        {
            return _remoteSyncVersions.GetValueOrDefault(normalizedHostId) == version;
        }
    }

    private void ClearRemoteSyncingIfCurrent(string normalizedHostId, int version)
    {
        var changed = false;
        lock (_gate)
        {
            if (!_disposed
                && _remoteSyncVersions.GetValueOrDefault(normalizedHostId) == version
                && _remoteHostSyncStates.TryGetValue(normalizedHostId, out var prev)
                && prev.IsSyncing)
            {
                _remoteHostSyncStates[normalizedHostId] = prev with { IsSyncing = false };
                changed = true;
            }
        }

        if (changed)
        {
            DispatchSync();
        }
    }

    private void SetRemoteSyncFailureIfCurrent(
        string normalizedHostId,
        int version,
        string hostName,
        bool isCloud,
        string error)
    {
        var changed = false;
        lock (_gate)
        {
            if (!_disposed && _remoteSyncVersions.GetValueOrDefault(normalizedHostId) == version)
            {
                _remoteHostSyncStates.TryGetValue(normalizedHostId, out var prev);
                _remoteHostSyncStates[normalizedHostId] = new AwRemoteBotSyncState(
                    HostId: normalizedHostId,
                    HostName: hostName,
                    IsCloud: isCloud || prev?.IsCloud == true,
                    IsSyncing: false,
                    HasSynced: prev?.HasSynced == true,
                    BotCount: prev?.BotCount ?? (_remoteBotsByHost.TryGetValue(normalizedHostId, out var cached) ? cached.Count : 0),
                    Error: error,
                    LastSyncedAt: prev?.LastSyncedAt);
                changed = true;
            }
        }

        if (changed)
        {
            DispatchSync();
        }
    }

    private string ResolveFriendlyHostName(string normalizedHostId, string? explicitName)
    {
        if (!string.IsNullOrWhiteSpace(explicitName))
        {
            return explicitName.Trim();
        }

        var fromResolver = RemoteHostDisplayNameResolver?.Invoke(normalizedHostId);
        if (!string.IsNullOrWhiteSpace(fromResolver))
        {
            return fromResolver.Trim();
        }

        if (_sidebarState is not null)
        {
            var device = _sidebarState.Devices.FirstOrDefault(d =>
                string.Equals(NormalizeRemoteHostId(d.Id), normalizedHostId, StringComparison.Ordinal));
            if (device is not null && !string.IsNullOrWhiteSpace(device.Name))
            {
                return device.Name.Trim();
            }
        }

        return normalizedHostId;
    }

    private BotDefinition? FindRemoteBotLocked(string botId, string? normalizedHostId = null)
    {
        if (!string.IsNullOrWhiteSpace(normalizedHostId))
        {
            return _remoteBotsByHost.TryGetValue(normalizedHostId, out var hostBots)
                ? hostBots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal))
                : null;
        }

        foreach (var hostBots in _remoteBotsByHost.Values)
        {
            foreach (var bot in hostBots)
            {
                if (string.Equals(bot.Id, botId, StringComparison.Ordinal))
                {
                    return bot;
                }
            }
        }

        return null;
    }

    private static string? ResolvePreferredChatId(BotDefinition bot)
    {
        if (!string.IsNullOrWhiteSpace(bot.ActiveChatId)
            && bot.Chats.Any(c =>
                string.Equals(c.Id, bot.ActiveChatId, StringComparison.Ordinal)
                && c.IsOpen
                && c.Status != BotChatStatus.Closed))
        {
            return bot.ActiveChatId;
        }

        if (!string.IsNullOrWhiteSpace(bot.HomeChatId)
            && bot.Chats.Any(c =>
                string.Equals(c.Id, bot.HomeChatId, StringComparison.Ordinal)
                && c.IsOpen
                && c.Status != BotChatStatus.Closed))
        {
            return bot.HomeChatId;
        }

        return bot.Chats.FirstOrDefault(static c =>
            c.Kind != BotChatKind.GroupMember
            && c.IsOpen
            && c.Status != BotChatStatus.Closed)?.Id
            ?? bot.HomeChatId
            ?? bot.Chats.FirstOrDefault()?.Id;
    }

    private BotDefinition MapRemoteBot(string normalizedHostId, BotMessage message, BotDefinition? previous)
    {
        var chats = message.Chats
            .Where(c => _remoteGroups?.IsMemberChat(normalizedHostId, message.Id, c.Id) != true)
            .OrderByDescending(static c => string.Equals(c.Kind, "home", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(static c => c.LastActivityAt)
            .Select(static c => MapRemoteBotChat(c))
            .ToList();

        var connectors = message.Connectors
            .Select(static c => new BotConnectorBinding
            {
                Id = c.Id,
                AppId = c.AppId,
                DisplayName = c.DisplayName,
                Description = c.Description,
                Url = c.Url,
                Transport = string.IsNullOrWhiteSpace(c.Transport) ? "http" : c.Transport,
                AuthMode = string.IsNullOrWhiteSpace(c.AuthMode) ? "none" : c.AuthMode,
                HasSecret = c.HasSecret,
                VariableValue = c.VariableValue,
                Enabled = c.Enabled,
            })
            .ToList();

        var items = message.Items
            .Select(static i => new BotWorkItem
            {
                Id = i.Id,
                Number = i.Number,
                Title = i.Title,
                Status = ParseRemoteWorkItemStatus(i.Status),
                Question = i.Question,
                Options = [.. i.Options],
                ChatId = i.ChatId,
                Meta = i.Meta,
                StartAt = i.StartAt,
                DueAt = i.DueAt,
                Progress = i.Progress,
            })
            .ToList();

        var channels = new List<BotChannelBinding>(message.Channels.Count);
        foreach (var ch in message.Channels)
        {
            channels.Add(MapRemoteChannel(ch));
            if (!string.IsNullOrWhiteSpace(ch.Id))
            {
                lock (_gate)
                {
                    _remoteChannelStatuses[ch.Id] = (ch.State, ch.LastError);
                }
            }
        }

        var preservedActiveChat = previous?.ActiveChatId;
        var activeChatId = !string.IsNullOrWhiteSpace(preservedActiveChat)
            && chats.Any(c => string.Equals(c.Id, preservedActiveChat, StringComparison.Ordinal) && c.IsOpen && c.Status != BotChatStatus.Closed)
                ? preservedActiveChat
                : (!string.IsNullOrWhiteSpace(message.HomeChatId)
                    ? message.HomeChatId
                    : chats.FirstOrDefault(static c => c.Kind != BotChatKind.GroupMember && c.IsOpen && c.Status != BotChatStatus.Closed)?.Id);

        return new BotDefinition
        {
            Id = message.Id,
            Name = string.IsNullOrWhiteSpace(message.Name) ? message.Slug : message.Name,
            Slug = string.IsNullOrWhiteSpace(message.Slug) ? "bot" : message.Slug,
            AgentId = string.IsNullOrWhiteSpace(message.AgentId) ? "claude" : message.AgentId,
            Model = !string.IsNullOrWhiteSpace(message.Model) ? message.Model : message.DefaultModelId,
            Effort = string.IsNullOrWhiteSpace(message.Effort) ? null : message.Effort.Trim(),
            BackendRef = message.BackendRef,
            HostDeviceKey = $"remote:{normalizedHostId}",
            WorkingDirectory = string.IsNullOrWhiteSpace(message.HomePath) ? null : message.HomePath,
            Color = string.IsNullOrWhiteSpace(message.Color) ? AwBotUiHelpers.DefaultAvatarColor : message.Color,
            Icon = message.Icon,
            Image = message.Image,
            Soul = message.SoulSummary,
            IsPaused = message.IsPaused,
            PermissionMode = string.IsNullOrWhiteSpace(message.PermissionMode) ? "same_as_chat" : message.PermissionMode,
            WhoCanAsk = string.IsNullOrWhiteSpace(message.WhoCanAsk) ? "only_you" : message.WhoCanAsk,
            NotifyNeedsPermission = message.NotifyNeedsPermission,
            NotifyTaskCompleted = message.NotifyTaskCompleted,
            NotifyUnableToComplete = message.NotifyUnableToComplete,
            LookAroundEnabled = message.LookAroundEnabled,
            LookAroundIntervalHours = message.LookAroundIntervalHours,
            TidyUpMemoryEnabled = message.TidyUpMemoryEnabled,
            StaleAfterDays = message.StaleAfterDays,
            IsExpanded = previous?.IsExpanded ?? true,
            HomeChatId = message.HomeChatId,
            ActiveChatId = activeChatId,
            Chats = chats,
            Connectors = connectors,
            Items = items,
            Channels = channels,
        };
    }

    private static BotChat MapRemoteBotChat(BotChatMessage message)
    {
        var kind = message.Kind?.Trim().ToLowerInvariant() switch
        {
            "home" => BotChatKind.Home,
            "automation" => BotChatKind.Automation,
            "connector" => BotChatKind.Connector,
            "channel" => BotChatKind.Channel,
            "group_member" or "groupmember" => BotChatKind.GroupMember,
            _ => BotChatKind.Chat,
        };

        var isOpen = message.IsOpen && message.ClosedAt is null;
        var status = !isOpen
            ? BotChatStatus.Closed
            : message.Activity?.Trim().ToLowerInvariant() switch
            {
                "working" => BotChatStatus.Working,
                "waiting" => BotChatStatus.NeedsYou,
                _ => BotChatStatus.Idle,
            };

        var surface = string.Equals(message.Surface, ItemSurfaces.Terminal, StringComparison.OrdinalIgnoreCase)
            ? AgentSurface.Terminal
            : AgentSurface.Gui;

        return new BotChat
        {
            Id = message.Id,
            Kind = kind,
            Title = message.Title,
            AgentId = message.AgentId,
            Subtitle = message.Subtitle,
            ParentChatId = string.IsNullOrWhiteSpace(message.ParentChatId) ? null : message.ParentChatId.Trim(),
            DelegatedFromBotId = string.IsNullOrWhiteSpace(message.DelegatedFromBotId) ? null : message.DelegatedFromBotId.Trim(),
            DelegatedFromBotName = string.IsNullOrWhiteSpace(message.DelegatedFromBotName) ? null : message.DelegatedFromBotName.Trim(),
            DelegatedFromChatId = string.IsNullOrWhiteSpace(message.DelegatedFromChatId) ? null : message.DelegatedFromChatId.Trim(),
            Surface = surface,
            Status = status,
            IsOpen = isOpen,
            LastActivityAt = message.LastActivityAt,
            ClosedAt = message.ClosedAt,
        };
    }

    private static BotWorkItemStatus ParseRemoteWorkItemStatus(string? status) =>
        status?.Trim().ToLowerInvariant() switch
        {
            "working" => BotWorkItemStatus.Working,
            "needsyou" or "needs_you" => BotWorkItemStatus.NeedsYou,
            "done" => BotWorkItemStatus.Done,
            "canceled" or "cancelled" => BotWorkItemStatus.Canceled,
            _ => BotWorkItemStatus.Planned,
        };

    /// <summary>Projects live bots, work items, and cron schedules into a <see cref="BotCalendarSnapshot"/>.</summary>
    public BotCalendarSnapshot BuildCalendarSnapshot(
        DateTimeOffset? rangeStart = null,
        DateTimeOffset? rangeEnd = null,
        string? scopeBotId = null,
        bool includeCompleted = true,
        bool includeBuiltIn = true,
        TimeZoneInfo? timeZone = null)
    {
        var bots = Bots.Count > 0 ? Bots : _bots.Bots;
        return BuildCalendarSnapshotForBots(bots, rangeStart, rangeEnd, scopeBotId, includeCompleted, includeBuiltIn, timeZone);
    }

    private BotCalendarSnapshot BuildCalendarSnapshotForBots(
        IReadOnlyList<BotDefinition> bots,
        DateTimeOffset? rangeStart = null,
        DateTimeOffset? rangeEnd = null,
        string? scopeBotId = null,
        bool includeCompleted = true,
        bool includeBuiltIn = true,
        TimeZoneInfo? timeZone = null)
    {
        var now = _timeProvider.GetUtcNow();
        var query = new BotCalendarQuery(
            RangeStart: rangeStart ?? now.AddDays(-7),
            RangeEnd: rangeEnd ?? now.AddDays(30),
            TimeZone: timeZone ?? TimeZoneInfo.Local,
            ScopeBotId: scopeBotId ?? _bots.CalendarScopeBotId,
            IncludeCompleted: includeCompleted,
            IncludeBuiltIn: includeBuiltIn);

        return BotCalendarProjector.Project(bots, query, now);
    }

    /// <summary>Exports scheduled work items and custom schedules as an RFC 5545 <c>.ics</c> string.</summary>
    public string ExportCalendarIcs(string? scopeBotId = null, TimeZoneInfo? timeZone = null) =>
        BotCalendarIcsExporter.Export(_bots.Bots, scopeBotId ?? _bots.CalendarScopeBotId, timeZone, _timeProvider.GetUtcNow());

    /// <summary>Creates a live <see cref="AwBotsWorkspaceView"/> bound directly to this bridge.</summary>
    public AwBotsWorkspaceView CreateWorkspaceView(string? initialMode = null) => new()
    {
        Bridge = this,
        InitialBots = Bots,
        InitialMode = string.IsNullOrWhiteSpace(initialMode) ? ActiveMode : initialMode,
    };

    /// <summary>Creates a live <see cref="AwBotDetailView"/> bound to the requested or currently selected bot.</summary>
    public AwBotDetailView CreateBotDetailView(
        string? botId = null,
        Action? onAddWorkItem = null,
        Action? onAddChannel = null,
        Action? onShareRequested = null,
        Action<AwBotChannelEntry>? onSelectChannel = null)
    {
        var bot = string.IsNullOrWhiteSpace(botId)
            ? SelectedBot
            : Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal));

        return new AwBotDetailView
        {
            Bridge = this,
            Bot = bot,
            Channels = bot is null ? [] : ProjectChannels(bot),
            SelectedChatId = SelectedChatId,
            OnAddWorkItem = onAddWorkItem,
            OnAddChannel = onAddChannel,
            OnShareRequested = onShareRequested,
            OnSelectChannel = onSelectChannel,
        };
    }

    /// <summary>Creates a live <see cref="AwBotGroupRoomView"/> bound to the requested or active Bot Group.</summary>
    public AwBotGroupRoomView CreateGroupRoomView(string? groupId = null)
    {
        var group = string.IsNullOrWhiteSpace(groupId)
            ? SelectedGroup
            : Groups.FirstOrDefault(g => string.Equals(g.Id, groupId, StringComparison.Ordinal));

        var members = group is null ? [] : ResolveGroupMembers(group);

        return new AwBotGroupRoomView
        {
            Bridge = this,
            Group = group,
            Members = members,
            AvailableBots = BuildGroupCandidates(),
            ThreadId = SelectedGroupThreadId,
        };
    }

    /// <summary>Creates a live <see cref="AwBotCalendarView"/> backed by the real bots' work items and schedules.</summary>
    public AwBotCalendarView CreateCalendarView(Action? onCreateScheduleRequested = null) => new()
    {
        Bridge = this,
        Bots = Bots,
        OnCreateScheduleRequested = onCreateScheduleRequested,
    };

    public void Dispose()
    {
        BotScheduleMcpServer? ownedMcp;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _botScheduleMcpStarted = false;
            ownedMcp = _ownedBotScheduleMcp;
            _ownedBotScheduleMcp = null;
        }

        _bots.Changed -= OnBotServiceChanged;
        _groups?.Changed -= OnBotGroupServiceChanged;
        _channelRuntime?.StatusChanged -= OnChannelRuntimeStatusChanged;
        ownedMcp?.Dispose();
    }

    private void OnBotServiceChanged(object? sender, BotChangedEventArgs e) => DispatchSync();

    private void OnBotGroupServiceChanged(object? sender, BotGroupChangedEventArgs e) => DispatchSync();

    private void OnChannelRuntimeStatusChanged(ChannelRuntimeStatus _) => DispatchSync();

    private void DispatchSync()
    {
        if (_disposed)
        {
            return;
        }

        if (_dispatcher is not null && !_dispatcher.CheckAccess())
        {
            _dispatcher.Post(() =>
            {
                if (!_disposed)
                {
                    SyncSnapshots();
                }
            });
            return;
        }

        SyncSnapshots();
    }

    private void SyncSnapshots()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            var liveBots = new List<BotDefinition>(_bots.Bots.Count);
            var seenBotIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var localBot in _bots.Bots)
            {
                if (seenBotIds.Add(localBot.Id))
                {
                    liveBots.Add(localBot);
                }
            }

            foreach (var hostBots in _remoteBotsByHost.Values)
            {
                foreach (var remoteBot in hostBots)
                {
                    if (seenBotIds.Add(remoteBot.Id))
                    {
                        liveBots.Add(remoteBot);
                    }
                }
            }

            var isActiveRemote = IsRemoteDeviceKey(_currentDeviceKey)
                || _sidebarState?.CurrentDevice is { Kind: AwDeviceKind.Remote or AwDeviceKind.Cloud };
            var activeHostId = IsRemoteDeviceKey(_currentDeviceKey)
                ? NormalizeRemoteHostId(_currentDeviceKey)
                : (_sidebarState?.CurrentDevice is { Kind: AwDeviceKind.Remote or AwDeviceKind.Cloud } dev && !string.IsNullOrWhiteSpace(dev.Id)
                    ? NormalizeRemoteHostId(dev.Id)
                    : null);

            BotDefinition? resolvedBot;
            string? resolvedChatId;
            if (isActiveRemote && !string.IsNullOrWhiteSpace(activeHostId))
            {
                var hostBots = _remoteBotsByHost.TryGetValue(activeHostId, out var list) ? list : null;
                var matchedRemote = !string.IsNullOrWhiteSpace(_selectedRemoteBotId) && hostBots is not null
                    ? hostBots.FirstOrDefault(b => string.Equals(b.Id, _selectedRemoteBotId, StringComparison.Ordinal))
                    : null;
                if (matchedRemote is null)
                {
                    matchedRemote = hostBots?.FirstOrDefault();
                    _selectedRemoteBotId = matchedRemote?.Id;
                    _selectedRemoteChatId = matchedRemote is not null ? ResolvePreferredChatId(matchedRemote) : null;
                }

                resolvedBot = matchedRemote;
                resolvedChatId = matchedRemote is not null
                    ? (_selectedRemoteChatId ?? ResolvePreferredChatId(matchedRemote))
                    : null;
            }
            else
            {
                var selectedRemoteBot = !string.IsNullOrWhiteSpace(_selectedRemoteBotId)
                    ? liveBots.FirstOrDefault(b => string.Equals(b.Id, _selectedRemoteBotId, StringComparison.Ordinal))
                    : null;
                if (selectedRemoteBot is null)
                {
                    _selectedRemoteBotId = null;
                    _selectedRemoteChatId = null;
                }

                resolvedBot = selectedRemoteBot ?? _bots.CurrentBot ?? liveBots.FirstOrDefault();
                resolvedChatId = selectedRemoteBot is not null
                    ? (_selectedRemoteChatId ?? ResolvePreferredChatId(selectedRemoteBot))
                    : (_bots.CurrentChat?.Id ?? (resolvedBot is not null ? ResolvePreferredChatId(resolvedBot) : null));
            }

            var liveGroups = ProjectGroups();
            var liveChannels = resolvedBot is not null ? ProjectChannels(resolvedBot) : [];
            var liveSyncStates = _remoteHostSyncStates.Values.ToList();
            var calendar = BuildCalendarSnapshotForBots(liveBots);

            Bots = liveBots;
            Groups = liveGroups;
            Channels = liveChannels;
            RemoteHostSyncStates = liveSyncStates;
            ActiveDeviceKey = _currentDeviceKey;
            IsBotMode = _bots.IsBotMode;
            SelectedBotId = resolvedBot?.Id;
            SelectedChatId = resolvedChatId;
            var selectedGroupId = _bots.ActiveGroupId ?? _groups?.CurrentGroup?.Id ?? liveGroups.FirstOrDefault()?.Id;
            SelectedGroupId = selectedGroupId;
            SelectedGroupThreadId = !string.IsNullOrWhiteSpace(selectedGroupId)
                && string.Equals(_bots.ActiveGroupId, selectedGroupId, StringComparison.Ordinal)
                ? _bots.ActiveGroupThreadId
                : null;
            ActiveMode = _bots.IsCalendarActive
                ? "calendar"
                : !string.IsNullOrWhiteSpace(_bots.ActiveGroupId)
                    ? "group"
                    : "bot";
            CalendarSnapshot = calendar;

            if (_sidebarState is not null)
            {
                _sidebarState.BotCount = liveBots.Count;
                _sidebarState.IsBotMode = _bots.IsBotMode;
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private List<AwBotGroupEntry> ProjectGroups()
    {
        var groups = GroupService;
        if (groups is null)
        {
            return [];
        }

        var result = new List<AwBotGroupEntry>(groups.Groups.Count);
        foreach (var g in groups.Groups)
        {
            var memberIds = g.Members.Select(static m => m.BotId).Distinct(StringComparer.Ordinal).ToList();
            var pendingApprovals = groups.GetPendingApprovals(g.Id).Count;
            result.Add(new AwBotGroupEntry(
                Id: g.Id,
                Name: g.Name,
                HostDeviceKey: string.IsNullOrWhiteSpace(g.HostDeviceKey) ? "local" : g.HostDeviceKey,
                MemberBotIds: memberIds,
                SharedDirectory: g.WorkingDirectory ?? string.Empty,
                PendingApprovals: pendingApprovals));
        }

        return result;
    }

    /// <summary>Returns the projected channels bound to <paramref name="botId"/>, or an empty list if none exist.</summary>
    public IReadOnlyList<AwBotChannelEntry> GetChannelsForBot(string? botId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(botId))
        {
            return [];
        }

        BotDefinition? bot;
        lock (_gate)
        {
            bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal))
                ?? FindRemoteBotLocked(botId);
        }

        return bot is null ? [] : ProjectChannels(bot);
    }

    /// <summary>Returns the projected channels bound to <paramref name="bot"/>, scoped by its host and bot id.</summary>
    public IReadOnlyList<AwBotChannelEntry> GetChannelsForBot(BotDefinition? bot)
    {
        if (_disposed || bot is null)
        {
            return [];
        }

        BotDefinition resolved;
        lock (_gate)
        {
            if (AwBotUiHelpers.IsRemote(bot))
            {
                var hostId = NormalizeRemoteHostId(bot.HostDeviceKey);
                resolved = FindRemoteBotLocked(bot.Id, hostId) ?? bot;
            }
            else
            {
                resolved = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, bot.Id, StringComparison.Ordinal)) ?? bot;
            }
        }

        return ProjectChannels(resolved);
    }

    private List<AwBotChannelEntry> ProjectChannels(BotDefinition bot)
    {
        if (bot.Channels.Count == 0)
        {
            return [];
        }

        var entries = new List<AwBotChannelEntry>(bot.Channels.Count);
        foreach (var ch in bot.Channels)
        {
            entries.Add(ProjectChannel(bot, ch));
        }

        return entries;
    }

    private AwBotChannelEntry ProjectChannel(BotDefinition? bot, BotChannelBinding ch)
    {
        var isRemoteHost = bot is not null && !string.Equals(bot.HostDeviceKey, "local", StringComparison.Ordinal);
        var platform = ExtractPlatformName(ch.ProviderId);
        var botName = bot?.Name ?? "Bot";
        var statusText = ch.Enabled ? "Enabled" : "Disabled";
        var isConnected = ch.Enabled;
        if (isRemoteHost)
        {
            (string State, string? LastError) remoteStatus;
            bool hasRemoteStatus;
            lock (_gate)
            {
                hasRemoteStatus = _remoteChannelStatuses.TryGetValue(ch.Id, out remoteStatus);
            }

            if (hasRemoteStatus && !string.IsNullOrWhiteSpace(remoteStatus.State))
            {
                statusText = remoteStatus.State;
                isConnected = string.Equals(remoteStatus.State, ChannelConnectionStates.Online, StringComparison.OrdinalIgnoreCase)
                    || (ch.Enabled && string.Equals(remoteStatus.State, ChannelConnectionStates.Connecting, StringComparison.OrdinalIgnoreCase));
            }
        }
        else if (ChannelRuntime is { } runtime)
        {
            var live = runtime.GetStatus(ch.Id);
            if (!string.IsNullOrWhiteSpace(live.State)
                && !string.Equals(live.State, ChannelConnectionStates.Offline, StringComparison.OrdinalIgnoreCase))
            {
                statusText = live.State;
                isConnected = string.Equals(live.State, ChannelConnectionStates.Online, StringComparison.OrdinalIgnoreCase)
                    || (ch.Enabled && string.Equals(live.State, ChannelConnectionStates.Connecting, StringComparison.OrdinalIgnoreCase));
            }
        }

        return new AwBotChannelEntry(
            Id: ch.Id,
            Platform: platform,
            DisplayName: string.IsNullOrWhiteSpace(ch.DisplayName) ? $"{platform} · {botName}" : ch.DisplayName,
            DeliveryMode: ch.Delivery.StreamMode,
            GroupPolicy: ch.Access.GroupPolicy,
            PermissionMode: ch.Permission,
            IsConnected: isConnected,
            IsRemoteHost: isRemoteHost,
            StatusText: statusText,
            BotId: bot?.Id);
    }

    private string GetAuthorizedRootsFilePath(BotDefinition bot) =>
        Path.Combine(_bots.GetHomePath(bot), ".octopus-authorized-roots.json");

    private static string ExtractPlatformName(string? providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId))
        {
            return "channel";
        }

        var slash = providerId.LastIndexOf('/');
        return slash >= 0 && slash + 1 < providerId.Length
            ? providerId[(slash + 1)..]
            : providerId;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
