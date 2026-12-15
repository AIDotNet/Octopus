using Octopus.Mobile.Common;
using Octopus.Mobile.Diagnostics;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Notifications;

/// <summary>
/// Drives <see cref="IMobileLiveStatusPlatform"/> from live cross-host workspace activity and pending approvals.
/// Enforces notification tiers, quiet hours, per-host mute, lock-screen sanitization, and automatic post-completion dismissal
/// (keeping capsule lifetimes strictly bounded per Android Live Updates / Xiaomi Super Island / iOS Live Activities guidelines).
/// </summary>
public sealed class LiveStatusCoordinator : IDisposable
{
    public static readonly TimeSpan DefaultCompletedLinger = TimeSpan.FromSeconds(30);

    private readonly IRemoteWorkspace _workspace;
    private readonly Func<IMobileLiveStatusPlatform> _platformProvider;
    private readonly TimeSpan _completedLinger;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();

    private MobileLiveStatusSnapshot? _lastSnapshot;
    private string? _lastWidgetFingerprint;
    private DateTimeOffset? _activeStartedAtUtc;
    private bool _wasActive;
    private int _knownPendingApprovalCount;
    private CancellationTokenSource? _clearLingerCts;
    private bool _disposed;

    public LiveStatusCoordinator(
        IRemoteWorkspace workspace,
        Func<IMobileLiveStatusPlatform> platformProvider,
        TimeSpan? completedLinger = null,
        TimeProvider? timeProvider = null)
    {
        _workspace = workspace;
        _platformProvider = platformProvider;
        _completedLinger = completedLinger ?? DefaultCompletedLinger;
        _timeProvider = timeProvider ?? TimeProvider.System;

        _workspace.BackgroundActivityChanged += OnBackgroundActivityChanged;
        MobilePreferences.Current.Changed += OnPreferencesChanged;
    }

    public LiveStatusCoordinator(
        IRemoteWorkspace workspace,
        IMobileLiveStatusPlatform platform,
        TimeSpan? completedLinger = null,
        TimeProvider? timeProvider = null)
        : this(workspace, () => platform, completedLinger, timeProvider)
    {
    }

    /// <summary>Recomputes the live status capsule snapshot from the current workspace and optional exact approval count.</summary>
    public void RefreshFromWorkspace(int? pendingApprovalCountOverride = null)
    {
        if (pendingApprovalCountOverride is { } count)
        {
            Volatile.Write(ref _knownPendingApprovalCount, Math.Max(0, count));
        }

        EvaluateAndDispatch();
    }

    private void OnBackgroundActivityChanged(BackgroundSessionActivityEvent evt)
    {
        EvaluateAndDispatch();
    }

    private void OnPreferencesChanged()
    {
        EvaluateAndDispatch();
    }

