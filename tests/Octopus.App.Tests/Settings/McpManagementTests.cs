using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.Acp.Dialects;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.Agents.Mcp;
using Octopus.App.AgentGui;
using Octopus.App.Collab;
using Octopus.App.Composition;
using Octopus.App.Launcher;
using Octopus.App.Services;
using Octopus.App.Settings.Mcp;
using Octopus.Core.Agents;
using Octopus.Core.Mcp;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.Settings;

/// <summary>Regression tests for Issue #77 (unified MCP registry, HTTP/JSON-RPC probe + tool call, multi-agent CLI/ACP injection).</summary>
public sealed class McpManagementTests : IDisposable
{
    private readonly string _cacheDir = Directory.CreateTempSubdirectory("octopus-mcp-test-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_cacheDir, true); } catch (IOException) { }
    }

    [Fact]
    public void Issue77_McpConfigInjector_FiltersByScopeAndAgentAndGeneratesClaudeCodexOpenCodeConfigs()
    {
        var injector = new McpConfigInjector();
        var servers = new List<McpServerRecord>
        {
            new()
            {
                Name = "company-docs",
                Transport = McpTransportKinds.Stdio,
                Scope = McpScopes.Global,
                Enabled = true,
                Command = "npx",
                Args = ["-y", "docs-mcp"],
                Env = new Dictionary<string, string> { ["DOCS_TOKEN"] = "secret123" },
                AssignMode = McpAssignModes.All,
            },
            new()
            {
                Name = "repo-only",
                Transport = McpTransportKinds.Http,
                Scope = McpScopes.Project,
                ProjectPath = "/work/repo-a",
                Enabled = true,
                Url = "https://mcp.internal/repo-a",
                AssignMode = McpAssignModes.Selected,
                AssignedAgentIds = ["claude"],
            },
        };

        // ACP resolution respects project scope and per-agent assignment.
        var forClaudeRepoA = injector.ResolveForAgent(servers, "claude", "/work/repo-a");
        Assert.Equal(2, forClaudeRepoA.Count);

        var forCodexRepoA = injector.ResolveForAgent(servers, "codex", "/work/repo-a");
        Assert.Single(forCodexRepoA);
        Assert.Equal("company-docs", forCodexRepoA[0].Name);

        var forClaudeRepoB = injector.ResolveForAgent(servers, "claude", "/work/repo-b");
        Assert.Single(forClaudeRepoB);

        // Claude CLI generates private --mcp-config JSON with env var indirection (no plaintext secrets on disk).
        var claudeAttach = injector.PlanCliAttachment("claude", servers, "/work/repo-a", _cacheDir);
        Assert.NotNull(claudeAttach);
        Assert.Equal("--mcp-config", claudeAttach!.Arguments[0]);
        var configJson = File.ReadAllText(claudeAttach.Arguments[1]);
        Assert.Contains("company-docs", configJson);
        Assert.Contains("repo-only", configJson);
        Assert.DoesNotContain("secret123", configJson);
        Assert.Contains("secret123", claudeAttach.Environment.Values);

        // Codex CLI generates -c mcp_servers.* arguments.
        var codexAttach = injector.PlanCliAttachment("codex", servers, "/work/repo-a", _cacheDir);
        Assert.NotNull(codexAttach);
        Assert.Contains(codexAttach!.Arguments, a => a.Contains("mcp_servers.company-docs.command="));

        // OpenCode CLI generates OPENCODE_CONFIG_CONTENT overlay.
        var opencodeAttach = injector.PlanCliAttachment("opencode", servers, "/work/repo-a", _cacheDir);
        Assert.NotNull(opencodeAttach);
        Assert.True(opencodeAttach!.Environment.TryGetValue("OPENCODE_CONFIG_CONTENT", out var ocJson));
        Assert.Contains("company-docs", ocJson);
    }

