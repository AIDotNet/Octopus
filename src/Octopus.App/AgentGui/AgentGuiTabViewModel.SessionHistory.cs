using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Agents.Sessions;
using Octopus.App.Localization;
using Octopus.Core.Projects;

namespace Octopus.App.AgentGui;

public sealed partial class AgentGuiTabViewModel
{
    /// <summary>Saved ACP sessions fetched via <c>session/list</c> (or local fallback).</summary>
    public ObservableCollection<AcpSessionListEntryViewModel> RemoteSessions { get; } = [];

    /// <summary>Filtered, sorted, and workspace-grouped sessions rendered in the session history panel.</summary>
    public ObservableCollection<AcpSessionWorkspaceGroupViewModel> FilteredSessionGroups { get; } = [];

    /// <summary>Raised when a session history action requests copying plain text (session ID or workspace path) to the clipboard.</summary>
    public event EventHandler<string>? CopyTextRequested;

    [ObservableProperty] public partial bool IsSessionHistoryOpen { get; set; }
    [ObservableProperty] public partial bool IsLoadingSessionHistory { get; private set; }
    [ObservableProperty] public partial bool IsLoadingMoreSessionHistory { get; private set; }
    [ObservableProperty] public partial bool IsEnrichingSessionHistory { get; private set; }
    [ObservableProperty] public partial string? SessionHistoryNextCursor { get; private set; }
    [ObservableProperty] public partial string? SessionHistoryError { get; private set; }
    [ObservableProperty] public partial string? SessionHistoryScopeNotice { get; private set; }
    [ObservableProperty] public partial DateTimeOffset? SessionHistoryRefreshedAt { get; private set; }
    [ObservableProperty] public partial SessionHistoryScope SessionHistoryScope { get; set; } = SessionHistoryScope.Workspace;
    [ObservableProperty] public partial SessionHistorySortMode SessionHistorySort { get; set; } = SessionHistorySortMode.UpdatedDesc;
    [ObservableProperty] public partial string SessionHistorySearchQuery { get; set; } = "";

