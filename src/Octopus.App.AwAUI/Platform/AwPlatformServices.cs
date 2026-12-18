using AwAUI.Platform;
using AwAUI.UI;

namespace Octopus.App.AwAUI.Platform;

/// <summary>Aggregates all AwAUI platform service adapters for the active host backend.</summary>
public sealed class AwPlatformServices : IDisposable
{
    public AwPlatformServices(PlatformBackend? platform, UIRoot? root = null)
    {
        Platform = platform;
        Dispatcher = new AwUiDispatcher(platform?.Dispatcher);
        Clipboard = new AwClipboard(() => root?.Input.Clipboard ?? platform?.Clipboard);
        StoragePicker = new AwStoragePicker(() => root?.StorageProvider ?? platform?.StorageProvider);
        Launcher = new AwLauncher(() => root?.Launcher ?? platform?.Launcher);
        Tray = new AwTrayService(platform?.GetService<TrayIconProvider>());
        Notifications = new AwNotificationService(platform?.Notifications ?? platform?.GetService<NotificationService>());
        AppearancePreference = platform?.GetService<IAppearancePreference>();
        ReducedMotionPreference = platform?.GetService<IReducedMotionPreference>();
    }

    public PlatformBackend? Platform { get; }
    public AwUiDispatcher Dispatcher { get; }
    public AwClipboard Clipboard { get; }
    public AwStoragePicker StoragePicker { get; }
    public AwLauncher Launcher { get; }
    public AwTrayService Tray { get; }
    public AwNotificationService Notifications { get; }
    public IAppearancePreference? AppearancePreference { get; }
    public IReducedMotionPreference? ReducedMotionPreference { get; }

    public void Dispose()
    {
        Tray.Dispose();
        Notifications.Dispose();
    }
}
