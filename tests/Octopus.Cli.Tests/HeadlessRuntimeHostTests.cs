using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Runtime.Headless;
using Octopus.Storage;
using Xunit;

namespace Octopus.Cli.Tests;

public sealed class HeadlessRuntimeHostTests
{
    [Fact]
    public async Task AddOctopusHeadlessRuntime_BootsWithoutAvalonia_AndEnforcesTeamPolicy()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-runtime-host-").FullName;
        var projectDir = Path.Combine(tempDir, "workspace");
        Directory.CreateDirectory(projectDir);
        try
        {
            var services = new ServiceCollection();
            if (OperatingSystem.IsMacOS()) Octopus.Platform.MacOS.MacOSPlatformServiceCollectionExtensions.AddMacOSPlatform(services);
            else if (OperatingSystem.IsWindows()) Octopus.Platform.Windows.WindowsPlatformServiceCollectionExtensions.AddWindowsPlatform(services);
            else Octopus.Platform.Linux.LinuxPlatformServiceCollectionExtensions.AddLinuxPlatform(services);

            services.AddOctopusHeadlessRuntime();
            services.Replace(ServiceDescriptor.Singleton<IAppPaths>(new FixedAppPaths(tempDir)));
            services.Replace(ServiceDescriptor.Singleton<ISecretStore>(sp => new FileSecretStore(sp.GetRequiredService<IAppPaths>())));

            await using var provider = services.BuildServiceProvider();
            provider.GetRequiredService<ISettingsStore>().Load();

            var workspace = provider.GetRequiredService<HeadlessHostWorkspace>();
            var hostRuntime = provider.GetRequiredService<RemoteHostRuntime>();
            var projects = provider.GetRequiredService<IProjectService>();
            var teamConfig = provider.GetRequiredService<ITeamConfigService>();

            Assert.NotNull(provider.GetRequiredService<CoWorkIntegrationService>());
            Assert.NotNull(provider.GetRequiredService<ITunnelService>());
            Assert.NotNull(provider.GetRequiredService<IItemLaunchService>());
            Assert.False(workspace.HasActiveAgentTurns);
            Assert.False(hostRuntime.HasActiveAgentTurns);

            var hello = HeadlessHostHello.Build();
            Assert.Null(hello.TerminalBuild);
            Assert.DoesNotContain(RemoteMethods.CapabilityNativeSnapshot, hello.Capabilities);
            Assert.Contains(RemoteMethods.CapabilityGit, hello.Capabilities);
            Assert.Contains(RemoteMethods.CapabilityAcpGui, hello.Capabilities);
            Assert.Contains(RemoteMethods.CapabilitySystemMetrics, hello.Capabilities);
            Assert.Contains(RemoteMethods.CapabilityProcessRun, hello.Capabilities);
            Assert.Contains(RemoteMethods.CapabilitySshTunnels, hello.Capabilities);
            Assert.Contains(RemoteMethods.CapabilityLlmTunnel, hello.Capabilities);

            await workspace.InitializeAsync();
            var createdProject = await workspace.CreateProjectAsync(new CreateProjectMessage
            {
                Path = projectDir,
                Name = "workspace",
            });
            Assert.Single(projects.Projects);
            Assert.Equal(createdProject.Id, projects.Projects[0].Id);

            // Team Mode policy clamping + export guardrails + loopback proxy env injection
            const string teamId = "team-headless-1";
            workspace.HostTeamId = teamId;
            teamConfig.SetTeamCloudConfig(new TeamCloudConfigSnapshot(
                TeamId: teamId,
                Version: 1,
                CloudConfig: null,
                EnforcedPolicy: new TeamEnforcedPolicy
                {
                    MaxPermissionMode = PermissionModes.Default,
                    ForcedModel = "claude-sonnet-4-5",
                    DisallowWorkspaceExport = true,
                    DisallowHostConfigExport = true,
                }));

            Assert.True(workspace.IsWorkspaceExportDisallowed(createdProject.Id));
            Assert.True(workspace.IsHostConfigExportDisallowed());

            var proxy = new TeamSessionProxyContext(
                TeamId: teamId,
                AccountId: "acct-1",
                GrantToken: "grant-xyz",
                AnthropicBaseUrl: "http://127.0.0.1:41001/anthropic",
                OpenAiBaseUrl: "http://127.0.0.1:41001/openai");

            var itemMsg = await workspace.CreateItemAsync(new CreateItemMessage
            {
                ProjectId = createdProject.Id,
                Kind = ItemKinds.Agent,
                AgentId = "claude",
                Surface = ItemSurfaces.Gui,
                Permission = PermissionModes.Full,
                Model = "opus-unauthorized",
            }, proxy);

            var storedItem = projects.Projects[0].Items.Single(i => i.Id == itemMsg.Id);
            Assert.Equal(PermissionModes.Default, storedItem.Launch?.Permission);
            Assert.Equal("claude-sonnet-4-5", storedItem.Launch?.Model);
            Assert.Equal("http://127.0.0.1:41001/anthropic", storedItem.Launch?.Env?["ANTHROPIC_BASE_URL"]);
            Assert.Equal("oct-team-grant-xyz", storedItem.Launch?.Env?["ANTHROPIC_API_KEY"]);
            Assert.Equal(teamId, storedItem.Launch?.Env?["OCTOPUS_TEAM_ID"]);

            await Assert.ThrowsAsync<RemoteException>(() => workspace.SetConversationOptionAsync(new AcpSetOptionMessage
            {
                ItemId = itemMsg.Id,
                Kind = AcpOptionKinds.Permission,
                Value = PermissionModes.Full,
            }));

            await Assert.ThrowsAsync<RemoteException>(() => workspace.SetConversationOptionAsync(new AcpSetOptionMessage
            {
                ItemId = itemMsg.Id,
                Kind = AcpOptionKinds.Model,
                Value = "unauthorized-model",
            }));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
