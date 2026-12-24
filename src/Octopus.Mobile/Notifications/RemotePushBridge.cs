using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Octopus.Mobile.Common;
using Octopus.Mobile.Diagnostics;
using Octopus.Mobile.Localization;
using Octopus.Remote.Relay;

namespace Octopus.Mobile.Notifications;

/// <summary>Platform push token snapshot reported by iOS (APNs + ActivityKit) or Android (FCM / MiPush).</summary>
public sealed record MobilePushTokenSnapshot(
    string Provider,
    string Token,
    string? LiveActivityToken = null,
    bool Sandbox = false);

/// <summary>Platform hook supplying native push registration tokens to the shared sync coordinator.</summary>
public interface IMobilePushTokenProvider
{
    MobilePushTokenSnapshot? Current { get; }

    event Action? TokenChanged;
}

public sealed class NoOpMobilePushTokenProvider : IMobilePushTokenProvider
{
    public static NoOpMobilePushTokenProvider Instance { get; } = new();

    private NoOpMobilePushTokenProvider()
    {
    }

    public MobilePushTokenSnapshot? Current => null;

    public event Action? TokenChanged
    {
        add { }
        remove { }
    }
}

/// <summary>
/// Synchronizes the phone's push token and notification preferences (<see cref="MobilePreferences"/>: tier,
/// quiet hours + local UTC offset, muted hosts) to <c>Octopus-Server</c> (<c>PUT/DELETE /v1/devices/me/push-token</c>).
/// </summary>
public sealed class RemotePushSyncCoordinator : IDisposable
{
    private readonly IMobilePushTokenProvider _tokenProvider;
    private readonly Func<PushTokenRegistrationPayload, CancellationToken, Task> _registerAsync;
    private readonly Func<CancellationToken, Task> _deleteAsync;
    private readonly Func<bool> _isSignedIn;
    private readonly TimeProvider _timeProvider;
    private bool _hasSeenToken;
    private bool _disposed;

    public RemotePushSyncCoordinator(
        IMobilePushTokenProvider tokenProvider,
        Func<PushTokenRegistrationPayload, CancellationToken, Task> registerAsync,
        Func<CancellationToken, Task> deleteAsync,
        Func<bool> isSignedIn,
        TimeProvider? timeProvider = null)
    {
        _tokenProvider = tokenProvider;
        _registerAsync = registerAsync;
        _deleteAsync = deleteAsync;
        _isSignedIn = isSignedIn;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _hasSeenToken = !string.IsNullOrWhiteSpace(_tokenProvider.Current?.Token);

        _tokenProvider.TokenChanged += OnInputsChanged;
        MobilePreferences.Current.Changed += OnInputsChanged;
    }

    public async Task SyncNowAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || !_isSignedIn()) return;
        if (ReferenceEquals(_tokenProvider, NoOpMobilePushTokenProvider.Instance)) return;

        var prefs = MobilePreferences.Current;
        var tokenSnapshot = _tokenProvider.Current;
        var hasValidToken = tokenSnapshot is not null && !string.IsNullOrWhiteSpace(tokenSnapshot.Token);
        if (hasValidToken) _hasSeenToken = true;

        try
        {
            if (!prefs.BackgroundNotificationsEnabled || !hasValidToken)
            {
                if (_hasSeenToken)
                {
                    await _deleteAsync(cancellationToken).ConfigureAwait(false);
                }
                return;
            }

            var tier = prefs.NotificationTier switch
            {
                MobileNotificationTier.ActionRequiredOnly => "action_only",
                MobileNotificationTier.Silent => "silent",
                _ => "all",
            };

            var payload = new PushTokenRegistrationPayload
            {
                Provider = tokenSnapshot!.Provider,
                Token = tokenSnapshot.Token,
                LiveActivityToken = tokenSnapshot.LiveActivityToken,
                Sandbox = tokenSnapshot.Sandbox,
                Locale = MobilePreferences.ResolveLanguageTag(prefs.LanguageMode).ToString(),
                NotificationTier = tier,
                NotifyApprovals = prefs.NotifyApprovals,
                NotifyCompleted = prefs.NotifyCompleted,
                NotifyFailed = prefs.NotifyFailed,
                QuietHoursEnabled = prefs.QuietHoursEnabled,
                QuietHoursStartHour = prefs.QuietHoursStartHour,
                QuietHoursEndHour = prefs.QuietHoursEndHour,
                TimezoneOffsetMinutes = (int)_timeProvider.LocalTimeZone.GetUtcOffset(_timeProvider.GetUtcNow()).TotalMinutes,
                MutedHostIds = [.. prefs.MutedNotificationHostIds],
            };

            await _registerAsync(payload, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or RelayException or OperationCanceledException)
        {
            MobileDiagnostics.Warn("PUSH", $"Remote push registration sync failed: {ex.Message}");
        }
    }

    private void OnInputsChanged() => _ = SyncNowAsync();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _tokenProvider.TokenChanged -= OnInputsChanged;
        MobilePreferences.Current.Changed -= OnInputsChanged;
    }
}