    private readonly ConcurrentDictionary<string, AgentSessionInfo> _sessionMetadataCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _sessionGroupExpandedStates = new(
        OperatingSystem.IsMacOS() || OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private int _sessionHistoryEpoch;
    private bool _sessionHistoryFailedOnLoadMore;
    private int _filteredSessionCount;
    private CancellationTokenSource? _sessionEnrichCts;

    /// <summary>Clock used for relative timestamps in the session history panel (overridable in unit tests).</summary>
    internal TimeProvider SessionHistoryClock { get; set; } = TimeProvider.System;

    /// <summary>Latest background metadata enrichment task, exposed for deterministic unit tests.</summary>
    internal Task? LastSessionHistoryEnrichmentTask { get; private set; }

    public bool CanListSessions => !IsConnecting
        && (_session?.Initialized?.AgentCapabilities.SessionCapabilities.SupportsList == true
            || (_agentSessions?.CanRead(AgentId) == true
                && _session?.Initialized?.AgentCapabilities.LoadSession == true));

    public bool HasRemoteSessions => RemoteSessions.Count > 0;
    public bool HasFilteredSessions => FilteredSessionGroups.Count > 0;
    public bool HasMoreSessionHistory => !string.IsNullOrWhiteSpace(SessionHistoryNextCursor);
    public bool CanLoadMoreSessionHistory => HasMoreSessionHistory && !IsLoadingSessionHistory && !IsLoadingMoreSessionHistory;
    public bool HasSessionHistoryError => !string.IsNullOrWhiteSpace(SessionHistoryError);
    public bool HasSessionHistoryScopeNotice => !string.IsNullOrWhiteSpace(SessionHistoryScopeNotice);
    public bool HasSessionHistorySearchQuery => !string.IsNullOrWhiteSpace(SessionHistorySearchQuery);
    public bool ShowEmptyRemoteSessions => !IsLoadingSessionHistory && !HasSessionHistoryError && RemoteSessions.Count == 0;
    public bool ShowEmptySessionHistorySearch => !IsLoadingSessionHistory && !HasSessionHistoryError && RemoteSessions.Count > 0 && FilteredSessionGroups.Count == 0;
    public bool ShowSwitchToAllScopeAction => ShowEmptyRemoteSessions && SessionHistoryScope != SessionHistoryScope.All;

    public bool IsSessionHistoryScopeWorkspace => SessionHistoryScope == SessionHistoryScope.Workspace;
    public bool IsSessionHistoryScopeProject => SessionHistoryScope == SessionHistoryScope.Project;
    public bool IsSessionHistoryScopeAll => SessionHistoryScope == SessionHistoryScope.All;

    public bool IsSessionHistorySortUpdated => SessionHistorySort == SessionHistorySortMode.UpdatedDesc;
    public bool IsSessionHistorySortTitle => SessionHistorySort == SessionHistorySortMode.TitleAsc;
    public bool IsSessionHistorySortMessages => SessionHistorySort == SessionHistorySortMode.MessagesDesc;

    public int TotalSessionCount => RemoteSessions.Count;
    public int FilteredSessionCount => _filteredSessionCount;

    public string SessionHistorySortLabel => SessionHistorySort switch
    {
        SessionHistorySortMode.TitleAsc => AppLangResources.Get(AppLangResourceKind.AgentGuiSessionHistorySortTitle),
        SessionHistorySortMode.MessagesDesc => AppLangResources.Get(AppLangResourceKind.AgentGuiSessionHistorySortMessages),
        _ => AppLangResources.Get(AppLangResourceKind.AgentGuiSessionHistorySortUpdated),
    };

    public string SessionHistoryStatusText
    {
        get
        {
            if (IsLoadingSessionHistory)
            {
                return AppLangResources.Get(AppLangResourceKind.AgentGuiSessionHistoryRefreshing);
            }
            if (IsEnrichingSessionHistory)
            {
                return AppLangResources.Get(AppLangResourceKind.AgentGuiSessionHistoryEnriching);
            }
            if (SessionHistoryRefreshedAt is { } refreshed)
            {
                var rel = SessionHistoryMetadataHelper.FormatRelativeTime(refreshed, SessionHistoryClock.GetUtcNow());
                return AppLangResources.Format(AppLangResourceKind.AgentGuiSessionHistoryRefreshedAt, rel);
            }
            return "";
        }
    }

    public bool HasSessionHistoryStatusText => !string.IsNullOrEmpty(SessionHistoryStatusText);

    public string SessionHistoryCountText => HasSessionHistorySearchQuery
        ? AppLangResources.Format(AppLangResourceKind.AgentGuiSessionHistoryFilteredCount, _filteredSessionCount, RemoteSessions.Count)
        : AppLangResources.Format(AppLangResourceKind.AgentGuiSessionHistoryCount, RemoteSessions.Count);

    public string SessionHistoryEmptyText => SessionHistoryScope switch
    {
        SessionHistoryScope.Project => AppLangResources.Get(AppLangResourceKind.AgentGuiSessionHistoryEmptyProject),
        SessionHistoryScope.All => AppLangResources.Get(AppLangResourceKind.AgentGuiSessionHistoryEmptyAll),
        _ => AppLangResources.Get(AppLangResourceKind.AgentGuiSessionHistoryEmpty),
    };

    partial void OnIsSessionHistoryOpenChanged(bool value)
    {
        if (value)
        {
            RefreshSessionHistoryRelativeTimes();
            _ = RefreshSessionHistoryAsync();
        }
    }

    partial void OnSessionHistoryNextCursorChanged(string? value)
    {
        OnPropertyChanged(nameof(HasMoreSessionHistory));
        OnPropertyChanged(nameof(CanLoadMoreSessionHistory));
        LoadMoreSessionHistoryCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsLoadingSessionHistoryChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowEmptyRemoteSessions));
        OnPropertyChanged(nameof(ShowEmptySessionHistorySearch));
        OnPropertyChanged(nameof(ShowSwitchToAllScopeAction));
        OnPropertyChanged(nameof(CanLoadMoreSessionHistory));
        OnPropertyChanged(nameof(SessionHistoryStatusText));
        OnPropertyChanged(nameof(HasSessionHistoryStatusText));
        LoadMoreSessionHistoryCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsLoadingMoreSessionHistoryChanged(bool value)
    {
        OnPropertyChanged(nameof(CanLoadMoreSessionHistory));
        LoadMoreSessionHistoryCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsEnrichingSessionHistoryChanged(bool value)
    {
        OnPropertyChanged(nameof(SessionHistoryStatusText));
        OnPropertyChanged(nameof(HasSessionHistoryStatusText));
    }

    partial void OnSessionHistoryRefreshedAtChanged(DateTimeOffset? value)
    {
        OnPropertyChanged(nameof(SessionHistoryStatusText));
        OnPropertyChanged(nameof(HasSessionHistoryStatusText));
    }

    partial void OnSessionHistoryErrorChanged(string? value)
    {
        OnPropertyChanged(nameof(HasSessionHistoryError));
        OnPropertyChanged(nameof(ShowEmptyRemoteSessions));
        OnPropertyChanged(nameof(ShowEmptySessionHistorySearch));
        OnPropertyChanged(nameof(ShowSwitchToAllScopeAction));
    }

    partial void OnSessionHistoryScopeNoticeChanged(string? value)
    {
        OnPropertyChanged(nameof(HasSessionHistoryScopeNotice));
    }

    partial void OnSessionHistoryScopeChanged(SessionHistoryScope value)
    {
        OnPropertyChanged(nameof(IsSessionHistoryScopeWorkspace));
        OnPropertyChanged(nameof(IsSessionHistoryScopeProject));
        OnPropertyChanged(nameof(IsSessionHistoryScopeAll));
        OnPropertyChanged(nameof(SessionHistoryEmptyText));
        OnPropertyChanged(nameof(ShowSwitchToAllScopeAction));
        if (CanListSessions && _session is not null)
        {
            _ = RefreshSessionHistoryAsync();
        }
    }

    partial void OnSessionHistorySortChanged(SessionHistorySortMode value)
    {
        OnPropertyChanged(nameof(SessionHistorySortLabel));
        OnPropertyChanged(nameof(IsSessionHistorySortUpdated));
        OnPropertyChanged(nameof(IsSessionHistorySortTitle));
        OnPropertyChanged(nameof(IsSessionHistorySortMessages));
        RebuildFilteredSessionGroups();
    }

    partial void OnSessionHistorySearchQueryChanged(string value)
    {
        OnPropertyChanged(nameof(HasSessionHistorySearchQuery));
        RebuildFilteredSessionGroups();
    }

    [RelayCommand]
    private void SetSessionHistoryScopeWorkspace() => SessionHistoryScope = SessionHistoryScope.Workspace;

    [RelayCommand]
    private void SetSessionHistoryScopeProject() => SessionHistoryScope = SessionHistoryScope.Project;

    [RelayCommand]
    private void SetSessionHistoryScopeAll() => SessionHistoryScope = SessionHistoryScope.All;

    [RelayCommand]
    private void SetSessionHistorySortUpdated() => SessionHistorySort = SessionHistorySortMode.UpdatedDesc;

    [RelayCommand]
    private void SetSessionHistorySortTitle() => SessionHistorySort = SessionHistorySortMode.TitleAsc;

    [RelayCommand]
    private void SetSessionHistorySortMessages() => SessionHistorySort = SessionHistorySortMode.MessagesDesc;

    [RelayCommand]
    private void CycleSessionHistorySort() => SessionHistorySort = SessionHistorySort switch
    {
        SessionHistorySortMode.UpdatedDesc => SessionHistorySortMode.TitleAsc,
        SessionHistorySortMode.TitleAsc => SessionHistorySortMode.MessagesDesc,
        _ => SessionHistorySortMode.UpdatedDesc,
    };

    [RelayCommand]
    private void ClearSessionHistorySearch() => SessionHistorySearchQuery = "";

    [RelayCommand]
    public async Task RefreshSessionHistoryAsync()
    {
        var session = _session;
        if (session is null || !CanListSessions) return;
        var epoch = ++_sessionHistoryEpoch;
        CancelPendingSessionEnrichment();
        var scope = SessionHistoryScope;
        SetUi(() =>
        {
            IsLoadingSessionHistory = true;
            IsLoadingMoreSessionHistory = false;
            IsEnrichingSessionHistory = false;
            SessionHistoryNextCursor = null;
            SessionHistoryError = null;
            SessionHistoryScopeNotice = null;
            _sessionHistoryFailedOnLoadMore = false;
        });
        try
        {
            var fetch = await FetchSessionHistoryPageAsync(session, scope, cursor: null);
            var currentId = session.SessionId;
            var canDelete = session.Initialized?.AgentCapabilities.SessionCapabilities.SupportsDelete == true && !fetch.IsLocalOnly;
            var now = SessionHistoryClock.GetUtcNow();
            var localTitles = CollectOctopusLocalTitles();
            var statsById = FetchPersistedSessionStats(fetch.Sessions.Select(static s => s.SessionId));

            List<AcpSessionListEntryViewModel>? createdEntries = null;
            SetUi(() =>
            {
                if (epoch != _sessionHistoryEpoch || !ReferenceEquals(_session, session)) return;
                RemoteSessions.Clear();
                createdEntries = new List<AcpSessionListEntryViewModel>(fetch.Sessions.Count);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var info in fetch.Sessions)
                {
                    if (!seen.Add(info.SessionId)) continue;
                    var entry = CreateSessionHistoryEntry(
                        info,
                        isCurrent: string.Equals(info.SessionId, currentId, StringComparison.Ordinal),
                        canDelete: canDelete,
                        scope: scope,
                        now: now,
                        localTitles: localTitles,
                        statsById: statsById);
                    RemoteSessions.Add(entry);
                    createdEntries.Add(entry);
                }
                SessionHistoryNextCursor = string.IsNullOrWhiteSpace(fetch.NextCursor) ? null : fetch.NextCursor;
                SessionHistoryScopeNotice = fetch.ScopeNotice;
                SessionHistoryRefreshedAt = now;
                RebuildFilteredSessionGroups();
            });

            if (createdEntries is { Count: > 0 } && !fetch.IsLocalOnly)
            {
                ScheduleBackgroundMetadataEnrichment(epoch, session, scope, createdEntries);
            }
        }
        catch (Exception ex)
        {
            SetUi(() =>
            {
                if (epoch != _sessionHistoryEpoch) return;
                _sessionHistoryFailedOnLoadMore = false;
                SessionHistoryError = ex.Message;
            });
        }
        finally
        {
            SetUi(() =>
            {
                if (epoch != _sessionHistoryEpoch) return;
                IsLoadingSessionHistory = false;
            });
        }
    }