    private void EvaluateAndDispatch()
    {
        var platform = _platformProvider();
        var prefs = MobilePreferences.Current;
        var isMuted = !prefs.BackgroundNotificationsEnabled
            || prefs.NotificationTier == MobileNotificationTier.Silent
            || prefs.IsInQuietHours(_timeProvider.GetLocalNow());

        var (onlineHosts, totalHosts, recentItems, quickTargets) = MobileWidgetSnapshot.CollectWorkspaceContext(_workspace, prefs);

        if (isMuted)
        {
            ClearInternal(platform, resetWasActive: true, onlineHosts, totalHosts, isMuted: true, quickTargets);
            return;
        }

        var runningCount = 0;
        var waitingCount = 0;
        var errorCount = 0;
        RemoteSession? primaryApprovalSession = null;
        RemoteSession? primaryErrorSession = null;
        RemoteSession? primaryRunningSession = null;
        string? primaryHostName = null;
        string? primaryProjectName = null;

        try
        {
            foreach (var host in _workspace.Hosts)
            {
                if (!host.IsOnline || prefs.IsHostNotificationMuted(host.Id)) continue;
                foreach (var project in host.Projects)
                {
                    foreach (var session in project.Sessions)
                    {
                        switch (session.Activity)
                        {
                            case SessionActivity.Waiting:
                                waitingCount++;
                                primaryApprovalSession ??= session;
                                break;
                            case SessionActivity.Error:
                                errorCount++;
                                primaryErrorSession ??= session;
                                break;
                            case SessionActivity.Working:
                                runningCount++;
                                primaryRunningSession ??= session;
                                break;
                        }
                    }
                }
            }
        }
        catch (InvalidOperationException)
        {
            // Collection changed concurrently on UI thread; next tick will resync.
            return;
        }

        // ActionRequiredOnly suppresses pure running/completed noise, surfacing only actionable approvals & errors.
        if (prefs.NotificationTier == MobileNotificationTier.ActionRequiredOnly)
        {
            runningCount = 0;
        }

        var effectiveApprovalCount = Math.Max(waitingCount, Volatile.Read(ref _knownPendingApprovalCount));
        if (effectiveApprovalCount > 0 && waitingCount == 0 && runningCount == 0 && errorCount == 0)
        {
            // Confirm at least one unmuted online host exists before honoring cached approval count.
            var hasUnmutedOnlineHost = _workspace.Hosts.Any(h => h.IsOnline && !prefs.IsHostNotificationMuted(h.Id));
            if (!hasUnmutedOnlineHost) effectiveApprovalCount = 0;
        }

        var primarySession = primaryApprovalSession ?? primaryErrorSession ?? primaryRunningSession;
        if (primarySession is not null)
        {
            primaryHostName = primarySession.Project.Host.Name;
            primaryProjectName = primarySession.Project.Name;
        }

        MobileLiveStatusSnapshot? nextSnapshot = null;
        var scheduleClearAfterCompleted = false;
        var liveStatusChanged = false;

        lock (_gate)
        {
            if (_disposed) return;

            var nowUtc = _timeProvider.GetUtcNow();
            if (effectiveApprovalCount > 0)
            {
                CancelLingerLocked();
                _wasActive = true;
                _activeStartedAtUtc ??= nowUtc;
                nextSnapshot = BuildSnapshot(
                    MobileLiveStatusStage.WaitingApproval,
                    runningCount,
                    effectiveApprovalCount,
                    errorCount,
                    primaryHostName,
                    primaryProjectName,
                    primaryApprovalSession,
                    _activeStartedAtUtc.Value);
            }
            else if (errorCount > 0)
            {
                CancelLingerLocked();
                _wasActive = true;
                _activeStartedAtUtc ??= nowUtc;
                nextSnapshot = BuildSnapshot(
                    MobileLiveStatusStage.Error,
                    runningCount,
                    0,
                    errorCount,
                    primaryHostName,
                    primaryProjectName,
                    primaryErrorSession,
                    _activeStartedAtUtc.Value);
            }
            else if (runningCount > 0)
            {
                CancelLingerLocked();
                _wasActive = true;
                _activeStartedAtUtc ??= nowUtc;
                nextSnapshot = BuildSnapshot(
                    MobileLiveStatusStage.Running,
                    runningCount,
                    0,
                    0,
                    primaryHostName,
                    primaryProjectName,
                    primaryRunningSession,
                    _activeStartedAtUtc.Value);
            }
            else if (_wasActive && prefs.NotificationTier == MobileNotificationTier.All && prefs.NotifyCompleted)
            {
                _wasActive = false;
                var started = _activeStartedAtUtc ?? nowUtc;
                _activeStartedAtUtc = null;
                nextSnapshot = BuildSnapshot(
                    MobileLiveStatusStage.Completed,
                    0,
                    0,
                    0,
                    primaryHostName,
                    primaryProjectName,
                    session: null,
                    started);
                scheduleClearAfterCompleted = true;
            }
            else
            {
                _wasActive = false;
                _activeStartedAtUtc = null;
            }

            if (nextSnapshot is null)
            {
                if (_lastSnapshot is not null)
                {
                    CancelLingerLocked();
                    _lastSnapshot = null;
                    liveStatusChanged = true;
                }
            }
            else if (!nextSnapshot.Equals(_lastSnapshot))
            {
                _lastSnapshot = nextSnapshot;
                liveStatusChanged = true;
            }
        }

        try
        {
            if (liveStatusChanged && platform.IsSupported)
            {
                if (nextSnapshot is null)
                {
                    platform.Clear();
                }
                else
                {
                    platform.Update(nextSnapshot);
                    if (scheduleClearAfterCompleted)
                    {
                        ScheduleCompletedClear();
                    }
                }
            }

            var widgetSnapshot = nextSnapshot is null
                ? MobileWidgetSnapshot.CreateIdle(_timeProvider.GetUtcNow(), onlineHosts, totalHosts, isMuted: false, quickTargets)
                : MobileWidgetSnapshot.FromLiveStatus(nextSnapshot, _timeProvider.GetUtcNow(), onlineHosts, totalHosts, isMuted: false, recentItems, quickTargets);
            PersistWidgetSnapshotIfChanged(widgetSnapshot);
        }
        catch (Exception ex)
        {
            MobileDiagnostics.Warn("LIVE_STATUS", $"Live status platform update failed: {ex.Message}");
        }
    }

