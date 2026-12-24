using Octopus.Mobile.Notifications;

namespace Octopus.Mobile.iOS;

/// <summary>
/// Combines the iOS APNs device token (from <c>AppDelegate.RegisteredForRemoteNotifications</c>) and the active
/// ActivityKit <c>liveActivityToken</c> into a single <see cref="IMobilePushTokenProvider"/> synchronized to
/// <c>Octopus-Server</c> (<c>PUT /v1/devices/me/push-token</c>).
/// </summary>
public sealed class IosPushTokenProvider : IMobilePushTokenProvider
{
    private readonly Lock _gate = new();
    private string? _apnsToken;
    private string? _liveActivityToken;
    private MobilePushTokenSnapshot? _current;

    public MobilePushTokenSnapshot? Current
    {
        get
        {
            lock (_gate) return _current;
        }
    }

    public event Action? TokenChanged;

    public void UpdateApnsDeviceToken(NSData deviceToken)
    {
        if (deviceToken.Length == 0) return;
        var bytes = deviceToken.ToArray();
        var hex = Convert.ToHexStringLower(bytes);
        UpdateTokens(apnsToken: hex, liveActivityToken: null, updateApns: true, updateLive: false);
    }

    public void UpdateLiveActivityToken(string? hexToken)
    {
        var clean = string.IsNullOrWhiteSpace(hexToken) ? null : hexToken.Trim().ToLowerInvariant();
        UpdateTokens(apnsToken: null, liveActivityToken: clean, updateApns: false, updateLive: true);
    }

    private void UpdateTokens(string? apnsToken, string? liveActivityToken, bool updateApns, bool updateLive)
    {
        bool changed;
        lock (_gate)
        {
            if (updateApns) _apnsToken = apnsToken;
            if (updateLive) _liveActivityToken = liveActivityToken;

#if DEBUG
            const bool isSandbox = true;
#else
            const bool isSandbox = false;
#endif
            var next = !string.IsNullOrWhiteSpace(_apnsToken)
                ? new MobilePushTokenSnapshot("apns", _apnsToken!, _liveActivityToken, Sandbox: isSandbox)
                : null;
            changed = !Equals(_current, next);
            _current = next;
        }

        if (changed)
        {
            TokenChanged?.Invoke();
        }
    }
}