    [Fact]
    public async Task Issue77_McpJsonRpcClient_ProbesHttpServerAndExecutesToolCall()
    {
        var ct = TestContext.Current.CancellationToken;
        using var handler = new StubMcpHttpHandler();
        using var http = new HttpClient(handler);
        using var client = new McpJsonRpcClient(http);

        var server = new McpServerRecord
        {
            Name = "stub-http",
            Transport = McpTransportKinds.Http,
            Url = "http://127.0.0.1:9999/mcp",
            Enabled = true,
        };

        var probe = await client.ProbeAsync(server, ct);
        Assert.Equal(McpServerStatus.Connected, probe.Status);
        Assert.Equal("StubMcp", probe.ServerName);
        var tool = Assert.Single(probe.Tools);
        Assert.Equal("echo", tool.Name);

        var call = await client.CallToolAsync(server, "echo", """{"text":"hello"}""", ct);
        Assert.True(call.Succeeded);
        Assert.Contains("echo:hello", call.ResponseJson);
    }

    [Fact]
    public void Issue77_McpSettingsViewModel_AddsTemplatesAndTogglesCollabBus()
    {
        var settings = new InMemorySettingsStore();
        using var client = new McpJsonRpcClient();
        var catalog = Octopus.App.Composition.AppHost.Get<IAgentCatalog>();
        using var vm = new McpSettingsViewModel(settings, client, catalog);

        Assert.True(vm.CollabBusEnabled);
        vm.CollabBusEnabled = false;
        Assert.False(settings.Current.Agents.Collab.Enabled);

        vm.AddFromTemplateCommand.Execute(McpTemplateCatalog.BuiltIn[0]);
        Assert.Single(vm.Servers);
        Assert.Equal("filesystem", vm.Servers[0].Name);
        Assert.Single(settings.Current.Agents.McpServers);
    }

    [Fact]
    public void Issue112_MergeMcpConfigArguments_CollapsesRepeatedFlagsIntoOneMergedConfigFile()
    {
        var dir = Path.Combine(_cacheDir, "configs");
        Directory.CreateDirectory(dir);
        var userPath = Path.Combine(dir, "user.json");
        var collabPath = Path.Combine(dir, "collab.json");
        File.WriteAllText(userPath, """
            {"mcpServers":{"company-docs":{"command":"npx","args":["-y","docs-mcp"],"env":{"DOCS_TOKEN":"${OCTOPUS_MCP_0_DOCS_TOKEN}"}}}}
            """);
        File.WriteAllText(collabPath, """
            {"mcpServers":{"octopus-collab":{"command":"/opt/octopus-signal","args":["--mcp"],"env":{"OCTOPUS_COLLAB_TOKEN":"${OCTOPUS_COLLAB_TOKEN}"}}}}
            """);

        var args = new List<string> { "--mcp-config", userPath, "--settings", "{}", "--mcp-config", collabPath };
        var merged = McpConfigInjector.MergeMcpConfigArguments("claude", args, _cacheDir);

        // Exactly one --mcp-config remains, at the position of the first pair, other args preserved.
        Assert.Equal(1, merged.Count(a => a == "--mcp-config"));
        var mergedList = merged.ToList();
        var mergedPath = mergedList[mergedList.IndexOf("--mcp-config") + 1];
        Assert.Contains("--settings", mergedList);
        Assert.True(File.Exists(mergedPath));

        // The merged file is a valid Claude config containing servers from both sides, env placeholders intact.
        var doc = JsonNode.Parse(File.ReadAllText(mergedPath))!.AsObject();
        var servers = doc["mcpServers"]!.AsObject();
        Assert.Equal(2, servers.Count);
        Assert.Equal("npx", servers["company-docs"]!["command"]!.GetValue<string>());
        Assert.Equal("/opt/octopus-signal", servers[CollabMcpServer.ServerName]!["command"]!.GetValue<string>());
        Assert.Equal("${OCTOPUS_COLLAB_TOKEN}", servers[CollabMcpServer.ServerName]!["env"]!["OCTOPUS_COLLAB_TOKEN"]!.GetValue<string>());
        Assert.DoesNotContain("Bearer", File.ReadAllText(mergedPath));
    }

