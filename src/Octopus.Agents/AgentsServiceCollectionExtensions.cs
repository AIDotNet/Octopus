using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Agents.Accounts;
using Octopus.Agents.Mcp;
using Octopus.Agents.Probes;
using Octopus.Agents.Providers;
using Octopus.Agents.Providers.Subscription;
using Octopus.Agents.Sessions;
using Octopus.Agents.Signals;
using Octopus.Core.Usage;
using Octopus.Platform;
using Octopus.Storage;

namespace Octopus.Agents;

/// <summary>Registers the agent layer.</summary>
public static class AgentsServiceCollectionExtensions
{
    /// <summary>
    /// Adds the catalog, scanner, compiler, model discovery, signal hub, signal attach planner and probe runner as
    /// singletons. Expects the Platform services (<c>IAppPaths</c>, <c>IExecutableLocator</c>, <c>IProcessRunner</c>,
    /// <c>ILoginEnvironment</c>, <c>IShellCommandBuilder</c>) to be registered by the caller. The hub does nothing
    /// until <see cref="ISignalHub.Start"/> is called.
    /// </summary>
    public static IServiceCollection AddOctopusAgents(this IServiceCollection services)
    {
        services.AddSingleton<IAgentCatalog, AgentCatalog>();
        services.AddSingleton<IAgentDefinitionStore, AgentDefinitionStore>();
        services.AddSingleton<IAgentScanner>(sp =>
        {
            var settings = sp.GetService<ISettingsStore>();
            return new AgentScanner(
                sp.GetRequiredService<IAgentCatalog>(),
                sp.GetRequiredService<IExecutableLocator>(),
                sp.GetRequiredService<IProcessRunner>(),
                sp.GetRequiredService<ILoginEnvironment>(),
                sp.GetRequiredService<IAppPaths>(),
                preferredPath: id => settings?.Current.Agents.ProfileOf(id).PreferredPath);
        });
        services.TryAddSingleton(sp => new AgentReleaseClient(clock: sp.GetService<TimeProvider>()));
        services.TryAddSingleton(sp =>
        {
            var settings = sp.GetService<ISettingsStore>();
            return new ManagedNodeRuntime(
                sp.GetRequiredService<IAppPaths>(), () => settings?.Current.Agents.NpmRegistry, sp.GetService<TimeProvider>());
        });
        services.AddSingleton<IAgentInstaller>(sp =>
        {
            var settings = sp.GetService<ISettingsStore>();
            return new AgentInstaller(
                sp.GetRequiredService<IProcessRunner>(),
                sp.GetRequiredService<IExecutableLocator>(),
                sp.GetRequiredService<ILoginEnvironment>(),
                sp.GetRequiredService<IAppPaths>(),
                sp.GetRequiredService<AgentReleaseClient>(),
                () => settings?.Current.Agents.NpmRegistry,
                sp.GetRequiredService<ManagedNodeRuntime>());
        });
        services.AddSingleton<IAgentCommandCompiler, AgentCommandCompiler>();
        services.AddSingleton<IModelDiscovery, ModelDiscovery>();
        services.AddSingleton<ISystemProxy, SystemProxy>();
        services.AddSingleton<ISignalHub, SignalHub>();
        services.AddSingleton<ISignalAttachPlanner, SignalAttachPlanner>();
        services.AddSingleton<IMcpClient, McpJsonRpcClient>();
        services.AddSingleton<CodexBrowserAccessHost>(sp => new CodexBrowserAccessHost(sp.GetService<IAppPaths>()));
        services.AddSingleton<McpConfigInjector>(sp =>
        {
            var materializer = sp.GetRequiredService<ProviderMaterializer>();
            return new McpConfigInjector(
                CodexNativeConfigSync.NativeConfigPath(materializer.NativeHome),
                codexBrowserAccessHost: sp.GetRequiredService<CodexBrowserAccessHost>());
        });
        services.AddSingleton<Memory.IProjectMemoryService, Memory.ProjectMemoryService>();
        services.AddSingleton<IProbeRunner, ProbeRunner>();
        services.TryAddSingleton<IAccountStore, InMemoryAccountStore>();
        services.TryAddSingleton<IProviderStore, InMemoryProviderStore>();
        services.TryAddSingleton<ISecretStore, NoSecretStore>();
        services.AddSingleton<ProviderMaterializer>(sp => new ProviderMaterializer(sp.GetRequiredService<IAppPaths>()));
        services.AddSingleton<CodexNativeConfigWatcher>(sp => new CodexNativeConfigWatcher(sp.GetRequiredService<ProviderMaterializer>()));
        services.AddSingleton<IProviderSubscriptionService>(sp => new ProviderSubscriptionService(
            sp.GetRequiredService<IProviderStore>(),
            sp.GetRequiredService<ISecretStore>(),
            scanner: sp.GetService<IAgentScanner>(),
            catalog: sp.GetService<IAgentCatalog>(),
            agentAccounts: sp.GetService<IAgentAccountService>(),
            timeProvider: sp.GetService<TimeProvider>()));
        services.AddSingleton<IModelProviderService>(sp => new ModelProviderService(
            sp.GetRequiredService<IProviderStore>(),
            sp.GetRequiredService<ISecretStore>(),
            coworkFactory: () => sp.GetService<ICoWorkProviderBridge>(),
            teamBridgeFactory: () => sp.GetService<ITeamProviderBridge>(),
            subscriptionFactory: () => sp.GetService<IProviderSubscriptionService>()));
        services.AddSingleton<ILocalInferenceScanner, LocalInferenceScanner>();
        services.AddSingleton<IProviderDiagnosticsService>(sp => new ProviderDiagnosticsService(
            sp.GetRequiredService<IModelProviderService>(),
            coworkFactory: () => sp.GetService<ICoWorkProviderBridge>(),
            teamBridgeFactory: () => sp.GetService<ITeamProviderBridge>(),
            subscriptionFactory: () => sp.GetService<IProviderSubscriptionService>()));
        services.AddSingleton<IInlineAiClient>(sp => new InlineAiClient(
            sp.GetRequiredService<IModelProviderService>(),
            budgetGuard: sp.GetService<IUsageBudgetGuard>(),
            coworkFactory: () => sp.GetService<ICoWorkProviderBridge>()));
        services.AddSingleton<ProviderGateway>(sp => new ProviderGateway(
            sp.GetRequiredService<IModelProviderService>(),
            coworkFactory: () => sp.GetService<ICoWorkProviderBridge>(),
            teamBridgeFactory: () => sp.GetService<ITeamProviderBridge>(),
            subscriptionFactory: () => sp.GetService<IProviderSubscriptionService>(),
            timeProvider: sp.GetService<TimeProvider>()));
        services.AddSingleton<AgentTakeoverService>();
        services.AddSingleton<AgentGatewayService>();
        services.AddSingleton<IAgentBackendResolver>(sp => new AgentBackendResolver(
            sp.GetRequiredService<IModelProviderService>(),
            sp.GetRequiredService<ProviderMaterializer>(),
            sp.GetService<IAgentAccountService>(),
            sp.GetService<ICoWorkProviderBridge>(),
            sp.GetService<ITeamProviderBridge>(),
            sp.GetService<Octopus.Core.Projects.ITeamConfigService>(),
            sp.GetRequiredService<ProviderGateway>(),
            sp.GetRequiredService<AgentTakeoverService>(),
            sp.GetRequiredService<AgentGatewayService>(),
            () => sp.GetService<IRemoteAgentGateway>(),
            new DevinModelValidator(sp.GetRequiredService<IProcessRunner>(), sp.GetService<IAgentScanner>())));
        services.AddSingleton<AgentKeySetupService>();
        services.AddSingleton<IAgentAccountDiscovery>(sp => new AgentAccountDiscovery(
            sp.GetRequiredService<ISignalHub>(),
            sp.GetRequiredService<IAgentCatalog>(),
            sp.GetRequiredService<ILoginEnvironment>(),
            sp.GetRequiredService<IAppPaths>(),
            accountStore: sp.GetService<IAccountStore>()));
        services.AddSingleton<IAgentAccountService>(sp => new AgentAccountService(
            sp.GetRequiredService<IAccountStore>(),
            sp.GetRequiredService<IAppPaths>(),
            sp.GetRequiredService<ISecretStore>(),
            sp.GetRequiredService<IShellCommandBuilder>(),
            sp.GetService<ISignalHub>()));
        services.AddSingleton<ClaudeStatusLineBridge>();
        services.AddSingleton<ClaudeStatusLineWatcher>();
        // Session management (design/ui/会话管理方案.html): one reader per agent whose files are understood, and the converters.
        services.AddSingleton<ISessionSource, ClaudeSessionSource>();
        services.AddSingleton<ISessionSource, CodexSessionSource>();
        services.AddSingleton<ISessionSource, AgySessionSource>();
        services.AddSingleton<ISessionSource, GrokSessionSource>();
        services.AddSingleton<ISessionSource, DevinSessionSource>();
        services.AddSingleton<ISessionSource, OpenCodeSessionSource>();
        services.AddSingleton<ISessionSource>(_ => new PiSessionSource(PiSessionSource.OmpId));
        services.AddSingleton<ISessionSource>(_ => new PiSessionSource(PiSessionSource.PiId));
        services.AddSingleton<ISessionConverter, ClaudeAccountCopyConverter>(_ => new ClaudeAccountCopyConverter());
        services.AddSingleton<ISessionConverter, HandoffSessionConverter>(_ => new HandoffSessionConverter());
        services.AddSingleton<IAgentSessionService>(sp => new AgentSessionService(
            sp.GetRequiredService<IAgentAccountDiscovery>(),
            sp.GetServices<ISessionSource>(),
            sp.GetServices<ISessionConverter>()));
        return services;
    }
}
