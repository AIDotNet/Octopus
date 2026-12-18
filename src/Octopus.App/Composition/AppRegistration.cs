using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.App.Appearance;
using Octopus.App.Bots;
using Octopus.App.Collab;
using Octopus.App.Common;
using Octopus.App.Common.Abstractions;
using Octopus.App.Explorer;
using Octopus.App.Plugins;
using Octopus.App.Settings;
using Octopus.App.Shell;
using Octopus.App.Updates;
using Octopus.Platform;
using Octopus.Runtime;
using Octopus.Storage;

namespace Octopus.App.Composition;

internal static class AppRegistration
{
    /// <summary>The app's own services and view models, one module per feature area.</summary>
    public static IServiceCollection AddOctopusApp(this IServiceCollection services)
    {
        services.AddSingleton<IUiDispatcher>(AvaloniaUiDispatcher.Instance);
        services.AddSingleton<IAppClipboard, AvaloniaAppClipboard>();
        services.AddSingleton<IAppStoragePicker, AvaloniaAppStoragePicker>();
        services.AddSingleton<IAppLauncher, AvaloniaAppLauncher>();
        services.AddSingleton<IAppNotificationService, AvaloniaAppNotificationService>();
        services.AddSingleton<IAppTrayService, AvaloniaAppTrayService>();
        services.AddSingleton<IAppWindowService, AvaloniaAppWindowService>();
        services.AddSingleton<ThemeService>();
        services.AddSingleton<SystemConnectivityMonitor>();
        services.AddSingleton<ISystemFontCatalog, SystemFontCatalog>();
        services.AddSingleton<IWindowsTerminalFontCatalog, WindowsTerminalFontCatalog>();
        services.AddSingleton<Octopus.Agents.Engine.IEngineCatalog>(EngineCatalogFactory.Create);
        ShellModule.Register(services);       // shell, sidebar, workspace, launcher, terminals, files, dialogs
        CollabModule.Register(services);      // multi-agent collaboration bus, local MCP gateway, cross-session routing
        BotsModule.Register(services);        // bots: home directories, left bot tree panel, right bot panel
        SettingsModule.Register(services);    // settings pages
        ExplorerModule.Register(services);    // right panel: files and source control
        PluginsAppModule.Register(services);  // plugins: catalog, runtime, host modules, views
        // Debounce store writes in the desktop app (flushed on exit/dispose) to avoid redundant startup/runtime fsyncs.
        services.Replace(ServiceDescriptor.Singleton<IPluginStateStore>(sp =>
            new JsonPluginStateStore(sp.GetRequiredService<IAppPaths>(), JsonPluginStateStore.DefaultWriteDelay)));
        services.Replace(ServiceDescriptor.Singleton<IAccountStore>(sp =>
            new JsonAccountStore(sp.GetRequiredService<IAppPaths>(), JsonAccountStore.DefaultWriteDelay)));
        services.Replace(ServiceDescriptor.Singleton<IProviderStore>(sp =>
            new JsonProviderStore(sp.GetRequiredService<IAppPaths>(), JsonProviderStore.DefaultWriteDelay)));
        services.Replace(ServiceDescriptor.Singleton<ISandboxStore>(sp =>
            new JsonSandboxStore(sp.GetRequiredService<IAppPaths>(), JsonSandboxStore.DefaultWriteDelay)));
        // Defer secondary Bot overlay view models until Bot / Calendar mode is opened so cold startup skips their DI graphs.
        services.AddSingleton(sp => new Lazy<BotPanelViewModel>(() => sp.GetRequiredService<BotPanelViewModel>()));
        services.AddSingleton(sp => new Lazy<BotRightPanelViewModel>(() => sp.GetRequiredService<BotRightPanelViewModel>()));
        services.AddSingleton(sp => new Lazy<Octopus.App.Bots.Groups.BotGroupRightPanelViewModel>(() =>
            sp.GetRequiredService<Octopus.App.Bots.Groups.BotGroupRightPanelViewModel>()));
        services.AddSingleton(sp => new Lazy<Octopus.App.Bots.Calendar.BotCalendarViewModel>(() =>
            sp.GetRequiredService<Octopus.App.Bots.Calendar.BotCalendarViewModel>()));
        UpdatesAppModule.Register(services);  // automatic updates: the updater, its card and settings
        return services;
    }
}