    [RelayCommand(CanExecute = nameof(CanLoadMoreSessionHistory))]
    public async Task LoadMoreSessionHistoryAsync()
    {
        var session = _session;
        var cursor = SessionHistoryNextCursor;
        if (session is null || !CanListSessions || IsLoadingSessionHistory || IsLoadingMoreSessionHistory || string.IsNullOrWhiteSpace(cursor))
        {
            return;
        }
        var epoch = _sessionHistoryEpoch;
        var scope = SessionHistoryScope;
        SetUi(() =>
        {
            IsLoadingMoreSessionHistory = true;
            SessionHistoryError = null;
            _sessionHistoryFailedOnLoadMore = false;
        });
        try
        {
            var fetch = await FetchSessionHistoryPageAsync(session, scope, cursor: cursor);
            var currentId = session.SessionId;
            var canDelete = session.Initialized?.AgentCapabilities.SessionCapabilities.SupportsDelete == true && !fetch.IsLocalOnly;
            var now = SessionHistoryClock.GetUtcNow();
            var localTitles = CollectOctopusLocalTitles();
            var statsById = FetchPersistedSessionStats(fetch.Sessions.Select(static s => s.SessionId));

            List<AcpSessionListEntryViewModel>? addedEntries = null;
            SetUi(() =>
            {
                if (epoch != _sessionHistoryEpoch || !ReferenceEquals(_session, session)) return;
                var seen = new HashSet<string>(RemoteSessions.Select(static s => s.SessionId), StringComparer.Ordinal);
                addedEntries = [];
                foreach (var info in fetch.Sessions)
                {
                    if (!seen.Add(info.SessionId)) continue;
                    var entry = CreateSessionHistoryEntry(
                        info,
                        isCurrent: string.Equals(info.SessionId, currentId, StringComparison.Ordinal),
                        canDelete: canDelete,
                        scope: scope,
                        now: now,
                        localTitles: localTitles,
                        statsById: statsById);
                    RemoteSessions.Add(entry);
                    addedEntries.Add(entry);
                }
                var nextCursor = string.IsNullOrWhiteSpace(fetch.NextCursor) ? null : fetch.NextCursor;
                if (string.Equals(nextCursor, cursor, StringComparison.Ordinal) && addedEntries.Count == 0)
                {
                    nextCursor = null;
                }
                SessionHistoryNextCursor = nextCursor;
                RebuildFilteredSessionGroups();
            });

            if (addedEntries is { Count: > 0 } && !fetch.IsLocalOnly)
            {
                ScheduleBackgroundMetadataEnrichment(epoch, session, scope, addedEntries);
            }
        }
        catch (Exception ex)
        {
            SetUi(() =>
            {
                if (epoch != _sessionHistoryEpoch) return;
                _sessionHistoryFailedOnLoadMore = true;
                SessionHistoryError = ex.Message;
            });
        }
        finally
        {
            SetUi(() =>
            {
                if (epoch != _sessionHistoryEpoch) return;
                IsLoadingMoreSessionHistory = false;
            });
        }
    }

