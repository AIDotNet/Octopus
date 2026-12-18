using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.App.AwAUI.Bots.Calendar;
using Octopus.App.AwAUI.Bots.Groups;
using Octopus.App.AwAUI.Platform;
using Octopus.App.AwAUI.Sidebar;
using Octopus.App.Bots;
using Octopus.App.Bots.Groups;
using Octopus.Core.Bots;
using Octopus.Core.Projects;
using Octopus.Storage;

namespace Octopus.App.AwAUI.Bots.Live;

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
    private readonly AwSidebarState? _sidebarState;
    private readonly AwUiDispatcher? _dispatcher;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();
    private bool _disposed;

    public AwBotRuntimeBridge(
        IBotService bots,
        IBotStore botStore,
        IBotGroupService? groups = null,
        AwSidebarState? sidebarState = null,
        AwUiDispatcher? dispatcher = null,
        TimeProvider? timeProvider = null)
    {
        _bots = bots ?? throw new ArgumentNullException(nameof(bots));
        _botStore = botStore ?? throw new ArgumentNullException(nameof(botStore));
        _groups = groups;
        _sidebarState = sidebarState;
        _dispatcher = dispatcher;
        _timeProvider = timeProvider ?? TimeProvider.System;

        _bots.Changed += OnBotServiceChanged;
        _groups?.Changed += OnBotGroupServiceChanged;

        SyncSnapshots();
    }

    public IBotService BotService => _bots;

    public BotHomeManager Home => _bots.Home;

    public IBotStore BotStore => _botStore;

    public IBotGroupService? GroupService => _groups;

    [ObservableProperty]
    public partial IReadOnlyList<BotDefinition> Bots { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<AwBotGroupEntry> Groups { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<AwBotChannelEntry> Channels { get; private set; } = [];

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
    public partial BotCalendarSnapshot? CalendarSnapshot { get; private set; }

    public BotDefinition? SelectedBot =>
        Bots.FirstOrDefault(b => string.Equals(b.Id, SelectedBotId, StringComparison.Ordinal))
        ?? _bots.CurrentBot
        ?? Bots.FirstOrDefault();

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
        SyncSnapshots();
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
        _bots.SelectBot(botId);
        SyncSnapshots();
    }

    public void RenameBot(string botId, string name)
    {
        ThrowIfDisposed();
        _bots.RenameBot(botId, name);
        _botStore.Flush();
        SyncSnapshots();
    }

    public void SetBotPaused(string botId, bool paused)
    {
        ThrowIfDisposed();
        _bots.SetBotPaused(botId, paused);
        _botStore.Flush();
        SyncSnapshots();
    }

    /// <summary>
    /// Permanently deletes <paramref name="botId"/> from the registry, removes its disk <c>bot.json</c> manifest
    /// mirror (#394), and flushes <see cref="IBotStore"/> so restarts cannot resurrect it. When
    /// <paramref name="deleteHomeDirectory"/> is true, removes the bot's entire home folder on disk as well.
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
            return false;
        }

        var homePath = _bots.GetHomePath(existing);
        _bots.DeleteBot(botId);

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
        return true;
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
        var chat = _bots.CreateChat(botId, agentId, title, activate);
        _botStore.Flush();
        SyncSnapshots();
        return chat;
    }

    /// <summary>Explicitly closes a bot chat (#391) and flushes persistence so passive operations cannot reopen it.</summary>
    public void CloseChat(string botId, string chatId)
    {
        ThrowIfDisposed();
        _bots.CloseChat(botId, chatId);
        _botStore.Flush();
        SyncSnapshots();
    }

    /// <summary>Explicit user-initiated reopen of a previously closed bot chat (#391).</summary>
    public void OpenChatExplicitly(string botId, string chatId)
    {
        ThrowIfDisposed();
        _bots.OpenChat(botId, chatId);
        _botStore.Flush();
        SyncSnapshots();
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

    public BotGroupDefinition? CreateGroup(CreateBotGroupRequest request)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);
        if (_groups is null)
        {
            return null;
        }

        var created = _groups.CreateGroup(request);
        SyncSnapshots();
        return created;
    }

    public async Task DeleteGroupAsync(string groupId, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (_groups is null)
        {
            return;
        }

        await _groups.DeleteGroupAsync(groupId, cancellationToken).ConfigureAwait(false);
        SyncSnapshots();
    }

    public void SelectGroup(string groupId, string? threadId = null)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        _bots.SelectGroup(groupId, threadId);
        _groups?.SelectGroup(groupId, threadId);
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

    public BotWorkItem? SetWorkItemStatus(string botId, string itemId, BotWorkItemStatus status)
    {
        ThrowIfDisposed();
        var updated = _bots.SetWorkItemStatus(botId, itemId, status);
        _botStore.Flush();
        SyncSnapshots();
        return updated;
    }

    public bool DeleteWorkItem(string botId, string itemId)
    {
        ThrowIfDisposed();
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

    public bool RemoveSchedule(string botId, string scheduleId)
    {
        ThrowIfDisposed();
        var changed = _bots.MutateSchedules(botId, schedules =>
            schedules.RemoveAll(s => string.Equals(s.Id, scheduleId, StringComparison.Ordinal)) > 0);

        if (changed)
        {
            _botStore.Flush();
            SyncSnapshots();
        }

        return changed;
    }

    /// <summary>Projects live bots, work items, and cron schedules into a <see cref="BotCalendarSnapshot"/>.</summary>
    public BotCalendarSnapshot BuildCalendarSnapshot(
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

        return BotCalendarProjector.Project(_bots.Bots, query, now);
    }

    /// <summary>Exports scheduled work items and custom schedules as an RFC 5545 <c>.ics</c> string.</summary>
    public string ExportCalendarIcs(string? scopeBotId = null, TimeZoneInfo? timeZone = null) =>
        BotCalendarIcsExporter.Export(_bots.Bots, scopeBotId ?? _bots.CalendarScopeBotId, timeZone, _timeProvider.GetUtcNow());

    /// <summary>Creates a live <see cref="AwBotsWorkspaceView"/> seeded with the real <see cref="IBotService"/> bots.</summary>
    public AwBotsWorkspaceView CreateWorkspaceView(string? initialMode = null) => new()
    {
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
            Bot = bot ?? new BotDefinition { Name = "Bot" },
            Channels = bot is null ? [] : ProjectChannels(bot),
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

        var resolved = group ?? new AwBotGroupEntry("grp-empty", "Bot Group", "local", [], string.Empty, 0);
        var members = Bots.Where(b => resolved.MemberBotIds.Contains(b.Id, StringComparer.Ordinal)).ToList();

        return new AwBotGroupRoomView
        {
            Group = resolved,
            Members = members,
        };
    }

    /// <summary>Creates a live <see cref="AwBotCalendarView"/> backed by the real bots' work items and schedules.</summary>
    public AwBotCalendarView CreateCalendarView(Action? onCreateScheduleRequested = null) => new()
    {
        Bots = Bots,
        OnCreateScheduleRequested = onCreateScheduleRequested,
    };

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _bots.Changed -= OnBotServiceChanged;
        _groups?.Changed -= OnBotGroupServiceChanged;
    }

    private void OnBotServiceChanged(object? sender, BotChangedEventArgs e) => DispatchSync();

    private void OnBotGroupServiceChanged(object? sender, BotGroupChangedEventArgs e) => DispatchSync();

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

            var liveBots = _bots.Bots.ToList();
            var liveGroups = ProjectGroups();
            var liveChannels = liveBots.SelectMany(ProjectChannels).ToList();
            var calendar = BuildCalendarSnapshot();

            Bots = liveBots;
            Groups = liveGroups;
            Channels = liveChannels;
            IsBotMode = _bots.IsBotMode;
            SelectedBotId = _bots.CurrentBot?.Id ?? liveBots.FirstOrDefault()?.Id;
            SelectedChatId = _bots.CurrentChat?.Id;
            SelectedGroupId = _bots.ActiveGroupId ?? _groups?.CurrentGroup?.Id ?? liveGroups.FirstOrDefault()?.Id;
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
        if (_groups is null)
        {
            return [];
        }

        var result = new List<AwBotGroupEntry>(_groups.Groups.Count);
        foreach (var g in _groups.Groups)
        {
            var memberIds = g.Members.Select(static m => m.BotId).Distinct(StringComparer.Ordinal).ToList();
            var pendingApprovals = _groups.GetPendingApprovals(g.Id).Count;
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

    private static List<AwBotChannelEntry> ProjectChannels(BotDefinition bot)
    {
        if (bot.Channels.Count == 0)
        {
            return [];
        }

        var isRemoteHost = !string.Equals(bot.HostDeviceKey, "local", StringComparison.Ordinal);
        var entries = new List<AwBotChannelEntry>(bot.Channels.Count);
        foreach (var ch in bot.Channels)
        {
            var platform = ExtractPlatformName(ch.ProviderId);
            entries.Add(new AwBotChannelEntry(
                Id: ch.Id,
                Platform: platform,
                DisplayName: string.IsNullOrWhiteSpace(ch.DisplayName) ? $"{platform} · {bot.Name}" : ch.DisplayName,
                DeliveryMode: ch.Delivery.StreamMode,
                GroupPolicy: ch.Access.GroupPolicy,
                PermissionMode: ch.Permission,
                IsConnected: ch.Enabled,
                IsRemoteHost: isRemoteHost,
                StatusText: ch.Enabled ? "Enabled" : "Disabled"));
        }

        return entries;
    }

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