    private static MobileLiveStatusSnapshot BuildSnapshot(
        MobileLiveStatusStage stage,
        int runningCount,
        int pendingApprovalCount,
        int errorCount,
        string? hostName,
        string? projectName,
        RemoteSession? session,
        DateTimeOffset startedAtUtc)
    {
        var headline = stage switch
        {
            MobileLiveStatusStage.WaitingApproval => MobileLangResources.Format(MobileLangResourceKind.LiveStatusApprovalHeadline, pendingApprovalCount),
            MobileLiveStatusStage.Error => MobileLangResources.Format(MobileLangResourceKind.LiveStatusErrorHeadline, errorCount),
            MobileLiveStatusStage.Running => MobileLangResources.Format(MobileLangResourceKind.LiveStatusRunningHeadline, runningCount),
            _ => MobileLangResources.Get(MobileLangResourceKind.LiveStatusCompletedHeadline),
        };

        var shortChip = stage switch
        {
            MobileLiveStatusStage.WaitingApproval => MobileLangResources.Format(MobileLangResourceKind.LiveStatusShortApproval, pendingApprovalCount),
            MobileLiveStatusStage.Error => MobileLangResources.Format(MobileLangResourceKind.LiveStatusShortError, errorCount),
            MobileLiveStatusStage.Running => MobileLangResources.Format(MobileLangResourceKind.LiveStatusShortRunning, runningCount),
            _ => MobileLangResources.Get(MobileLangResourceKind.LiveStatusShortCompleted),
        };

        var subtitle = BackgroundNotificationMonitor.FormatSessionSummary(projectName ?? "", "", hostName ?? "");
        var progress = stage switch
        {
            MobileLiveStatusStage.Completed => 100,
            MobileLiveStatusStage.Error => 100,
            MobileLiveStatusStage.WaitingApproval => 70,
            MobileLiveStatusStage.Running => 40,
            _ => 0,
        };
        var isIndeterminate = stage == MobileLiveStatusStage.Running;

        var deepLink = session is not null
            ? SessionDeepLink.BuildUri(
                session.Project.Host.Id,
                session.Project.Id,
                session.Id,
                entryId: null,
                stage == MobileLiveStatusStage.WaitingApproval
                    ? MobileNotificationCategory.Approval
                    : stage == MobileLiveStatusStage.Error
                        ? MobileNotificationCategory.Failed
                        : MobileNotificationCategory.Completed)
            : "octopus://activity";

        return new MobileLiveStatusSnapshot(
            stage,
            runningCount,
            pendingApprovalCount,
            errorCount,
            BackgroundNotificationMonitor.SanitizeLockScreenText(headline, 48),
            BackgroundNotificationMonitor.SanitizeLockScreenText(subtitle, 64),
            BackgroundNotificationMonitor.SanitizeLockScreenText(shortChip, 10),
            progress,
            isIndeterminate,
            startedAtUtc,
            deepLink);
    }

