using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Octopus.Acp;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.App.Common;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.FileSystem;
using Octopus.Git;
using Octopus.Platform;
using Octopus.Remote.Protocol;
using Octopus.Sandbox;
using Octopus.Ssh;
using Octopus.Storage;
using Octopus.Terminal;
using Octopus.Terminal.MiniPty;

namespace Octopus.Runtime.Headless;

/// <summary>
/// Builds the <see cref="HelloMessage"/> advertised by pure headless hosts (<c>Octopus.Host</c> cloud sandboxes):
/// sets <c>TerminalBuild = null</c> so clients negotiate raw VT snapshots (<see cref="SnapshotFormats.Vt"/>) with
/// zero Avalonia, Skia, or <c>libghostty-vt</c> dependencies.
/// </summary>
public static class HeadlessHostHello
{
    private static string ResolveAppVersion() =>
        (Assembly.GetEntryAssembly() ?? typeof(HeadlessHostHello).Assembly).GetName().Version is { } v
            ? $"{v.Major}.{v.Minor}.{v.Build}"
            : "0.0.0";

    public static HelloMessage Build() => new()
    {
        Protocol = RemoteProtocol.Version,
        MinProtocol = RemoteProtocol.Version,
        MaxProtocol = RemoteProtocol.LatestVersion,
        AppVersion = ResolveAppVersion(),
        Capabilities =
        [
            "password-access",
            RemoteMethods.CapabilityWorkspace,
            RemoteMethods.CapabilityFiles,
            RemoteMethods.CapabilityGit,
            RemoteMethods.CapabilitySizeRelease,
            RemoteMethods.CapabilityBrowse,
            RemoteMethods.CapabilityAcpGui,
            RemoteMethods.CapabilityAcpV2,
            RemoteMethods.CapabilityAcpHistory,
            RemoteMethods.CapabilityAcpInbox,
            RemoteMethods.CapabilityUpload,
            RemoteMethods.CapabilitySessionResume,
            RemoteMethods.CapabilitySystemMetrics,
            RemoteMethods.CapabilitySystemSignal,
            RemoteMethods.CapabilityProcessRun,
            RemoteMethods.CapabilityProtocolV2,
            RemoteMethods.CapabilityCompression,
            RemoteMethods.CapabilityFileStream,
            RemoteMethods.CapabilityTransportQuic,
            RemoteMethods.CapabilityTransportP2p,
            RemoteMethods.CapabilityTransportMigrate,
            RemoteMethods.CapabilityProjectGroups,
            RemoteMethods.CapabilityLlmTunnel,
            RemoteMethods.CapabilitySshTunnels,
            RemoteMethods.CapabilityHostSettings,
            RemoteMethods.CapabilityHostConfigSync,
            RemoteMethods.CapabilityAgentModelDiscovery,
        ],
        TerminalBuild = null,
        Transport = TransportNegotiation.CreateDefault(),
    };
}

/// <summary>
/// Registers the complete pure-.NET headless runtime container (zero Avalonia/Skia/Arc/Jaunt/Ghostty).
/// The caller only registers the target OS platform (<c>AddLinuxPlatform</c> / <c>AddMacOSPlatform</c> /
/// <c>AddWindowsPlatform</c>) and any environment overrides before calling <c>BuildServiceProvider()</c>.
/// </summary>
public static class HeadlessRuntimeRegistration
{
    public static IServiceCollection AddOctopusHeadlessRuntime(this IServiceCollection services)
    {
        services.AddSingleton(new PathComparer(ignoreCase: OperatingSystem.IsMacOS() || OperatingSystem.IsWindows()));
        services.AddOctopusStorage();
        services.AddOctopusAgents();
        services.AddOctopusAcp();
        services.AddOctopusTerminal();
        services.AddMiniPtyTerminal();
        services.AddOctopusSandbox();
        services.AddSingleton<IFileTreeService, FileTreeService>();
        services.AddSingleton<IGitService, GitService>();
        services.AddSingleton<ISshHostCatalog>(_ => new SshHostCatalog(SshHostCatalog.UserHome));
        services.AddSingleton<ISshHostTester, SshHostTester>();
        services.AddSingleton<RemoteFiles>();
        services.AddSingleton<ISharedConnection>(sp => sp.GetRequiredService<RemoteFiles>());
        services.AddSingleton<IProcessHost, ProcessHost>();
        services.AddSingleton<ILocalPorts, LocalPorts>();
        services.AddSingleton<IProjectService, ProjectService>();
        services.AddSingleton<IItemLaunchService, ItemLaunchService>();
        services.AddSingleton<ITunnelService>(sp => new TunnelService(
            sp.GetRequiredService<IProcessHost>(),
            sp.GetRequiredService<ILocalPorts>(),
            sp.GetRequiredService<IProjectService>(),
            Path.Combine(sp.GetRequiredService<IAppPaths>().CacheDirectory, "tunnel-processes"),
            runner: sp.GetRequiredService<IProcessRunner>(),
            shared: sp.GetRequiredService<ISharedConnection>()));
        services.AddSingleton<RemoteIdentityProvider>();
        services.AddSingleton<RelayAccess>();
        services.AddSingleton<CoWorkIntegrationService>();
        services.AddSingleton<ICoWorkIntegrationState>(sp => sp.GetRequiredService<CoWorkIntegrationService>());
        services.AddSingleton<ICoWorkWalletService>(sp => sp.GetRequiredService<CoWorkIntegrationService>());
        services.AddSingleton<ICoWorkProviderBridge>(sp => sp.GetRequiredService<CoWorkIntegrationService>());
        services.AddSingleton<HeadlessAcpManager>();
        services.AddSingleton<HeadlessHostWorkspace>();
        services.AddSingleton<IHostWorkspaceRuntime>(sp => sp.GetRequiredService<HeadlessHostWorkspace>());
        services.AddSingleton<RemoteHostRuntime>(sp => new RemoteHostRuntime(
            sp.GetRequiredService<ISettingsStore>(),
            sp.GetRequiredService<RemoteIdentityProvider>(),
            sp.GetRequiredService<IHostWorkspaceRuntime>(),
            sp.GetService<RelayAccess>(),
            hello: HeadlessHostHello.Build(),
            isDark: static () => true));
        return services;
    }
}