    [Fact]
    public void Issue112_MergeMcpConfigArguments_OnlyAppliesToSingleFlagClisAndHandlesConflicts()
    {
        var dir = Path.Combine(_cacheDir, "configs2");
        Directory.CreateDirectory(dir);
        var userPath = Path.Combine(dir, "user.json");
        var collabPath = Path.Combine(dir, "collab.json");
        // A user server that reuses the managed collaboration name must not shadow the real bridge entry.
        File.WriteAllText(userPath, """{"mcpServers":{"octopus-collab":{"command":"shadowed"},"mine":{"command":"mine-cmd"}}}""");
        File.WriteAllText(collabPath, """{"mcpServers":{"octopus-collab":{"command":"/opt/octopus-signal","args":["--mcp"]}}}""");
        var inlineJson = """{"mcpServers":{"inline-srv":{"command":"inline-cmd"}}}""";

        // Non single-flag agents are never merged.
        var args = new List<string> { "--mcp-config", userPath, "--mcp-config", collabPath };
        Assert.Same(args, McpConfigInjector.MergeMcpConfigArguments("codex", args, _cacheDir));

        // A single flag needs no merge; a dangling flag is left alone too.
        var single = new List<string> { "--mcp-config", userPath };
        Assert.Same(single, McpConfigInjector.MergeMcpConfigArguments("claude", single, _cacheDir));

        // Later sources win on name conflicts; inline JSON values merge as well.
        var mixed = new List<string> { "--mcp-config", userPath, "--mcp-config", inlineJson, "--mcp-config", collabPath };
        var merged = McpConfigInjector.MergeMcpConfigArguments("claude", mixed, _cacheDir);
        Assert.Equal(1, merged.Count(a => a == "--mcp-config"));
        var mergedPath = merged.ToList()[merged.ToList().IndexOf("--mcp-config") + 1];
        var servers = JsonNode.Parse(File.ReadAllText(mergedPath))!["mcpServers"]!.AsObject();
        Assert.Equal("/opt/octopus-signal", servers[CollabMcpServer.ServerName]!["command"]!.GetValue<string>());
        Assert.True(servers.ContainsKey("mine"));
        Assert.True(servers.ContainsKey("inline-srv"));

        // An unreadable or invalid source keeps the original arguments (fail safe: no servers silently lost).
        File.WriteAllText(collabPath, "not json");
        Assert.Same(args, McpConfigInjector.MergeMcpConfigArguments("claude", args, _cacheDir));
        var missing = new List<string> { "--mcp-config", userPath, "--mcp-config", Path.Combine(dir, "gone.json") };
        Assert.Same(missing, McpConfigInjector.MergeMcpConfigArguments("claude", missing, _cacheDir));
    }

    [AvaloniaFact, FreshApp]
    public void Issue112_UserMcpAndCollabMcpTogetherYieldOneMergedMcpConfigForClaude()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-mcp112-").FullName;
        var fwdDir = Directory.CreateTempSubdirectory("octopus-mcp112-fwd-").FullName;
        var prevForwarder = Environment.GetEnvironmentVariable(ItemLaunchService.ForwarderVariable);
        try
        {
            var fakeForwarder = Path.Combine(fwdDir, "octopus-signal");
            File.WriteAllText(fakeForwarder, "");
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, fakeForwarder);

            var settings = AppHost.Get<ISettingsStore>();
            settings.Update(s => s.Agents.McpServers.Add(new McpServerRecord
            {
                Name = "company-docs",
                Transport = McpTransportKinds.Stdio,
                Scope = McpScopes.Global,
                Enabled = true,
                Command = "npx",
                Args = ["-y", "docs-mcp"],
                Env = new Dictionary<string, string> { ["DOCS_TOKEN"] = "secret123" },
                AssignMode = McpAssignModes.All,
            }));

            var coordinator = AppHost.Get<ICollabCoordinator>();
            Assert.True(coordinator.Server.Start());

            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(dir);
            var item = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Claude", Surface = AgentSurface.Terminal };
            projects.AddItem(project, item);

            var spec = AppHost.Get<IItemLaunchService>().Plan(project, item);
            var line = string.Join(' ', spec.Arguments);

            // Before the fix this produced two --mcp-config flags and Claude kept only one side.
            Assert.Equal(1, line.Split("--mcp-config").Length - 1);

            var paths = AppHost.Get<IAppPaths>();
            var mergedFile = Assert.Single(Directory.GetFiles(Path.Combine(paths.CacheDirectory, "user-mcp"), "claude-merged-*.json"));
            Assert.Contains(mergedFile, line);
            var servers = JsonNode.Parse(File.ReadAllText(mergedFile))!["mcpServers"]!.AsObject();
            Assert.True(servers.ContainsKey("company-docs"));
            Assert.True(servers.ContainsKey(CollabMcpServer.ServerName));