    private void ScheduleCompletedClear()
    {
        CancellationTokenSource cts;
        lock (_gate)
        {
            if (_disposed) return;
            CancelLingerLocked();
            cts = new CancellationTokenSource();
            _clearLingerCts = cts;
        }

        _ = ClearAfterLingerAsync(cts);
    }

    private async Task ClearAfterLingerAsync(CancellationTokenSource cts)
    {
        try
        {
            if (_completedLinger > TimeSpan.Zero)
            {
                await Task.Delay(_completedLinger, _timeProvider, cts.Token).ConfigureAwait(false);
            }
            if (cts.IsCancellationRequested) return;
            var prefs = MobilePreferences.Current;
            var isMuted = !prefs.BackgroundNotificationsEnabled
                || prefs.NotificationTier == MobileNotificationTier.Silent
                || prefs.IsInQuietHours(_timeProvider.GetLocalNow());
            var (onlineHosts, totalHosts, _, quickTargets) = MobileWidgetSnapshot.CollectWorkspaceContext(_workspace, prefs);
            ClearInternal(_platformProvider(), resetWasActive: true, onlineHosts, totalHosts, isMuted, quickTargets);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void ClearInternal(
        IMobileLiveStatusPlatform platform,
        bool resetWasActive,
        int onlineHosts,
        int totalHosts,
        bool isMuted,
        List<MobileWidgetQuickTarget> quickTargets)
    {
        var shouldClear = false;
        lock (_gate)
        {
            CancelLingerLocked();
            if (resetWasActive)
            {
                _wasActive = false;
                _activeStartedAtUtc = null;
            }
            if (_lastSnapshot is not null)
            {
                _lastSnapshot = null;
                shouldClear = true;
            }
        }

        try
        {
            if (shouldClear && platform.IsSupported)
            {
                platform.Clear();
            }
            PersistWidgetSnapshotIfChanged(MobileWidgetSnapshot.CreateIdle(_timeProvider.GetUtcNow(), onlineHosts, totalHosts, isMuted, quickTargets));
        }
        catch (Exception ex)
        {
            MobileDiagnostics.Warn("LIVE_STATUS", $"Live status clear failed: {ex.Message}");
        }
    }

    private void PersistWidgetSnapshotIfChanged(MobileWidgetSnapshot snapshot)
    {
        var recentKey = string.Join("|", snapshot.RecentItems.Select(r => $"{r.Stage}:{r.Title}:{r.Subtitle}:{r.DeepLinkUri}"));
        var targetsKey = string.Join("|", snapshot.QuickTargets.Select(t => $"{t.Key}:{t.Label}:{t.IsOnline}"));
        var fingerprint = $"{snapshot.Stage}|{snapshot.RunningCount}|{snapshot.PendingApprovalCount}|{snapshot.ErrorCount}|{snapshot.OnlineHostCount}/{snapshot.TotalHostCount}|{snapshot.IsMuted}|{snapshot.Headline}|{snapshot.Subtitle}|{snapshot.PrimaryDeepLink}|{recentKey}|{targetsKey}";

        lock (_gate)
        {
            if (_disposed || string.Equals(_lastWidgetFingerprint, fingerprint, StringComparison.Ordinal))
            {
                return;
            }
            _lastWidgetFingerprint = fingerprint;
        }

        MobileHost.WidgetSnapshot.Save(snapshot);
        MobileHost.SystemTools.SyncDynamicShortcuts(snapshot.QuickTargets);
    }

    private void CancelLingerLocked()
    {
        var existing = _clearLingerCts;
        _clearLingerCts = null;
        if (existing is null) return;
        try { existing.Cancel(); } catch (ObjectDisposedException) { }
        try { existing.Dispose(); } catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            CancelLingerLocked();
            _lastSnapshot = null;
        }
        _workspace.BackgroundActivityChanged -= OnBackgroundActivityChanged;
        MobilePreferences.Current.Changed -= OnPreferencesChanged;
    }
}