/// <summary>
/// Headless, UI-free decoder for incoming zero-plaintext Data Messages (FCM / MiPush / APNs).
/// Can run inside a lightweight Android background <c>Service</c> or <c>BroadcastReceiver</c> without booting Avalonia:
/// updates the live status capsule (Android 16 / Xiaomi Super Island Path A) and displays a sanitized local alert.
/// </summary>
public static class RemotePushPayloadHandler
{
    public static bool HandleJsonPayload(
        string jsonPayload,
        IMobileLiveStatusPlatform? liveStatus = null,
        IMobileNotificationPlatform? notifications = null,
        TimeProvider? timeProvider = null)
    {
        if (string.IsNullOrWhiteSpace(jsonPayload)) return false;
        Dictionary<string, string>? data;
        try
        {
            data = JsonSerializer.Deserialize(jsonPayload, RemotePushDataJsonContext.Default.DictionaryStringString);
        }
        catch (JsonException)
        {
            return false;
        }

        return data is not null && HandleDataMap(data, liveStatus, notifications, timeProvider);
    }

    public static bool HandleDataMap(
        IReadOnlyDictionary<string, string> data,
        IMobileLiveStatusPlatform? liveStatus = null,
        IMobileNotificationPlatform? notifications = null,
        TimeProvider? timeProvider = null)
    {
        if (!data.TryGetValue("event", out var eventKind) || string.IsNullOrWhiteSpace(eventKind))
        {
            return false;
        }

        var clock = timeProvider ?? TimeProvider.System;
        var prefs = MobilePreferences.Current;
        var hostId = data.TryGetValue("hostId", out var hid) ? hid : "";
        var rawHostName = data.TryGetValue("hostName", out var hname) ? hname : "Octopus";
        var safeHostName = BackgroundNotificationMonitor.SanitizeLockScreenText(rawHostName, 36);
        if (safeHostName.Length == 0) safeHostName = "Octopus";

        var livePlatform = liveStatus ?? MobileHost.LiveStatus;
        var notifPlatform = notifications ?? MobileHost.Notifications;

        if (!prefs.BackgroundNotificationsEnabled
            || prefs.NotificationTier == MobileNotificationTier.Silent
            || prefs.IsHostNotificationMuted(hostId)
            || prefs.IsInQuietHours(clock.GetLocalNow()))
        {
            if (livePlatform.IsSupported) livePlatform.Clear();
            return false;
        }

        var runningCount = ParseNonNegativeInt(data, "runningCount");
        var pendingApprovalCount = ParseNonNegativeInt(data, "pendingApprovalCount");
        var errorCount = ParseNonNegativeInt(data, "errorCount");
        var deepLink = data.TryGetValue("deepLink", out var link) && link.StartsWith("octopus://", StringComparison.OrdinalIgnoreCase)
            ? link
            : "octopus://activity";

        // 1. Update or clear live status capsule (Android 16 ProgressStyle / Xiaomi HyperOS 3 Super Island).
        if (livePlatform.IsSupported)
        {
            var effectiveRunning = prefs.NotificationTier == MobileNotificationTier.ActionRequiredOnly ? 0 : runningCount;
            if (pendingApprovalCount > 0 || errorCount > 0 || effectiveRunning > 0)
            {
                var stage = pendingApprovalCount > 0
                    ? MobileLiveStatusStage.WaitingApproval
                    : errorCount > 0
                        ? MobileLiveStatusStage.Error
                        : MobileLiveStatusStage.Running;

                var headline = stage switch
                {
                    MobileLiveStatusStage.WaitingApproval => MobileLangResources.Format(MobileLangResourceKind.LiveStatusApprovalHeadline, pendingApprovalCount),
                    MobileLiveStatusStage.Error => MobileLangResources.Format(MobileLangResourceKind.LiveStatusErrorHeadline, errorCount),
                    _ => MobileLangResources.Format(MobileLangResourceKind.LiveStatusRunningHeadline, effectiveRunning),
                };

                var shortChip = stage switch
                {
                    MobileLiveStatusStage.WaitingApproval => MobileLangResources.Format(MobileLangResourceKind.LiveStatusShortApproval, pendingApprovalCount),
                    MobileLiveStatusStage.Error => MobileLangResources.Format(MobileLangResourceKind.LiveStatusShortError, errorCount),
                    _ => MobileLangResources.Format(MobileLangResourceKind.LiveStatusShortRunning, effectiveRunning),
                };

                var snapshot = new MobileLiveStatusSnapshot(
                    stage,
                    effectiveRunning,
                    pendingApprovalCount,
                    errorCount,
                    BackgroundNotificationMonitor.SanitizeLockScreenText(headline, 48),
                    safeHostName,
                    BackgroundNotificationMonitor.SanitizeLockScreenText(shortChip, 10),
                    stage == MobileLiveStatusStage.WaitingApproval ? 70 : stage == MobileLiveStatusStage.Error ? 100 : 40,
                    stage == MobileLiveStatusStage.Running,
                    clock.GetUtcNow(),
                    deepLink);
                livePlatform.Update(snapshot);
                MobileHost.WidgetSnapshot.Save(MobileWidgetSnapshot.FromLiveStatus(snapshot, clock.GetUtcNow()));
            }
            else
            {
                livePlatform.Clear();
                MobileHost.WidgetSnapshot.Save(MobileWidgetSnapshot.CreateIdle(clock.GetUtcNow()));
            }
        }

        // 2. Display alert banner for discrete events (approval / failed / completed), honoring tier & category toggles.
        if (string.Equals(eventKind, "live_status", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        MobileNotificationCategory? category = eventKind.ToLowerInvariant() switch
        {
            "approval" => prefs.NotifyApprovals ? MobileNotificationCategory.Approval : null,
            "failed" => prefs.NotifyFailed ? MobileNotificationCategory.Failed : null,
            "completed" => prefs.NotificationTier == MobileNotificationTier.All && prefs.NotifyCompleted
                ? MobileNotificationCategory.Completed
                : null,
            _ => null,
        };
        if (category is null) return false;

        var title = category.Value switch
        {
            MobileNotificationCategory.Approval => MobileLangResources.Format(MobileLangResourceKind.NotificationApprovalTitle, safeHostName),
            MobileNotificationCategory.Failed => MobileLangResources.Format(MobileLangResourceKind.NotificationFailedTitle, safeHostName),
            _ => MobileLangResources.Format(MobileLangResourceKind.NotificationCompletedTitle, safeHostName),
        };

        var body = category.Value switch
        {
            MobileNotificationCategory.Approval => MobileLangResources.Format(MobileLangResourceKind.LiveStatusApprovalHeadline, Math.Max(1, pendingApprovalCount)),
            MobileNotificationCategory.Failed => MobileLangResources.Format(MobileLangResourceKind.LiveStatusErrorHeadline, Math.Max(1, errorCount)),
            _ => MobileLangResources.Get(MobileLangResourceKind.LiveStatusCompletedHeadline),
        };

        var identifier = $"push:{hostId}:{eventKind}:{Math.Abs(deepLink.GetHashCode(StringComparison.Ordinal))}";
        notifPlatform.Show(new MobileLocalNotification(identifier, category.Value, title, body, deepLink));
        return true;
    }

    private static int ParseNonNegativeInt(IReadOnlyDictionary<string, string> data, string key) =>
        data.TryGetValue(key, out var raw) && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0
            ? n
            : 0;
}

[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class RemotePushDataJsonContext : JsonSerializerContext;