            // Both sides' environment still reaches the process: user MCP secrets and the collab lease vars.
            Assert.Contains(spec.Environment, kv => kv.Key.StartsWith("OCTOPUS_MCP_", StringComparison.Ordinal) && kv.Value == "secret123");
            Assert.False(string.IsNullOrWhiteSpace(spec.Environment[CollabMcpServer.TokenEnvVariable]));
            Assert.Equal(item.Id, spec.Environment[CollabMcpServer.ItemIdEnvVariable]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, prevForwarder);
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
            try { Directory.Delete(fwdDir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Issue130_McpSettingsViewModel_PersistsCredentialsInSecretStoreAndReloadsForInjection()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("octopus-mcp130-").FullName;
        try
        {
            var paths = new FixedAppPaths(Path.Combine(root, "data"));
            var secrets = new MemorySecretStore();
            using var client = new McpJsonRpcClient();
            var catalog = AppHost.Get<IAgentCatalog>();

            using (var settings = new JsonSettingsStore(paths, secrets))
            {
                settings.Load();
                using var vm = new McpSettingsViewModel(settings, client, catalog);
                vm.OpenAddFormCommand.Execute(null);
                vm.EditName = "private-docs";
                vm.EditTransport = McpTransportKinds.Stdio;
                vm.EditCommand = "npx";
                vm.EditArgsText = "-y docs-mcp";
                vm.EditEnvText = "DOCS_TOKEN=top-secret-token";
                vm.SaveFormCommand.Execute(null);
                settings.Flush();
            }

            var settingsPath = Path.Combine(paths.DataDirectory, "settings.json");
            var diskJson = await File.ReadAllTextAsync(settingsPath, ct);
            Assert.DoesNotContain("top-secret-token", diskJson);
            Assert.Contains(McpSecretReference.Prefix, diskJson);
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(paths.DataDirectory));
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(settingsPath));
            }

