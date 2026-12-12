using System.Text.Json;
using System.Text.Json.Serialization;
using Android.Content;
using Octopus.Mobile.Common;
using Octopus.Mobile.Diagnostics;
using Octopus.Mobile.Notifications;

namespace Octopus.Mobile.Android;

/// <summary>
/// Persists the active Android push registration token (<c>fcm</c> or <c>mipush</c>) inside the app's private files
/// folder so <see cref="RemotePushSyncCoordinator"/> automatically syncs it to <c>Octopus-Server</c>.
/// </summary>
public sealed class AndroidPushTokenProvider : IMobilePushTokenProvider
{
    private const string FileName = "push-token.json";

    private readonly string _filePath;
    private readonly Lock _gate = new();
    private MobilePushTokenSnapshot? _current;

    public AndroidPushTokenProvider(string dataDirectory)
    {
        _filePath = Path.Combine(dataDirectory, FileName);
        _current = LoadInitial();
    }

    public MobilePushTokenSnapshot? Current
    {
        get
        {
            lock (_gate) return _current;
        }
    }

    public event Action? TokenChanged;

    /// <summary>Called by the FCM or MiPush receiver whenever the device receives or rotates a push token.</summary>
    public void UpdateToken(string provider, string token)
    {
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(token)) return;
        var next = new MobilePushTokenSnapshot(provider.Trim().ToLowerInvariant(), token.Trim());
        lock (_gate)
        {
            if (Equals(_current, next)) return;
            _current = next;
            SaveLocked(next);
        }
        TokenChanged?.Invoke();
    }

    private MobilePushTokenSnapshot? LoadInitial()
    {
        try
        {
            if (!File.Exists(_filePath)) return null;
            var json = File.ReadAllText(_filePath);
            var stored = JsonSerializer.Deserialize(json, AndroidPushTokenJsonContext.Default.StoredAndroidPushToken);
            if (stored is null || string.IsNullOrWhiteSpace(stored.Provider) || string.IsNullOrWhiteSpace(stored.Token))
            {
                return null;
            }
            return new MobilePushTokenSnapshot(stored.Provider, stored.Token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private void SaveLocked(MobilePushTokenSnapshot snapshot)
    {
        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var payload = new StoredAndroidPushToken { Provider = snapshot.Provider, Token = snapshot.Token };
            var json = JsonSerializer.Serialize(payload, AndroidPushTokenJsonContext.Default.StoredAndroidPushToken);
            var tmp = _filePath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _filePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MobileDiagnostics.Warn("PUSH", $"Failed to persist Android push token: {ex.Message}");
        }
    }
}

/// <summary>
/// Headless, zero-Avalonia entrypoint invoked by FCM (<c>FirebaseMessagingService</c>) or MiPush
/// (<c>PushMessageReceiver.OnReceivePassThroughMessage</c>) when a zero-plaintext data push arrives in the background:
/// refreshes Android 16 / Xiaomi Super Island live capsules, sanitized notifications, and Home Screen Widgets.
/// </summary>
public static class AndroidHeadlessPushDispatcher
{
    public static bool DispatchDataPayload(Context context, IReadOnlyDictionary<string, string> data)
    {
        var directory = Path.Combine(context.FilesDir!.AbsolutePath, "octopus");
        MobilePreferences.Current.Load(directory);

        var liveStatus = new AndroidLiveStatusPlatform(context);
        var notifications = new AndroidNotificationPlatform(context);
        var widgetStore = new JsonMobileWidgetSnapshotStore(directory, _ => AndroidStatusWidgetProvider.RequestUpdate(context));
        MobileHost.WidgetSnapshot = widgetStore;

        return RemotePushPayloadHandler.HandleDataMap(data, liveStatus, notifications);
    }

    public static bool DispatchJsonPayload(Context context, string jsonPayload)
    {
        var directory = Path.Combine(context.FilesDir!.AbsolutePath, "octopus");
        MobilePreferences.Current.Load(directory);

        var liveStatus = new AndroidLiveStatusPlatform(context);
        var notifications = new AndroidNotificationPlatform(context);
        var widgetStore = new JsonMobileWidgetSnapshotStore(directory, _ => AndroidStatusWidgetProvider.RequestUpdate(context));
        MobileHost.WidgetSnapshot = widgetStore;

        return RemotePushPayloadHandler.HandleJsonPayload(jsonPayload, liveStatus, notifications);
    }
}

internal sealed class StoredAndroidPushToken
{
    public string Provider { get; set; } = "";
    public string Token { get; set; } = "";
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(StoredAndroidPushToken))]
internal sealed partial class AndroidPushTokenJsonContext : JsonSerializerContext;
