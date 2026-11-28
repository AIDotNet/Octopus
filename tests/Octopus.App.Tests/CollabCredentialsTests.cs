using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.AgentGui;
using Octopus.App.Bots;
using Octopus.App.Collab;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Terminal.Avalonia;
using TKCode.Terminal.Core;
using Xunit;

namespace Octopus.App.Tests;

public sealed class CollabCredentialsTests
{
    private static async Task<HttpStatusCode> PostPingStatusAsync(HttpClient http, string endpointUrl, string bearerToken, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, endpointUrl)
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        using var res = await http.SendAsync(req, ct);
        return res.StatusCode;
    }

    private static string ExtractBearerToken(AcpMcpServerConfig config)
    {
        Assert.True(config.Headers.TryGetValue("Authorization", out var header));
        Assert.StartsWith("Bearer ", header, StringComparison.Ordinal);
        return header["Bearer ".Length..];
    }

    [AvaloniaFact, FreshApp]
    public void Codex_cli_attachment_omits_bearer_token_from_arguments_and_uses_env_vars()
    {
        var server = AppHost.Get<CollabMcpServer>();
        Assert.True(server.Start());
        var injector = AppHost.Get<CollabCliMcpInjector>();
        var catalog = AppHost.Get<IAgentCatalog>();

        var tmpDir = Directory.CreateTempSubdirectory("octopus-cred-codex-").FullName;
        try
        {
            var fakeForwarder = Path.Combine(tmpDir, "octopus-signal");
            File.WriteAllText(fakeForwarder, "");

            var item = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Codex CLI" };
            var first = injector.Plan(catalog.Find("codex")!, item, fakeForwarder);
            Assert.NotNull(first);
            var firstToken = first!.Environment[CollabMcpServer.TokenEnvVariable];
            Assert.False(string.IsNullOrWhiteSpace(firstToken));

            Assert.DoesNotContain(first.Arguments, a => a.Contains(firstToken, StringComparison.Ordinal));
            Assert.DoesNotContain(first.Arguments, a => a.Contains("mcp_servers.octopus_collab.env=", StringComparison.Ordinal));
            Assert.Contains(first.Arguments, a => a.Contains("mcp_servers.octopus_collab.command=", StringComparison.Ordinal));
            Assert.Contains(first.Arguments, a => a == "mcp_servers.octopus_collab.args=[\"--mcp\"]");
            Assert.Contains(first.Arguments, a =>
                a.Contains("mcp_servers.octopus_collab.env_vars=", StringComparison.Ordinal)
                && a.Contains(CollabMcpServer.UrlEnvVariable, StringComparison.Ordinal)
                && a.Contains(CollabMcpServer.TokenEnvVariable, StringComparison.Ordinal)
                && a.Contains(CollabMcpServer.ItemIdEnvVariable, StringComparison.Ordinal));
            Assert.True(server.TryAuthenticateBearer($"Bearer {firstToken}", out var caller));
            Assert.Equal(item.Id, caller);

            var second = injector.Plan(catalog.Find("codex")!, item, fakeForwarder);
            Assert.NotNull(second);
            var secondToken = second!.Environment[CollabMcpServer.TokenEnvVariable];
            Assert.NotEqual(firstToken, secondToken);
            Assert.False(server.TryAuthenticateBearer($"Bearer {firstToken}", out _));
            Assert.True(server.TryAuthenticateBearer($"Bearer {secondToken}", out _));
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void Claude_cli_attachment_omits_secret_from_config_file_and_enforces_private_storage()
    {
        var server = AppHost.Get<CollabMcpServer>();
        Assert.True(server.Start());
        var injector = AppHost.Get<CollabCliMcpInjector>();
        var catalog = AppHost.Get<IAgentCatalog>();

        var tmpDir = Directory.CreateTempSubdirectory("octopus-cred-claude-").FullName;
        try
        {
            var fakeForwarder = Path.Combine(tmpDir, "octopus-signal");
            File.WriteAllText(fakeForwarder, "");

            var item = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Claude CLI" };
            var attach = injector.Plan(catalog.Find("claude")!, item, fakeForwarder);
            Assert.NotNull(attach);
            Assert.Equal(2, attach!.Arguments.Count);
            Assert.Equal("--mcp-config", attach.Arguments[0]);

            var configPath = attach.Arguments[1];
            Assert.True(File.Exists(configPath));
            var token = attach.Environment[CollabMcpServer.TokenEnvVariable];
            Assert.False(string.IsNullOrWhiteSpace(token));

            var jsonText = File.ReadAllText(configPath);
            Assert.DoesNotContain(token, jsonText, StringComparison.Ordinal);

            var doc = JsonNode.Parse(jsonText)!.AsObject();
            var serverEntry = doc["mcpServers"]![CollabMcpServer.ServerName]!.AsObject();
            var envObj = serverEntry["env"]!.AsObject();
            Assert.Equal($"${{{CollabMcpServer.UrlEnvVariable}}}", envObj[CollabMcpServer.UrlEnvVariable]!.GetValue<string>());
            Assert.Equal($"${{{CollabMcpServer.TokenEnvVariable}}}", envObj[CollabMcpServer.TokenEnvVariable]!.GetValue<string>());
            Assert.Equal($"${{{CollabMcpServer.ItemIdEnvVariable}}}", envObj[CollabMcpServer.ItemIdEnvVariable]!.GetValue<string>());

            if (!OperatingSystem.IsWindows())
            {
                var dirMode = File.GetUnixFileMode(Path.GetDirectoryName(configPath)!);
                var fileMode = File.GetUnixFileMode(configPath);
                const UnixFileMode groupOther = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
                Assert.Equal(UnixFileMode.None, dirMode & groupOther);
                Assert.Equal(UnixFileMode.None, fileMode & groupOther);
            }

            injector.CleanupItem(item.Id);
            Assert.False(File.Exists(configPath));
            Assert.False(server.TryAuthenticateBearer($"Bearer {token}", out _));
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void Unsupported_cli_agents_missing_forwarder_and_symlinks_including_dangling_fail_closed()
    {
        var server = AppHost.Get<CollabMcpServer>();
        Assert.True(server.Start());
        var injector = AppHost.Get<CollabCliMcpInjector>();
        var catalog = AppHost.Get<IAgentCatalog>();
        var paths = AppHost.Get<IAppPaths>();

        var tmpDir = Directory.CreateTempSubdirectory("octopus-cred-failclosed-").FullName;
        try
        {
            var fakeForwarder = Path.Combine(tmpDir, "octopus-signal");
            File.WriteAllText(fakeForwarder, "");

            // Agents without a supported private CLI MCP attachment fail closed without issuing a token.
            var agyDef = catalog.Find("agy") ?? new AgentDefinition { Id = "agy", Name = "Antigravity" };
            var agyItem = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = agyDef.Id, Title = "Agy CLI" };
            Assert.Null(injector.Plan(agyDef, agyItem, fakeForwarder));

            var geminiDef = catalog.Find("gemini") ?? new AgentDefinition { Id = "gemini", Name = "Gemini" };
            var geminiItem = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = geminiDef.Id, Title = "Gemini CLI" };
            Assert.Null(injector.Plan(geminiDef, geminiItem, fakeForwarder));

            // Supported agents fail closed when the forwarder executable is missing.
            var codexItem = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Codex CLI" };
            Assert.Null(injector.Plan(catalog.Find("codex")!, codexItem, Path.Combine(tmpDir, "missing-forwarder")));

            var claudeItem = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Claude CLI" };
            Assert.Null(injector.Plan(catalog.Find("claude")!, claudeItem, null));

            if (!OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(paths.CacheDirectory);
                var collabDir = Path.Combine(paths.CacheDirectory, "collab-mcp");

                // 1. Existing symlink directory must be rejected fail-closed.
                var decoyTarget = Path.Combine(tmpDir, "decoy");
                Directory.CreateDirectory(decoyTarget);
                Directory.CreateSymbolicLink(collabDir, decoyTarget);
                Assert.Null(injector.Plan(catalog.Find("claude")!, claudeItem, fakeForwarder));
                Assert.Empty(Directory.GetFiles(decoyTarget));
                Directory.Delete(collabDir);

                // 2. Dangling symlink directory (target does not exist) must also be rejected fail-closed.
                var missingTarget = Path.Combine(tmpDir, "nonexistent-dir-target");
                Directory.CreateSymbolicLink(collabDir, missingTarget);
                Assert.Null(injector.Plan(catalog.Find("claude")!, claudeItem, fakeForwarder));
                Assert.False(Directory.Exists(missingTarget));
                File.Delete(collabDir);

                // 3. Dangling symlink config file inside a normal collab-mcp directory must be rejected fail-closed.
                Directory.CreateDirectory(collabDir);
                var danglingFileTarget = Path.Combine(tmpDir, "nonexistent-file-target.json");
                var configPath = Path.Combine(collabDir, $"{claudeItem.Id}.json");
                File.CreateSymbolicLink(configPath, danglingFileTarget);
                Assert.Null(injector.Plan(catalog.Find("claude")!, claudeItem, fakeForwarder));
                Assert.False(File.Exists(danglingFileTarget));
                Assert.NotNull(new FileInfo(configPath).LinkTarget);
            }
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Gui_session_rotates_token_on_reconnect_keeps_while_detached_and_revokes_on_release()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-cred-gui-").FullName;
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(dir);
            var item = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "opencode", Title = "OpenCode GUI", Surface = AgentSurface.Gui };
            projects.AddItem(project, item);

            var coordinator = AppHost.Get<ICollabCoordinator>();
            Assert.True(coordinator.Server.Start());

            var tabs = AppHost.Get<ITabContentRegistry>();
            var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
            var control = tabs.GetOrCreate(project, item);
            var vm = Assert.IsType<AgentGuiTabViewModel>(control.DataContext);

            await vm.ConnectAsync();
            var session1 = Assert.Single(fakeFactory.Created);
            var collab1 = Assert.Single(session1.Callbacks.McpServers, s => s.Name == CollabMcpServer.ServerName);
            var token1 = ExtractBearerToken(collab1);

            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
            Assert.Equal(HttpStatusCode.OK, await PostPingStatusAsync(http, coordinator.Server.EndpointUrl!, token1, ct));

            await vm.RestartAsync();
            Assert.Equal(2, fakeFactory.Created.Count);
            var collab2 = Assert.Single(fakeFactory.Created[1].Callbacks.McpServers, s => s.Name == CollabMcpServer.ServerName);
            var token2 = ExtractBearerToken(collab2);
            Assert.NotEqual(token1, token2);
            Assert.Equal(HttpStatusCode.Unauthorized, await PostPingStatusAsync(http, coordinator.Server.EndpointUrl!, token1, ct));
            Assert.Equal(HttpStatusCode.OK, await PostPingStatusAsync(http, coordinator.Server.EndpointUrl!, token2, ct));

            tabs.Detach(item.Id);
            Assert.Equal(HttpStatusCode.OK, await PostPingStatusAsync(http, coordinator.Server.EndpointUrl!, token2, ct));

            await tabs.ReleaseAsync(item.Id);
            Assert.Equal(HttpStatusCode.Unauthorized, await PostPingStatusAsync(http, coordinator.Server.EndpointUrl!, token2, ct));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Acp_start_failure_and_closed_event_revoke_credentials()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-cred-acp-fail-").FullName;
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(dir);
            var item = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "opencode", Title = "OpenCode GUI", Surface = AgentSurface.Gui };
            projects.AddItem(project, item);

            var coordinator = AppHost.Get<ICollabCoordinator>();
            Assert.True(coordinator.Server.Start());

            var tabs = AppHost.Get<ITabContentRegistry>();
            var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
            var control = tabs.GetOrCreate(project, item);
            var vm = Assert.IsType<AgentGuiTabViewModel>(control.DataContext);

            fakeFactory.ConfigureNext = session =>
            {
                session.StartHandler = (_, _) => throw new InvalidOperationException("synthetic start failure");
            };

            await vm.ConnectAsync();
            var failedSession = Assert.Single(fakeFactory.Created);
            var failedCollab = Assert.Single(failedSession.Callbacks.McpServers, s => s.Name == CollabMcpServer.ServerName);
            var failedToken = ExtractBearerToken(failedCollab);

            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
            Assert.Equal(HttpStatusCode.Unauthorized, await PostPingStatusAsync(http, coordinator.Server.EndpointUrl!, failedToken, ct));

            fakeFactory.ConfigureNext = null;
            await vm.ConnectAsync();
            Assert.Equal(2, fakeFactory.Created.Count);
            var liveSession = fakeFactory.Created[1];
            var liveCollab = Assert.Single(liveSession.Callbacks.McpServers, s => s.Name == CollabMcpServer.ServerName);
            var liveToken = ExtractBearerToken(liveCollab);
            Assert.Equal(HttpStatusCode.OK, await PostPingStatusAsync(http, coordinator.Server.EndpointUrl!, liveToken, ct));

            liveSession.Emit(new AcpClosedEvent(new IOException("synthetic crash")));
            Assert.Equal(HttpStatusCode.Unauthorized, await PostPingStatusAsync(http, coordinator.Server.EndpointUrl!, liveToken, ct));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Project_removal_and_terminal_tab_release_revoke_tokens_and_clean_config_files()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-cred-proj-").FullName;
        var fwdDir = Directory.CreateTempSubdirectory("octopus-cred-fwd-").FullName;
        try
        {
            var fakeForwarder = Path.Combine(fwdDir, "octopus-signal");
            File.WriteAllText(fakeForwarder, "");

            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(dir);
            var claudeItem = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Claude CLI", Surface = AgentSurface.Terminal };
            projects.AddItem(project, claudeItem);

            var coordinator = AppHost.Get<ICollabCoordinator>();
            Assert.True(coordinator.Server.Start());
            var injector = AppHost.Get<CollabCliMcpInjector>();
            var catalog = AppHost.Get<IAgentCatalog>();

            var attach = injector.Plan(catalog.Find("claude")!, claudeItem, fakeForwarder);
            Assert.NotNull(attach);
            var configPath = attach!.Arguments[1];
            var token = attach.Environment[CollabMcpServer.TokenEnvVariable];

            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
            Assert.Equal(HttpStatusCode.OK, await PostPingStatusAsync(http, coordinator.Server.EndpointUrl!, token, ct));
            Assert.True(File.Exists(configPath));

            projects.RemoveProject(project.Id);

            Assert.Equal(HttpStatusCode.Unauthorized, await PostPingStatusAsync(http, coordinator.Server.EndpointUrl!, token, ct));
            Assert.False(File.Exists(configPath));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
            try { Directory.Delete(fwdDir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Bot_schedule_mcp_token_rotates_on_reconnect_and_revokes_when_chat_closes()
    {
        var ct = TestContext.Current.CancellationToken;
        var bots = AppHost.Get<IBotService>();
        var botMcp = AppHost.Get<BotScheduleMcpServer>();
        Assert.True(botMcp.Start());

        var bot = bots.CreateBot(new NewBotRequest("SecBot", "opencode", "#2f9e63", null, null));
        var chat = bots.CreateChat(bot.Id, "opencode", "Task Chat")!;
        var cfg1 = botMcp.BuildAcpServerConfig(chat.Id);
        Assert.NotNull(cfg1);
        var token1 = ExtractBearerToken(cfg1!);

        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        Assert.Equal(HttpStatusCode.OK, await PostPingStatusAsync(http, cfg1!.Url!, token1, ct));

        var cfg2 = botMcp.BuildAcpServerConfig(chat.Id);
        Assert.NotNull(cfg2);
        var token2 = ExtractBearerToken(cfg2!);
        Assert.NotEqual(token1, token2);
        Assert.Equal(HttpStatusCode.Unauthorized, await PostPingStatusAsync(http, cfg1.Url!, token1, ct));
        Assert.Equal(HttpStatusCode.OK, await PostPingStatusAsync(http, cfg2!.Url!, token2, ct));

        bots.CloseChat(bot.Id, chat.Id);
        Assert.Equal(HttpStatusCode.Unauthorized, await PostPingStatusAsync(http, cfg2.Url!, token2, ct));
        Assert.Null(botMcp.BuildAcpServerConfig(chat.Id));
    }

    [AvaloniaFact, FreshApp]
    public void Shutdown_fences_late_credential_issuance_and_config_creation()
    {
        var server = AppHost.Get<CollabMcpServer>();
        Assert.True(server.Start());
        var injector = AppHost.Get<CollabCliMcpInjector>();
        var catalog = AppHost.Get<IAgentCatalog>();

        var tmpDir = Directory.CreateTempSubdirectory("octopus-cred-shutdown-").FullName;
        try
        {
            var fakeForwarder = Path.Combine(tmpDir, "octopus-signal");
            File.WriteAllText(fakeForwarder, "");

            var item = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Claude CLI" };
            var attach = injector.Plan(catalog.Find("claude")!, item, fakeForwarder);
            Assert.NotNull(attach);
            var token = attach!.Environment[CollabMcpServer.TokenEnvVariable];
            Assert.True(server.TryAuthenticateBearer($"Bearer {token}", out _));

            server.Dispose();

            Assert.False(server.IsRunning);
            Assert.False(server.TryAuthenticateBearer($"Bearer {token}", out _));
            Assert.Null(injector.Plan(catalog.Find("claude")!, item, fakeForwarder));
            Assert.Null(server.BuildAcpServerConfig(item.Id, fakeForwarder));
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void Disposing_stale_lease_handle_does_not_revoke_newer_token_or_config_of_same_lease_id()
    {
        var server = AppHost.Get<CollabMcpServer>();
        Assert.True(server.Start());
        var injector = AppHost.Get<CollabCliMcpInjector>();
        var catalog = AppHost.Get<IAgentCatalog>();

        var tmpDir = Directory.CreateTempSubdirectory("octopus-cred-gen-").FullName;
        try
        {
            var fakeForwarder = Path.Combine(tmpDir, "octopus-signal");
            File.WriteAllText(fakeForwarder, "");

            // 1. CollabCliMcpInjector.Plan reuses DefaultCliLeaseId ("cli") and same config path.
            var claudeItem = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Claude CLI" };
            var firstCli = injector.Plan(catalog.Find("claude")!, claudeItem, fakeForwarder);
            Assert.NotNull(firstCli);
            var firstCliToken = firstCli!.Environment[CollabMcpServer.TokenEnvVariable];
            var firstCliConfig = firstCli.Arguments[1];

            var secondCli = injector.Plan(catalog.Find("claude")!, claudeItem, fakeForwarder);
            Assert.NotNull(secondCli);
            var secondCliToken = secondCli!.Environment[CollabMcpServer.TokenEnvVariable];
            var secondCliConfig = secondCli.Arguments[1];
            Assert.Equal(firstCliConfig, secondCliConfig);
            Assert.NotEqual(firstCliToken, secondCliToken);

            // Disposing the superseded handle must NOT revoke the newer token or delete its config file.
            firstCli.Lease!.Dispose();
            Assert.True(server.TryAuthenticateBearer($"Bearer {secondCliToken}", out var cliCaller));
            Assert.Equal(claudeItem.Id, cliCaller);
            Assert.True(File.Exists(secondCliConfig));

            // Disposing the current handle DOES revoke the newer token and delete its config file.
            secondCli.Lease!.Dispose();
            Assert.False(server.TryAuthenticateBearer($"Bearer {secondCliToken}", out _));
            Assert.False(File.Exists(secondCliConfig));

            // 2. CollabMcpServer.TryBuildAcpServerConfigLease with explicit reused leaseId.
            const string sharedLeaseId = "reused-acp-lease";
            var acp1 = server.TryBuildAcpServerConfigLease(claudeItem.Id, fakeForwarder, sharedLeaseId);
            Assert.NotNull(acp1);
            var acpToken1 = ExtractBearerToken(acp1!.Value.Config);

            var acp2 = server.TryBuildAcpServerConfigLease(claudeItem.Id, fakeForwarder, sharedLeaseId);
            Assert.NotNull(acp2);
            var acpToken2 = ExtractBearerToken(acp2!.Value.Config);
            Assert.NotEqual(acpToken1, acpToken2);
            Assert.False(server.TryAuthenticateBearer($"Bearer {acpToken1}", out _));

            // Disposing the old TokenLeaseHandle must NOT revoke the newer token of the same leaseId.
            acp1.Value.Lease.Dispose();
            Assert.True(server.TryAuthenticateBearer($"Bearer {acpToken2}", out var acpCaller));
            Assert.Equal(claudeItem.Id, acpCaller);

            acp2.Value.Lease.Dispose();
            Assert.False(server.TryAuthenticateBearer($"Bearer {acpToken2}", out _));
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Bot_schedule_mcp_server_lease_lookup_from_background_thread_is_safe_and_rejects_closed_chat()
    {
        var ct = TestContext.Current.CancellationToken;
        var bots = AppHost.Get<IBotService>();
        var botMcp = AppHost.Get<BotScheduleMcpServer>();
        Assert.True(botMcp.Start());

        var bot = bots.CreateBot(new NewBotRequest("BgBot", "opencode", "#2f9e63", null, null));
        var chat = bots.CreateChat(bot.Id, "opencode", "Background Lease Chat")!;

        // Call TryBuildAcpServerConfigLeaseAsync from a thread-pool thread while the Avalonia UI thread is alive.
        var leaseTask = Task.Run(() => botMcp.TryBuildAcpServerConfigLeaseAsync(chat.Id, ct), ct);
        var deadline = Environment.TickCount64 + 5000;
        while (!leaseTask.IsCompleted && Environment.TickCount64 < deadline)
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            await Task.Delay(10, ct);
        }

        var issued = await leaseTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.NotNull(issued);
        var token = ExtractBearerToken(issued!.Value.Config);

        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        Assert.Equal(HttpStatusCode.OK, await PostPingStatusAsync(http, issued.Value.Config.Url!, token, ct));

        issued.Value.Lease.Dispose();
        Assert.Equal(HttpStatusCode.Unauthorized, await PostPingStatusAsync(http, issued.Value.Config.Url!, token, ct));

        bots.CloseChat(bot.Id, chat.Id);
        var closedIssued = await botMcp.TryBuildAcpServerConfigLeaseAsync(chat.Id, ct);
        Assert.Null(closedIssued);
        var denied = await botMcp.CallOnUiAsync(chat.Id, "schedule_list", null);
        Assert.True(denied["isError"]?.GetValue<bool>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Terminal_registry_launch_preserves_credential_on_reattach_rotates_on_restart_and_revokes_on_close()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-cred-term-").FullName;
        var fwdDir = Directory.CreateTempSubdirectory("octopus-cred-term-fwd-").FullName;
        var prevForwarder = Environment.GetEnvironmentVariable(ItemLaunchService.ForwarderVariable);
        try
        {
            var fakeForwarder = Path.Combine(fwdDir, "octopus-signal");
            File.WriteAllText(fakeForwarder, "");
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, fakeForwarder);

            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(dir);
            var item = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Claude Term", Surface = AgentSurface.Terminal };
            projects.AddItem(project, item);

            var coordinator = AppHost.Get<ICollabCoordinator>();
            Assert.True(coordinator.Server.Start());

            var launcher = AppHost.Get<IItemLaunchService>();
            var factory = AppHost.Get<FakeTerminalConnectionFactory>();
            var sessions = AppHost.Get<TerminalSessionRegistry>();
            var size = new TerminalSize(80, 24, 8, 16);

            var s1 = sessions.GetOrStart(
                item.Id,
                leaseId => launcher.PlanLaunch(project, item, leaseId: leaseId),
                factory,
                size,
                TerminalPalettes.Dark,
                ColorScheme.Dark,
                1000,
                out var created1);
            Assert.True(created1);
            var token1 = s1.Spec.Environment[CollabMcpServer.TokenEnvVariable];

            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
            Assert.Equal(HttpStatusCode.OK, await PostPingStatusAsync(http, coordinator.Server.EndpointUrl!, token1, ct));

            // Reattaching via the registry preserves the running process and its live credential.
            var s2 = sessions.GetOrStart(
                item.Id,
                leaseId => launcher.PlanLaunch(project, item, leaseId: leaseId),
                factory,
                size,
                TerminalPalettes.Dark,
                ColorScheme.Dark,
                1000,
                out var created2);
            Assert.False(created2);
            Assert.Same(s1, s2);
            Assert.Equal(HttpStatusCode.OK, await PostPingStatusAsync(http, coordinator.Server.EndpointUrl!, token1, ct));

            // Restarting rotates the credential and revokes the old process's token immediately.
            await s1.RestartAsync();
            var token2 = s1.Spec.Environment[CollabMcpServer.TokenEnvVariable];
            Assert.NotEqual(token1, token2);
            Assert.Equal(HttpStatusCode.Unauthorized, await PostPingStatusAsync(http, coordinator.Server.EndpointUrl!, token1, ct));
            Assert.Equal(HttpStatusCode.OK, await PostPingStatusAsync(http, coordinator.Server.EndpointUrl!, token2, ct));

            // Closing the session revokes the restarted process's credential.
            await sessions.CloseAsync(item.Id);
            Assert.Equal(HttpStatusCode.Unauthorized, await PostPingStatusAsync(http, coordinator.Server.EndpointUrl!, token2, ct));
        }
        finally
        {
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, prevForwarder);
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
            try { Directory.Delete(fwdDir, recursive: true); } catch (IOException) { }
        }
    }
}