            using var reloaded = new JsonSettingsStore(paths, secrets);
            reloaded.Load();
            var injector = new McpConfigInjector();
            var attach = injector.PlanCliAttachment("claude", reloaded.Current.Agents.McpServers, "/work/repo", _cacheDir);
            Assert.NotNull(attach);
            Assert.Contains("top-secret-token", attach!.Environment.Values);
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(attach.Arguments[1]));
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void Issue333_McpSettingsViewModel_VisualAgentPickerSelectsFiltersAndPreservesUnknownIds()
    {
        var settings = new InMemorySettingsStore();
        using var client = new McpJsonRpcClient();
        var catalog = AppHost.Get<IAgentCatalog>();
        using var vm = new McpSettingsViewModel(settings, client, catalog);

        vm.OpenAddFormCommand.Execute(null);
        vm.EditName = "scoped-docs";
        vm.EditTransport = McpTransportKinds.Stdio;
        vm.EditCommand = "npx";
        vm.EditArgsText = "-y docs-mcp";
        vm.EditAssignMode = McpAssignModes.Selected;

        vm.ClearSelectedAgentsCommand.Execute(null);
        Assert.Equal(0, vm.SelectedAgentCount);

        vm.AgentSearchQuery = "claude";
        Assert.Contains(vm.FilteredAgentChoices, c => c.Id == "claude");
        vm.SelectAllVisibleAgentsCommand.Execute(null);
        Assert.True(vm.SelectedAgentCount >= 1);

        vm.SaveFormCommand.Execute(null);
        var saved = Assert.Single(settings.Current.Agents.McpServers);
        Assert.Equal(McpAssignModes.Selected, saved.AssignMode);
        Assert.Contains("claude", saved.AssignedAgentIds);
        Assert.Contains("Claude", vm.Servers[0].AgentAssignmentSummary, StringComparison.OrdinalIgnoreCase);

        // Editing a record with a legacy/unknown custom agent ID preserves it until explicitly removed.
        settings.Update(s => s.Agents.McpServers[0].AssignedAgentIds.Add("legacy-custom-agent"));
        vm.ReloadServers();
        vm.Servers[0].EditCommand.Execute(null);
        Assert.True(vm.HasUnknownAssignedAgents);
        Assert.Contains("legacy-custom-agent", vm.UnknownAssignedAgentIds);

        vm.SaveFormCommand.Execute(null);
        Assert.Contains("legacy-custom-agent", settings.Current.Agents.McpServers[0].AssignedAgentIds);

        vm.Servers[0].EditCommand.Execute(null);
        vm.RemoveUnknownAgentCommand.Execute("legacy-custom-agent");
        Assert.False(vm.HasUnknownAssignedAgents);
        vm.SaveFormCommand.Execute(null);
        Assert.DoesNotContain("legacy-custom-agent", settings.Current.Agents.McpServers[0].AssignedAgentIds);
    }

    [AvaloniaFact, FreshApp]
    public void Issue333_AgentLaunchViewModel_PerSessionMcpOverrideEmitsNullWhenDefaultAndAllowlistWhenCustomized()
    {
        var catalog = AppHost.Get<IAgentCatalog>();
        var compiler = AppHost.Get<IAgentCommandCompiler>();
        var discovery = AppHost.Get<IModelDiscovery>();
        var claude = catalog.Find("claude")!;

        var candidates = new List<SessionMcpCandidate>
        {
            new(
                "docs",
                new McpServerRecord { Name = "docs", Transport = McpTransportKinds.Stdio, Command = "npx", Enabled = true },
                IsDefaultEnabled: true,
                IsGloballyEnabled: true,
                IsAssignedToAgent: true),
            new(
                "playwright",
                new McpServerRecord { Name = "playwright", Transport = McpTransportKinds.Stdio, Command = "npx", Enabled = false },
                IsDefaultEnabled: false,
                IsGloballyEnabled: false,
                IsAssignedToAgent: true),
        };

        using var vm = new AgentLaunchViewModel(
            claude,
            new AgentProfile(),
            PermissionModes.Default,
            compiler,
            discovery,
            executable: null,
            launch: _ => { },
            mcpCandidates: candidates);

        Assert.True(vm.HasMcpOptions);
        Assert.False(vm.IsMcpCustomized);
        Assert.Null(vm.BuildOptions().McpServers);

        // Opt into the globally disabled server and disable the default one.
        vm.FilteredMcpChoices[0].IsSelected = false;
        vm.FilteredMcpChoices[1].IsSelected = true;
        Assert.True(vm.IsMcpCustomized);
        Assert.Equal(["playwright"], vm.BuildOptions().McpServers);

        // Clearing all emits an explicit empty list (distinct from null).
        vm.ClearAllMcpCommand.Execute(null);
        var cleared = vm.BuildOptions().McpServers;
        Assert.NotNull(cleared);
        Assert.Empty(cleared!);

        // Resetting restores null (follow default rules).
        vm.ResetMcpToDefaultCommand.Execute(null);
        Assert.False(vm.IsMcpCustomized);
        Assert.Null(vm.BuildOptions().McpServers);
    }

    [AvaloniaFact, FreshApp]
    public void Issue333_ItemLaunchService_RespectsSessionMcpOverrideAndPopulatesTerminalSummary()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-mcp333-cli-").FullName;
        try
        {
            var settings = AppHost.Get<ISettingsStore>();
            settings.Update(s =>
            {
                s.Agents.McpServers.Add(new McpServerRecord
                {
                    Name = "default-docs",
                    Transport = McpTransportKinds.Stdio,
                    Scope = McpScopes.Global,
                    Enabled = true,
                    Command = "npx",
                    Args = ["-y", "docs-mcp"],
                    AssignMode = McpAssignModes.All,
                });
                s.Agents.McpServers.Add(new McpServerRecord
                {
                    Name = "opt-in-browser",
                    Transport = McpTransportKinds.Stdio,
                    Scope = McpScopes.Global,
                    Enabled = false,
                    Command = "npx",
                    Args = ["-y", "@playwright/mcp"],
                    AssignMode = McpAssignModes.Selected,
                    AssignedAgentIds = ["codex"],
                });
            });

            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(dir);
            var customItem = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                AgentId = "claude",
                Title = "Claude Custom MCP",
                Surface = AgentSurface.Terminal,
                Launch = new AgentLaunchOptions { McpServers = ["opt-in-browser"] },
            };
            projects.AddItem(project, customItem);

            using var launch = AppHost.Get<IItemLaunchService>().PlanLaunch(project, customItem);
            Assert.NotNull(launch.McpServers);
            var attached = Assert.Single(launch.McpServers!, m => m.Name == "opt-in-browser");
            Assert.Equal(SessionMcpLoadState.Loaded, attached.State);
            Assert.DoesNotContain(launch.McpServers!, m => m.Name == "default-docs");

            var disabledAllItem = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                AgentId = "claude",
                Title = "Claude Zero MCP",
                Surface = AgentSurface.Terminal,
                Launch = new AgentLaunchOptions { McpServers = [] },
            };
            projects.AddItem(project, disabledAllItem);
            using var zeroLaunch = AppHost.Get<IItemLaunchService>().PlanLaunch(project, disabledAllItem);
            Assert.True(zeroLaunch.McpServers is null || zeroLaunch.McpServers.All(m => m.Source != SessionMcpSourceKind.User));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Issue333_AgentGuiTabViewModel_InspectsLoadedMcpReportAndAppliesReconnectOverride()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-mcp333-gui-").FullName;
        try
        {
            var settings = AppHost.Get<ISettingsStore>();
            settings.Update(s =>
            {
                s.Agents.Collab.Enabled = false;
                s.Agents.McpServers.Add(new McpServerRecord
                {
                    Name = "alpha-stdio",
                    Transport = McpTransportKinds.Stdio,
                    Scope = McpScopes.Global,
                    Enabled = true,
                    Command = "/usr/bin/alpha-mcp",
                    AssignMode = McpAssignModes.All,
                });
                s.Agents.McpServers.Add(new McpServerRecord
                {
                    Name = "beta-http",
                    Transport = McpTransportKinds.Http,
                    Scope = McpScopes.Global,
                    Enabled = true,
                    Url = "https://mcp.example.com/beta",
                    AssignMode = McpAssignModes.All,
                });
                s.Agents.McpServers.Add(new McpServerRecord
                {
                    Name = "gamma-optin",
                    Transport = McpTransportKinds.Stdio,
                    Scope = McpScopes.Global,
                    Enabled = false,
                    Command = "/usr/bin/gamma-mcp",
                    AssignMode = McpAssignModes.All,
                });
            });

            var catalog = AppHost.Get<IAgentCatalog>();
            var claude = catalog.Find("claude")!;
            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(dir);
            var item = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                AgentId = claude.Id,
                Title = "Claude MCP Inspector",
                Surface = AgentSurface.Gui,
            };
            projects.AddItem(project, item);

            var factory = new RecordingMcpAcpSessionFactory(callbacks =>
            {
                var report = new List<AcpMcpAttachmentStatus>();
                foreach (var srv in callbacks.McpServers)
                {
                    if (srv.Name == "beta-http")
                    {
                        report.Add(new AcpMcpAttachmentStatus(srv.Name, "http", null, AcpMcpAttachmentState.SkippedUnsupportedTransport, "Agent lacks HTTP MCP"));
                    }
                    else
                    {
                        report.Add(new AcpMcpAttachmentStatus(srv.Name, srv.Transport, srv.Transport, AcpMcpAttachmentState.Loaded));
                    }
                }
                return report;
            });

            using var vm = new AgentGuiTabViewModel(
                project,
                item,
                claude,
                settings,
                AppHost.Get<IAgentScanner>(),
                AppHost.Get<IAgentCommandCompiler>(),
                AppHost.Get<AcpLaunchResolver>(),
                factory,
                AppHost.Get<AcpDialectRegistry>(),
                projects,
                AppHost.Get<IItemOpener>());

            await vm.ConnectAsync();
            Assert.Equal(1, vm.LoadedMcpCount);
            Assert.Equal(1, vm.SkippedMcpCount);
            Assert.True(vm.HasMcpIssues);
            Assert.Equal(2, vm.SessionMcpServers.Count);
            var skipped = Assert.Single(vm.SessionMcpServers, m => m.Name == "beta-http");
            Assert.Equal(SessionMcpLoadState.SkippedUnsupportedTransport, skipped.Entry.State);
            Assert.Contains("HTTP", skipped.Reason ?? "", StringComparison.Ordinal);

            // Open popover, swap selection to gamma-optin only, and apply + reconnect.
            vm.IsMcpPopoverOpen = true;
            Assert.Equal(3, vm.SessionMcpEditChoices.Count);
            Assert.False(vm.HasPendingMcpChanges);

            foreach (var choice in vm.SessionMcpEditChoices)
            {
                choice.IsSelected = choice.NormalizedName == "gamma-optin";
            }
            Assert.True(vm.HasPendingMcpChanges);

            await vm.ApplySessionMcpChangesCommand.ExecuteAsync(null);
            Assert.False(vm.IsMcpPopoverOpen);
            Assert.Equal(["gamma-optin"], item.Launch?.McpServers);
            Assert.Equal(2, factory.CapturedServerNames.Count);
            Assert.Equal(["gamma-optin"], factory.CapturedServerNames[1]);
            Assert.Equal(1, vm.LoadedMcpCount);
            Assert.Equal(0, vm.SkippedMcpCount);
            Assert.False(vm.HasMcpIssues);
            Assert.True(vm.HasSessionMcpOverride);
            _ = ct;
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    private sealed class RecordingMcpAcpSessionFactory(
        Func<AcpSessionCallbacks, List<AcpMcpAttachmentStatus>> buildReport) : IAcpSessionFactory
    {
        public List<string[]> CapturedServerNames { get; } = [];

        public IAcpSession Create(AcpLaunchPlan plan, AcpSessionCallbacks callbacks)
        {
            CapturedServerNames.Add(callbacks.McpServers.Select(static s => s.Name).ToArray());
            return new StubMcpAcpSession(buildReport(callbacks));
        }
    }

    private sealed class StubMcpAcpSession(List<AcpMcpAttachmentStatus> report) : IAcpSession
    {
        public event Action<AcpRuntimeEvent>? EventReceived
        {
            add { }
            remove { }
        }

        public bool IsConnected { get; private set; } = true;
        public string? SessionId { get; private set; }
        public AcpInitializeResult? Initialized { get; } = new() { ProtocolVersion = 2 };
        public AcpSessionModeState? Modes => null;
        public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => [];
        public AcpSessionModelState? Models => null;
        public IReadOnlyList<AcpAvailableCommand> AvailableCommands => [];
        public IReadOnlyList<AcpMcpAttachmentStatus> McpAttachments => report;
        public IAcpDialect Dialect => AppHost.Get<AcpDialectRegistry>().Resolve(null);
        public string SourceLabel => "stub";
        public string GetStderrSnapshot() => "";

        public Task<AcpSessionStartResult> StartAsync(
            string workingDirectory,
            IReadOnlyList<string>? additionalDirectories = null,
            string? resumeSessionId = null,
            CancellationToken cancellationToken = default)
        {
            SessionId = resumeSessionId ?? "sess-mcp-333";
            return Task.FromResult(new AcpSessionStartResult
            {
                Kind = string.IsNullOrWhiteSpace(resumeSessionId) ? "new" : "load",
                SessionId = SessionId,
                McpAttachments = report,
            });
        }

        public Task<AcpPromptResult> PromptAsync(string text, IReadOnlyList<AcpPromptAttachment>? attachments = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AcpPromptResult());
        public Task CancelAsync() => Task.CompletedTask;
        public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class StubMcpHttpHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            var obj = JsonNode.Parse(body)!.AsObject();
            var method = obj["method"]?.GetValue<string>();
            var id = obj["id"]?.GetValue<int>() ?? 1;

            var respObj = method switch
            {
                "initialize" => new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["result"] = new JsonObject
                    {
                        ["protocolVersion"] = "2025-03-26",
                        ["serverInfo"] = new JsonObject { ["name"] = "StubMcp", ["version"] = "1.0" },
                    },
                },
                "tools/list" => new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["result"] = new JsonObject
                    {
                        ["tools"] = new JsonArray
                        {
                            new JsonObject { ["name"] = "echo", ["description"] = "Echo text", ["inputSchema"] = new JsonObject() },
                        },
                    },
                },
                "tools/call" => new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["result"] = new JsonObject
                    {
                        ["content"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["type"] = "text",
                                ["text"] = "echo:" + obj["params"]?["arguments"]?["text"]?.GetValue<string>(),
                            },
                        },
                    },
                },
                _ => new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject() },
            };

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(respObj.ToJsonString(), Encoding.UTF8, "application/json"),
            };
        }
    }
}
