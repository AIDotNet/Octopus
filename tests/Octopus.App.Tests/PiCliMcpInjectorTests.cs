using System.Text.Json;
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
        Assert.Contains("function escapeConfigValue(value)", scriptText, StringComparison.Ordinal);
        Assert.Contains("Symbol.for(\"octopus.collab.piExtension.", scriptText, StringComparison.Ordinal);

        plan.Lease!.Dispose();
        Assert.False(File.Exists(extPath));
    }

    [Fact]
    public async Task CollabCliMcpInjector_PiExtension_EscapesConfigValuesInNode()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(session.Paths.CacheDirectory);

        var catalog = new AgentCatalog(session.Paths);
        var pi = catalog.Find("pi")!;
        var fakeForwarder = Path.Combine(session.Paths.CacheDirectory, "octopus-signal");
        await File.WriteAllTextAsync(fakeForwarder, "#!/bin/sh\n", ct);

        using var server = new CollabMcpServer();
        server.AttachHandler(new StubCollabToolHandler());
        Assert.True(server.Start());
        using var injector = new CollabCliMcpInjector(server, session.Paths, catalog);
        var item = new ProjectItem
        {
            Id = "pi-item-escape",
            Kind = ProjectItemKind.Agent,
            AgentId = "pi",
            Title = "Pi Escape",
        };

        var plan = injector.Plan(pi, item, fakeForwarder, "pi", installedVersion: "1.11.0");
        Assert.NotNull(plan);
        var extPath = plan!.Arguments[1];
        try
        {
            var scriptText = await File.ReadAllTextAsync(extPath, ct);
            Assert.Contains("replace(/\\$/g, () => \"$$\")", scriptText, StringComparison.Ordinal);

            System.Diagnostics.Process? findNode;
            try
            {
                findNode = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("node", "--version")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                });
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // Node is optional on dev machines; script content assertions above still apply.
                return;
            }
            using (findNode)
            {
                if (findNode is null) return;
                await findNode.WaitForExitAsync(ct);
                if (findNode.ExitCode != 0) return;
            }

            var runnerPath = Path.Combine(session.Paths.Root, "pi-ext-runner.mjs");
            var runnerScript =
                $"const m = await import({System.Text.Json.JsonSerializer.Serialize(new Uri(extPath).AbsoluteUri)});\n" +
                "let got = null;\n" +
                "m.default({ registerMcpServer: (name, cfg) => { got = { name, env: cfg.env }; } });\n" +
                "process.stdout.write(JSON.stringify(got));\n";
            await File.WriteAllTextAsync(runnerPath, runnerScript, ct);

            async Task<JsonElement> RunExtensionAsync(string url, string token, string itemId)
            {
                var psi = new System.Diagnostics.ProcessStartInfo("node", $"\"{runnerPath}\"")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                };
                psi.Environment[CollabMcpServer.UrlEnvVariable] = url;
                psi.Environment[CollabMcpServer.TokenEnvVariable] = token;
                psi.Environment[CollabMcpServer.ItemIdEnvVariable] = itemId;

                using var proc = System.Diagnostics.Process.Start(psi);
                Assert.NotNull(proc);
                var stdout = await proc.StandardOutput.ReadToEndAsync(ct);
                var stderr = await proc.StandardError.ReadToEndAsync(ct);
                await proc.WaitForExitAsync(ct);
                Assert.True(proc.ExitCode == 0, stderr);

                using var doc = JsonDocument.Parse(stdout);
                return doc.RootElement.GetProperty("env").Clone();
            }

            var env1 = await RunExtensionAsync("http://127.0.0.1:1234/$VAR/${FOO}", "!echo pwned", "pa$word1");
            Assert.Equal("http://127.0.0.1:1234/$$VAR/$${FOO}", env1.GetProperty(CollabMcpServer.UrlEnvVariable).GetString());
            Assert.Equal("$!echo pwned", env1.GetProperty(CollabMcpServer.TokenEnvVariable).GetString());
            Assert.Equal("pa$$word1", env1.GetProperty(CollabMcpServer.ItemIdEnvVariable).GetString());

            var env2 = await RunExtensionAsync("$!x", "pa$$word1", "$!x");
            Assert.Equal("$$!x", env2.GetProperty(CollabMcpServer.UrlEnvVariable).GetString());
            Assert.Equal("pa$$$$word1", env2.GetProperty(CollabMcpServer.TokenEnvVariable).GetString());
            Assert.Equal("$$!x", env2.GetProperty(CollabMcpServer.ItemIdEnvVariable).GetString());
        }
        finally
        {
            plan.Lease!.Dispose();
        }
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
            Assert.Equal(ProjectItemKind.Terminal, created.Kind);
            Assert.Equal("pi", created.AgentId);
            Assert.Equal(AgentSurface.Terminal, created.Surface);
            Assert.False(string.IsNullOrWhiteSpace(created.RunCommand));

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
