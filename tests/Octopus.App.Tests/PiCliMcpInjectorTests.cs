using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Agents;
using Octopus.App.Collab;
using Octopus.App.Composition;
using Octopus.App.Runtime;
using Octopus.App.Services;
using Octopus.App.Terminals;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Core.Terminals;
using Octopus.Platform;
using Octopus.Storage;
using Octopus.Terminal;
using Xunit;

namespace Octopus.App.Tests;

public sealed class PiCliMcpInjectorTests
{
    [Fact]
    public async Task CollabCliMcpInjector_PiExtension_PlansSecretFreeScript_CleansUp_AndFailsClosed()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(session.Paths.CacheDirectory);

        var catalog = new AgentCatalog(session.Paths);
        var pi = catalog.Find("pi");
        Assert.NotNull(pi);
        Assert.Equal(AgentCliMcpModes.PiExtension, pi!.CliMcp?.Mode);
        Assert.Equal("0.99.0", pi.CliMcp?.MinVersion);

        var fakeForwarder = Path.Combine(session.Paths.CacheDirectory, "octopus-signal");
        await File.WriteAllTextAsync(fakeForwarder, "#!/bin/sh\n", ct);

        using var server = new CollabMcpServer();
        server.AttachHandler(new StubCollabToolHandler());
        Assert.True(server.Start());
        using var injector = new CollabCliMcpInjector(server, session.Paths, catalog);
        var item = new ProjectItem
        {
            Id = "pi-item-1",
            Kind = ProjectItemKind.Agent,
            AgentId = "pi",
            Title = "Pi Terminal",
        };

        // Fail closed on version below floor, missing version, or unrecognized executable.
        Assert.Null(injector.Plan(pi, item, fakeForwarder, "pi", installedVersion: "0.98.9"));
        Assert.Null(injector.Plan(pi, item, fakeForwarder, "pi", installedVersion: null));
        Assert.Null(injector.Plan(pi, item, fakeForwarder, "not-pi", installedVersion: "1.11.0"));

        var plan = injector.Plan(pi, item, fakeForwarder, "pi", installedVersion: "1.11.0");
        Assert.NotNull(plan);
        Assert.Equal(2, plan!.Arguments.Count);
        Assert.Equal("--extension", plan.Arguments[0]);
        var extPath = plan.Arguments[1];
        Assert.EndsWith(".mjs", extPath, StringComparison.Ordinal);
        Assert.True(File.Exists(extPath));

        var token = plan.Environment[CollabMcpServer.TokenEnvVariable];
        Assert.False(string.IsNullOrWhiteSpace(token));
        Assert.Equal(item.Id, plan.Environment[CollabMcpServer.ItemIdEnvVariable]);
        Assert.False(string.IsNullOrWhiteSpace(plan.Environment[CollabMcpServer.UrlEnvVariable]));

        var scriptText = await File.ReadAllTextAsync(extPath, ct);
        Assert.DoesNotContain(token, scriptText, StringComparison.Ordinal);
        Assert.Contains("registerMcpServer", scriptText, StringComparison.Ordinal);
        Assert.Contains("delete process.env[TOKEN_ENV]", scriptText, StringComparison.Ordinal);
        Assert.Contains("\"direct\"", scriptText, StringComparison.Ordinal);
        Assert.Contains("octopus-collab", scriptText, StringComparison.Ordinal);

