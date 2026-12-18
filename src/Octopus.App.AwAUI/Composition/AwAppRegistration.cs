using System.Reflection;
using AwAUI.Platform;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.App.AwAUI.Appearance;
using Octopus.App.AwAUI.Dialogs;
using Octopus.App.AwAUI.Explorer;
using Octopus.App.AwAUI.Platform;
using Octopus.App.AwAUI.Runtime;
using Octopus.App.AwAUI.Shell;
using Octopus.App.AwAUI.Sidebar;
using Octopus.App.AwAUI.Workspace;
using Octopus.App.Common.Abstractions;
using Octopus.Core.Updates;
using Octopus.Platform;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Jaunt;
using Octopus.Plugins.Runtime;
using Octopus.Plugins.Security;
using Octopus.Runtime;
using Octopus.Runtime.Headless;
using Octopus.Storage;
using Octopus.Updates;

namespace Octopus.App.AwAUI.Composition;

/// <summary>
/// Registers the full AwAUI desktop service graph on top of <c>Octopus.Runtime</c>, <c>Octopus.Storage</c>,
/// <c>Octopus.Agents</c>, <c>Octopus.Acp</c>, <c>Octopus.Terminal.MiniPty</c>, <c>Octopus.Git</c>,
/// <c>Octopus.FileSystem</c>, <c>Octopus.Plugins</c> (+ Jaunt), and <c>Octopus.Updates</c>.
/// </summary>
internal static class AwAppRegistration
{
    public const string DevPluginsVariable = "OCTOPUS_DEV_PLUGINS";

    public static IServiceCollection AddOctopusAwAuiApp(
        this IServiceCollection services,
        PlatformBackend? platformBackend = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        // Register the UI-free Octopus runtime, storage, agents, ACP, MiniPty terminal, sandbox,
        // filesystem, git, bots, collab, and plugin host modules.
        services.AddOctopusHeadlessRuntime(new HeadlessRuntimeOptions
        {
            BuiltinPluginRoots = ResolveBuiltinPluginRoots(),
            DevPluginDirectories = static () => (Environment.GetEnvironmentVariable(DevPluginsVariable) ?? string.Empty)
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        });

        // Upgrade the plugin runtime factory to the real Jaunt JS engine.
        services.Replace(ServiceDescriptor.Singleton<IPluginRuntimeFactory, JauntPluginRuntimeFactory>());

        // Debounce store writes in the desktop app (flushed on exit/dispose) to avoid redundant fsyncs.
        services.Replace(ServiceDescriptor.Singleton<IPluginStateStore>(static sp =>
            new JsonPluginStateStore(sp.GetRequiredService<IAppPaths>(), JsonPluginStateStore.DefaultWriteDelay)));
        services.Replace(ServiceDescriptor.Singleton<IAccountStore>(static sp =>
            new JsonAccountStore(sp.GetRequiredService<IAppPaths>(), JsonAccountStore.DefaultWriteDelay)));
        services.Replace(ServiceDescriptor.Singleton<IProviderStore>(static sp =>
            new JsonProviderStore(sp.GetRequiredService<IAppPaths>(), JsonProviderStore.DefaultWriteDelay)));
        services.Replace(ServiceDescriptor.Singleton<ISandboxStore>(static sp =>
            new JsonSandboxStore(sp.GetRequiredService<IAppPaths>(), JsonSandboxStore.DefaultWriteDelay)));

        // Custom agent & skill discovery service (uses registered UserHome so tests stay isolated from real ~/).
        services.TryAddSingleton(static sp => new AgentCustomizationService(sp.GetService<UserHome>()?.Path));

        // Automatic updater backed by Octopus.Updates.
        RegisterUpdates(services);

        // AwAUI platform services, dispatcher bridge, theme, and workbench state models.
        services.AddSingleton(_ => new AwPlatformServices(platformBackend));
        services.AddSingleton<AwHostDispatcherAdapter>(static sp =>
            new AwHostDispatcherAdapter(sp.GetRequiredService<AwPlatformServices>().Dispatcher));
        services.AddSingleton<IUiDispatcher>(static sp => sp.GetRequiredService<AwHostDispatcherAdapter>());
        services.AddSingleton<IHostDispatcherBackend>(static sp => sp.GetRequiredService<AwHostDispatcherAdapter>());

        services.AddSingleton(static sp => new AwThemeService(
            sp.GetRequiredService<ISettingsStore>(),
            sp.GetRequiredService<AwPlatformServices>().AppearancePreference));

        services.AddSingleton<AwDialogCoordinator>();
        services.AddSingleton<IAwDialogService>(static sp => sp.GetRequiredService<AwDialogCoordinator>());
        services.AddSingleton<AwSidebarState>();
        services.AddSingleton(static sp => new LayoutCustomizerState(sp.GetRequiredService<ISettingsStore>()));
        services.AddSingleton<QuickJumpPaletteState>();
        services.AddSingleton<AwExplorerPanelState>();
        services.AddSingleton(static _ => new AwWarmAgentDocking());

        // End-to-end live workbench runtime coordinator.
        services.AddSingleton<AwWorkbenchRuntime>();

        return services;
    }

    private static string[] ResolveBuiltinPluginRoots()
    {
        var beside = Path.Combine(AppContext.BaseDirectory, "BuiltinPlugins");
        var bundle = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Resources", "BuiltinPlugins"));
        return OperatingSystem.IsMacOS() && Directory.Exists(bundle) ? [bundle] : [beside];
    }

    private static void RegisterUpdates(IServiceCollection services)
    {
        var version = typeof(AwAppRegistration).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        string? feed = null;
        string[]? keys = null;
        var development = false;
#if DEBUG
        feed = Environment.GetEnvironmentVariable("OCTOPUS_UPDATE_FEED") is { Length: > 0 } f ? f : null;
        keys = Environment.GetEnvironmentVariable("OCTOPUS_UPDATE_PUBKEY") is { Length: > 0 } k ? [k] : null;
        version = Environment.GetEnvironmentVariable("OCTOPUS_UPDATE_VERSION") is { Length: > 0 } v ? v : version;
        development = feed is null;
#endif
        var options = new UpdateOptions
        {
            CurrentVersion = AppVersion.TryParse(version, out var current) ? current : null,
            IsDevelopment = development,
        };
        services.AddOctopusUpdates(options, feed, keys);
    }
}