    [RelayCommand]
    public Task RetrySessionHistoryAsync() =>
        _sessionHistoryFailedOnLoadMore && HasMoreSessionHistory
            ? LoadMoreSessionHistoryAsync()
            : RefreshSessionHistoryAsync();

    public async Task LoadSessionByIdAsync(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        IsSessionHistoryOpen = false;
        if (IsTurnActive || _isTurnActive) await CancelTurnAsync();
        ClearEditingTurnState(restoreDraft: false);
        _latestSessionCursorId = null;
        ResetStatsForNewSession();
        PersistAcpSessionId(sessionId);
        _item.AcpSessionId = sessionId;
        DisposeAndClearTimeline();
        ResetOrchestrationState();
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(HasTimeline));
        await ConnectAsync();
    }

    private async Task DeleteRemoteSessionAsync(string sessionId)
    {
        if (_session is null || string.IsNullOrWhiteSpace(sessionId)) return;
        try
        {
            await _session.DeleteSessionAsync(sessionId);
            SetUi(() =>
            {
                var found = RemoteSessions.FirstOrDefault(s => string.Equals(s.SessionId, sessionId, StringComparison.Ordinal));
                if (found is not null) RemoteSessions.Remove(found);
                RebuildFilteredSessionGroups();
            });
        }
        catch (Exception ex)
        {
            SetUi(() =>
            {
                ErrorBanner = ex.Message;
                OnPropertyChanged(nameof(HasErrorBanner));
            });
        }
    }

    private sealed record SessionHistoryFetchPage(
        IReadOnlyList<AcpSessionInfo> Sessions,
        string? NextCursor,
        string? ScopeNotice = null,
        bool IsLocalOnly = false);

    private async Task<SessionHistoryFetchPage> FetchSessionHistoryPageAsync(
        IAcpSession session,
        SessionHistoryScope scope,
        string? cursor)
    {
        var supportsAcpList = session.Initialized?.AgentCapabilities.SessionCapabilities.SupportsList == true;
        if (!supportsAcpList)
        {
            var localOnly = await LoadLocalFallbackSessionsAsync(scope).ConfigureAwait(false);
            return new SessionHistoryFetchPage(localOnly, NextCursor: null, IsLocalOnly: true);
        }

        if (scope == SessionHistoryScope.Workspace)
        {
            var result = await session.ListSessionsAsync(WorkingDirectory, cursor: cursor).ConfigureAwait(false);
            if (cursor is null && result.Sessions.Count == 0 && string.IsNullOrWhiteSpace(result.NextCursor))
            {
                var localFallback = await LoadLocalFallbackSessionsAsync(scope).ConfigureAwait(false);
                if (localFallback.Count > 0)
                {
                    return new SessionHistoryFetchPage(localFallback, NextCursor: null, IsLocalOnly: true);
                }
            }
            return new SessionHistoryFetchPage(result.Sessions, result.NextCursor);
        }

        if (scope == SessionHistoryScope.Project)
        {
            var projectPaths = CollectProjectScopePaths();
            try
            {
                var result = await session.ListSessionsAsync(workingDirectory: null, cursor: cursor).ConfigureAwait(false);
                var filtered = result.Sessions
                    .Where(s => string.IsNullOrWhiteSpace(s.Cwd) || SessionHistoryMetadataHelper.IsPathInProject(s.Cwd, projectPaths))
                    .ToList();
                if (cursor is null && filtered.Count == 0 && string.IsNullOrWhiteSpace(result.NextCursor))
                {
                    var localFallback = await LoadLocalFallbackSessionsAsync(scope).ConfigureAwait(false);
                    if (localFallback.Count > 0)
                    {
                        return new SessionHistoryFetchPage(localFallback, NextCursor: null, IsLocalOnly: true);
                    }
                }
                return new SessionHistoryFetchPage(filtered, result.NextCursor);
            }
            catch (Exception) when (cursor is null)
            {
                // Graceful fallback when an ACP agent requires a non-null cwd.
                var merged = new List<AcpSessionInfo>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var path in projectPaths)
                {
                    try
                    {
                        var page = await session.ListSessionsAsync(path, cursor: null).ConfigureAwait(false);
                        foreach (var info in page.Sessions)
                        {
                            if (seen.Add(info.SessionId))
                            {
                                if (string.IsNullOrWhiteSpace(info.Cwd)) info.Cwd = path;
                                merged.Add(info);
                            }
                        }
                    }
                    catch (Exception)
                    {
                    }
                }
                if (merged.Count == 0)
                {
                    var localFallback = await LoadLocalFallbackSessionsAsync(scope).ConfigureAwait(false);
                    if (localFallback.Count > 0)
                    {
                        return new SessionHistoryFetchPage(localFallback, NextCursor: null, IsLocalOnly: true);
                    }
                }
                return new SessionHistoryFetchPage(merged, NextCursor: null);
            }
        }

        // Scope == All
        try
        {
            var result = await session.ListSessionsAsync(workingDirectory: null, cursor: cursor).ConfigureAwait(false);
            if (cursor is null && result.Sessions.Count == 0 && string.IsNullOrWhiteSpace(result.NextCursor))
            {
                var localFallback = await LoadLocalFallbackSessionsAsync(scope).ConfigureAwait(false);
                if (localFallback.Count > 0)
                {
                    return new SessionHistoryFetchPage(localFallback, NextCursor: null, IsLocalOnly: true);
                }
            }
            return new SessionHistoryFetchPage(result.Sessions, result.NextCursor);
        }
        catch (Exception) when (cursor is null)
        {
            // Agent rejected null cwd: degrade gracefully to current workspace + local index across all workspaces.
            var merged = new List<AcpSessionInfo>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var notice = AppLangResources.Get(AppLangResourceKind.AgentGuiSessionHistoryScopeFallbackNotice);
            try
            {
                var workspacePage = await session.ListSessionsAsync(WorkingDirectory, cursor: null).ConfigureAwait(false);
                foreach (var info in workspacePage.Sessions)
                {
                    if (seen.Add(info.SessionId))
                    {
                        if (string.IsNullOrWhiteSpace(info.Cwd)) info.Cwd = WorkingDirectory;
                        merged.Add(info);
                    }
                }
            }
            catch (Exception)
            {
            }

            var localAll = await LoadLocalFallbackSessionsAsync(SessionHistoryScope.All).ConfigureAwait(false);
            foreach (var info in localAll)
            {
                if (seen.Add(info.SessionId))
                {
                    merged.Add(info);
                }
            }

            return new SessionHistoryFetchPage(merged, NextCursor: null, ScopeNotice: notice);
        }
    }

    private async Task<List<AcpSessionInfo>> LoadLocalFallbackSessionsAsync(SessionHistoryScope scope)
    {
        if (_agentSessions is null || !_agentSessions.CanRead(AgentId)) return [];
        try
        {
            IReadOnlyCollection<string>? filterPaths = scope switch
            {
                SessionHistoryScope.Workspace => string.IsNullOrWhiteSpace(WorkingDirectory) ? null : [WorkingDirectory],
                SessionHistoryScope.Project => CollectProjectScopePaths(),
                _ => null,
            };
            var local = await _agentSessions.ListLocalIndexAsync(
                _definition,
                projectPaths: filterPaths,
                extraAccountDirectories: CollectExtraSessionDirectories()).ConfigureAwait(false);
            foreach (var item in local)
            {
                _sessionMetadataCache[item.SessionId] = item;
            }
            return local.Select(ToAcpSessionInfo).ToList();
        }
        catch (Exception)
        {
            return [];
        }
    }

    private static AcpSessionInfo ToAcpSessionInfo(AgentSessionInfo local) => new()
    {
        SessionId = local.SessionId,
        Cwd = local.WorkingDirectory,
        Title = local.Title,
        Summary = local.Summary,
        SummaryRole = local.SummaryRole,
        Model = local.Model,
        MessageCount = local.MessageCount > 0 ? local.MessageCount : null,
        GitBranch = local.GitBranch,
        CreatedAt = local.StartedAt,
        UpdatedAt = local.UpdatedAt,
    };

    private AcpSessionListEntryViewModel CreateSessionHistoryEntry(
        AcpSessionInfo info,
        bool isCurrent,
        bool canDelete,
        SessionHistoryScope scope,
        DateTimeOffset now,
        Dictionary<string, string> localTitles,
        IReadOnlyDictionary<string, Octopus.Core.Usage.SessionStatsRecord> statsById)
    {
        var fallbackCwd = scope == SessionHistoryScope.Workspace ? WorkingDirectory : null;
        var entry = new AcpSessionListEntryViewModel(
            info,
            isCurrent: isCurrent,
            canDelete: canDelete,
            onLoad: LoadSessionByIdAsync,
            onDelete: DeleteRemoteSessionAsync,
            agentId: AgentId,
            agentName: AgentName,
            fallbackCwd: fallbackCwd,
            now: now,
            onCopyText: RequestCopyText);

        // 1. Apply any previously cached local session metadata synchronously (zero flicker on reopen/pagination).
        if (_sessionMetadataCache.TryGetValue(info.SessionId, out var cachedLocal))
        {
            entry.ApplyEnrichment(cachedLocal, now);
        }

        // 2. Apply Octopus local item title fallback (e.g., user renamed tab or auto-titled prompt).
        if (entry.HasFallbackTitle && localTitles.TryGetValue(info.SessionId, out var itemTitle))
        {
            entry.ApplyEnrichment(title: itemTitle, now: now);
        }

        // 3. Apply persisted session stats fallback (model, turns, updatedAt).
        if (statsById.TryGetValue(info.SessionId, out var stats))
        {
            entry.ApplyEnrichment(
                messageCount: stats.TurnCount > 0 ? stats.TurnCount * 2 : null,
                model: stats.Model,
                updatedAt: stats.UpdatedAt ?? stats.EndedAt,
                now: now);
        }

        return entry;
    }

    private void ScheduleBackgroundMetadataEnrichment(
        int epoch,
        IAcpSession session,
        SessionHistoryScope scope,
        List<AcpSessionListEntryViewModel> entries)
    {
        if (_agentSessions is null || !_agentSessions.CanRead(AgentId)) return;
        if (!entries.Any(static e => e.NeedsMetadataEnrichment)) return;

        CancelPendingSessionEnrichment();
        var cts = new CancellationTokenSource();
        _sessionEnrichCts = cts;
        var token = cts.Token;

        SetUi(() =>
        {
            if (epoch == _sessionHistoryEpoch) IsEnrichingSessionHistory = true;
        });

        var projectPaths = scope switch
        {
            SessionHistoryScope.Workspace => CollectWorkspacePathsForEnrichment(entries),
            SessionHistoryScope.Project => CollectProjectScopePaths(),
            _ => null,
        };
        var extraDirs = CollectExtraSessionDirectories();

        LastSessionHistoryEnrichmentTask = Task.Run(async () =>
        {
            try
            {
                var indexed = await _agentSessions.ListLocalIndexAsync(
                    _definition,
                    projectPaths: projectPaths,
                    extraAccountDirectories: extraDirs,
                    cancellationToken: token).ConfigureAwait(false);

                // If scoped lookup missed any entries (e.g. session has different/null cwd or relocated), try unscoped once.
                var lookup = new Dictionary<string, AgentSessionInfo>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in indexed)
                {
                    lookup[item.SessionId] = item;
                    _sessionMetadataCache[item.SessionId] = item;
                }

                var hasUnmatched = entries.Any(e => e.NeedsMetadataEnrichment && !lookup.ContainsKey(e.SessionId));
                if (hasUnmatched && projectPaths is not null && !token.IsCancellationRequested)
                {
                    var allLocal = await _agentSessions.ListLocalIndexAsync(
                        _definition,
                        projectPaths: null,
                        extraAccountDirectories: extraDirs,
                        cancellationToken: token).ConfigureAwait(false);
                    foreach (var item in allLocal)
                    {
                        lookup.TryAdd(item.SessionId, item);
                        _sessionMetadataCache[item.SessionId] = item;
                    }
                }

                if (token.IsCancellationRequested) return;
                var now = SessionHistoryClock.GetUtcNow();
                SetUi(() =>
                {
                    if (epoch != _sessionHistoryEpoch || !ReferenceEquals(_session, session)) return;
                    var anyChanged = false;
                    foreach (var entry in entries)
                    {
                        if (TryMatchLocalSession(entry.SessionId, lookup, out var local) && entry.ApplyEnrichment(local, now))
                        {
                            anyChanged = true;
                        }
                    }
                    if (anyChanged)
                    {
                        RebuildFilteredSessionGroups();
                    }
                });
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception)
            {
                // Enrichment is best-effort and must never break session listing.
            }
            finally
            {
                SetUi(() =>
                {
                    if (epoch == _sessionHistoryEpoch) IsEnrichingSessionHistory = false;
                });
            }
        }, token);
    }

    private static bool TryMatchLocalSession(
        string sessionId,
        Dictionary<string, AgentSessionInfo> lookup,
        out AgentSessionInfo info)
    {
        if (lookup.TryGetValue(sessionId, out info!)) return true;
        var shortId = SessionHistoryMetadataHelper.ShortenSessionId(sessionId);
        if (shortId.Length >= 8)
        {
            foreach (var candidate in lookup.Values)
            {
                if (candidate.SessionId.EndsWith(sessionId, StringComparison.OrdinalIgnoreCase)
                    || sessionId.EndsWith(candidate.SessionId, StringComparison.OrdinalIgnoreCase))
                {
                    info = candidate;
                    return true;
                }
            }
        }
        info = null!;
        return false;
    }

    private IReadOnlyCollection<string>? CollectWorkspacePathsForEnrichment(List<AcpSessionListEntryViewModel> entries)
    {
        var paths = new List<string>();
        if (!string.IsNullOrWhiteSpace(WorkingDirectory)) paths.Add(WorkingDirectory);
        foreach (var entry in entries)
        {
            if (!string.IsNullOrWhiteSpace(entry.Cwd)) paths.Add(entry.Cwd!);
        }
        return paths.Count == 0 ? null : paths;
    }

    private List<string> CollectProjectScopePaths()
    {
        var comparer = OperatingSystem.IsMacOS() || OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var seen = new HashSet<string>(comparer);
        var result = new List<string>();

        void Add(string? path)
        {
            var normalized = SessionHistoryMetadataHelper.NormalizePath(path);
            if (normalized.Length > 0 && seen.Add(normalized))
            {
                result.Add(normalized);
            }
        }

        Add(WorkingDirectory);
        Add(_project.Path);
        foreach (var prev in _project.PreviousPaths) Add(prev);
        foreach (var ws in _project.Workspaces) Add(ws.Path);
        if (ResolveAdditionalDirectories() is { } peers)
        {
            foreach (var peer in peers) Add(peer);
        }
        return result;
    }

    private IReadOnlyCollection<string>? CollectExtraSessionDirectories()
    {
        var dirs = new List<string>();
        void CollectEnv(IReadOnlyDictionary<string, string>? env)
        {
            if (env is not { Count: > 0 }) return;
            foreach (var key in (string[])["PI_CODING_AGENT_DIR", "PI_CODING_AGENT_SESSION_DIR", "CLAUDE_CONFIG_DIR", "CODEX_HOME"])
            {
                if (env.TryGetValue(key, out var dir) && !string.IsNullOrWhiteSpace(dir))
                {
                    dirs.Add(dir);
                }
            }
        }
        CollectEnv(_item.Launch?.Env);
        CollectEnv(_settings.Current.Agents.ProfileOf(AgentId).Env);
        if (_appPaths is not null && AgentId is PiSessionSource.OmpId or PiSessionSource.PiId)
        {
            var providerHomes = Path.Combine(_appPaths.DataDirectory, "provider-homes", AgentId);
            if (Directory.Exists(providerHomes))
            {
                try
                {
                    dirs.AddRange(Directory.EnumerateDirectories(providerHomes));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        return dirs.Count == 0 ? null : dirs;
    }

    private Dictionary<string, string> CollectOctopusLocalTitles()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        void CollectFrom(Project project)
        {
            foreach (var item in project.Items)
            {
                if (item.Kind != ProjectItemKind.Agent || string.IsNullOrWhiteSpace(item.AcpSessionId)) continue;
                var title = item.DisplayTitle;
                if (string.IsNullOrWhiteSpace(title)
                    || string.Equals(title, AgentName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(title, AgentId, StringComparison.OrdinalIgnoreCase)
                    || SessionHistoryMetadataHelper.LooksLikeOpaqueSessionId(title, item.AcpSessionId))
                {
                    continue;
                }
                map.TryAdd(item.AcpSessionId!, title.Trim());
            }
        }

        CollectFrom(_project);
        foreach (var proj in _projects.Projects)
        {
            if (proj.Id != _project.Id) CollectFrom(proj);
        }
        return map;
    }

    private IReadOnlyDictionary<string, Octopus.Core.Usage.SessionStatsRecord> FetchPersistedSessionStats(IEnumerable<string> sessionIds)
    {
        if (_sessionStats is null)
        {
            return new Dictionary<string, Octopus.Core.Usage.SessionStatsRecord>(StringComparer.Ordinal);
        }
        try
        {
            return _sessionStats.GetBySessionIds(sessionIds);
        }
        catch (Exception)
        {
            return new Dictionary<string, Octopus.Core.Usage.SessionStatsRecord>(StringComparer.Ordinal);
        }
    }

    private void RebuildFilteredSessionGroups()
    {
        var matched = RemoteSessions
            .Where(e => SessionHistoryMetadataHelper.MatchesSearch(e, SessionHistorySearchQuery))
            .ToList();
        var sorted = SessionHistoryMetadataHelper.SortEntries(matched, SessionHistorySort);
        var groups = SessionHistoryMetadataHelper.GroupByWorkspace(
            sorted,
            WorkingDirectory,
            _sessionGroupExpandedStates,
            OnSessionGroupExpandedChanged);

        FilteredSessionGroups.Clear();
        foreach (var group in groups)
        {
            FilteredSessionGroups.Add(group);
        }

        _filteredSessionCount = sorted.Count;
        OnPropertyChanged(nameof(HasRemoteSessions));
        OnPropertyChanged(nameof(HasFilteredSessions));
        OnPropertyChanged(nameof(ShowEmptyRemoteSessions));
        OnPropertyChanged(nameof(ShowEmptySessionHistorySearch));
        OnPropertyChanged(nameof(ShowSwitchToAllScopeAction));
        OnPropertyChanged(nameof(TotalSessionCount));
        OnPropertyChanged(nameof(FilteredSessionCount));
        OnPropertyChanged(nameof(SessionHistoryCountText));
    }

    private void OnSessionGroupExpandedChanged(string workspaceKey, bool expanded)
    {
        _sessionGroupExpandedStates[workspaceKey] = expanded;
    }

    private void RefreshSessionHistoryRelativeTimes()
    {
        var now = SessionHistoryClock.GetUtcNow();
        foreach (var entry in RemoteSessions)
        {
            entry.RefreshRelativeTime(now);
        }
        OnPropertyChanged(nameof(SessionHistoryStatusText));
    }

    private void RequestCopyText(string text)
    {
        if (!string.IsNullOrWhiteSpace(text))
        {
            CopyTextRequested?.Invoke(this, text);
        }
    }

    private void CancelPendingSessionEnrichment()
    {
        var prev = Interlocked.Exchange(ref _sessionEnrichCts, null);
        if (prev is not null)
        {
            try { prev.Cancel(); } catch (ObjectDisposedException) { }
            prev.Dispose();
        }
    }
}