        plan.Lease!.Dispose();
        Assert.False(File.Exists(extPath));
    }

    [Fact]
    public async Task OpenAgentTerminalTab_UsesItemLaunchService_AndAttachesPiCollabMcpExtension()
    {
        var ct = TestContext.Current.CancellationToken;
        var prevForwarder = Environment.GetEnvironmentVariable(ItemLaunchService.ForwarderVariable);
        AwAppHost.Reset();
        using var session = AwTestApp.Fresh();
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(session.Paths.CacheDirectory);
        var projectDir = Path.Combine(session.Paths.Root, "proj-open-term");
        var fakeBinDir = Path.Combine(session.Paths.Root, "fake-bin");
        Directory.CreateDirectory(projectDir);
        Directory.CreateDirectory(fakeBinDir);

        var fakePi = Path.Combine(fakeBinDir, OperatingSystem.IsWindows() ? "pi.cmd" : "pi");
        await File.WriteAllTextAsync(fakePi, OperatingSystem.IsWindows() ? "@echo off\r\n" : "#!/bin/sh\n", ct);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(fakePi, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var fakeForwarder = Path.Combine(session.Paths.CacheDirectory, OperatingSystem.IsWindows() ? "octopus-signal.exe" : "octopus-signal");
        await File.WriteAllTextAsync(fakeForwarder, "stub", ct);
        Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, fakeForwarder);

        try
        {
            AwAppHost.ConfigureOverrides = services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAppPaths>(session.Paths));
                services.Replace(ServiceDescriptor.Singleton<ISettingsStore>(session.Settings));
                services.Replace(ServiceDescriptor.Singleton<IAgentScanner>(new FixedPiScanner(fakePi, "1.11.0")));
                services.Replace(ServiceDescriptor.Singleton<ITerminalConnectionFactory>(new NoopTerminalConnectionFactory()));
            };
            session.Settings.Update(static s =>
            {
                s.Agents.Collab.Enabled = true;
                s.Agents.Collab.EnableTerminalBridge = true;
            });

            var server = AwAppHost.Get<CollabMcpServer>();
            server.AttachHandler(new StubCollabToolHandler());
            Assert.True(server.Start());

            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);
            var project = await runtime.AddProjectAsync(projectDir, "Pi Term Project", activate: true, ct);

            var launch = new AgentLaunchOptions
            {
                Env = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["PATH"] = fakeBinDir + Path.PathSeparator + (Environment.GetEnvironmentVariable("PATH") ?? string.Empty),
                },
            };
            var pane = runtime.OpenAgentTerminalTab("pi", launch);
            Assert.NotNull(pane);

            var created = Assert.Single(project.Items);
            Assert.Equal(ProjectItemKind.Agent, created.Kind);
            Assert.Equal("pi", created.AgentId);
            Assert.Equal(AgentSurface.Terminal, created.Surface);
            Assert.Null(created.RunCommand);

            var termView = Assert.IsType<AwTerminalTabView>(pane!.Content);
            Assert.NotNull(termView.State.LaunchSpec);
            var allArgs = string.Join(" ", termView.State.LaunchSpec!.Arguments);
            Assert.Contains("--extension", allArgs, StringComparison.Ordinal);
            Assert.True(termView.State.LaunchSpec.Environment.ContainsKey(CollabMcpServer.TokenEnvVariable));
            Assert.Contains(termView.State.AttachedMcpServers, static m => m.Name == CollabMcpServer.ServerName);
        }
        finally
        {
            AwAppHost.ConfigureOverrides = null;
            AwAppHost.Reset();
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, prevForwarder);
        }
    }

    private sealed class NoopTerminalConnectionFactory : ITerminalConnectionFactory
    {
        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows) =>
            throw new InvalidOperationException("Connection start not expected in this test.");
    }

    private sealed class FixedPiScanner(string path, string version) : IAgentScanner
    {
        private readonly AgentScanResult _result = new()
        {
            ScannedAt = DateTimeOffset.UtcNow,
            Installations = [new AgentInstallation { AgentId = "pi", Path = path, Version = version }],
        };
        public AgentScanResult Current => _result;
        public bool IsScanning => false;
        public event EventHandler? Changed { add { } remove { } }
        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(_result);
        public AgentInstallation? Find(string agentId) =>
            string.Equals(agentId, "pi", StringComparison.OrdinalIgnoreCase) ? _result.Installations[0] : null;
    }

    private sealed class StubCollabToolHandler : ICollabToolHandler
    {
        public JsonArray ListTools() => new();

        public Task<JsonObject> CallToolAsync(
            string callerItemId,
            string toolName,
            JsonObject? arguments,
            CancellationToken cancellationToken) =>
            Task.FromResult(new JsonObject());
    }
}
