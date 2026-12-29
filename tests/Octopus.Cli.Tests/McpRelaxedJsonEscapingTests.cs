using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Octopus.Agents;
using Octopus.App.Bots;
using Octopus.App.Collab;
using Octopus.App.Common;
using Octopus.App.Plugins;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Runtime;
using Octopus.Runtime.Headless;
using Octopus.Storage;
using Xunit;

namespace Octopus.Cli.Tests;

/// <summary>
/// Regression tests verifying built-in MCP tool results keep non-ASCII text literal (relaxed escaping)
/// while preserving necessary JSON escapes for quotes, backslashes, and newlines (#568).
/// </summary>
public sealed class McpRelaxedJsonEscapingTests
{
    private const string NonAsciiFixture =
        "Привет, мир — обзор кода.\n中文测试：架构评审\nPath: C:\\work\\src\\file.cs\nQuote: \"strict\"";

    [Fact]
    public async Task CollabMcpServer_read_session_keeps_literal_non_ascii_and_preserves_json_escapes()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDir("octopus-mcp-escape-collab-");
        var paths = new TempPaths(dir.FullName);
        var settings = new InMemorySettingsStore();
        settings.Update(static s => s.Agents.Collab.Enabled = true);
        var projects = new ProjectService(new JsonProjectStore(paths), new PathComparer(!OperatingSystem.IsLinux()), settings);
        var projectDir = Path.Combine(dir.FullName, "repo");
        Directory.CreateDirectory(projectDir);
        var project = projects.AddProject(projectDir, "repo");
        var caller = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Caller", Surface = AgentSurface.Gui };
        var peer = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Peer", Surface = AgentSurface.Gui };
        projects.AddItem(project, caller);
        projects.AddItem(project, peer);

        var bridge = new FakeCollabBridge(peer.Id, NonAsciiFixture);
        var host = new FakeSessionHost(peer.Id, bridge);
        using var handler = new HeadlessCollabHandler(
            projects,
            new AgentCatalog(paths),
            new EmptyScanner(),
            settings,
            () => host,
            paths: paths);
        using var server = new CollabMcpServer();
        server.AttachHandler(handler);
        Assert.True(server.Start());

        var token = server.IssueToken(caller.Id);
        var rawWire = await PostJsonRpcAsync(
            server.EndpointUrl!,
            token,
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "read_session",
                    ["arguments"] = new JsonObject { ["item_id"] = peer.Id },
                },
            },
            ct);

        var envelope = Assert.IsType<JsonObject>(JsonNode.Parse(rawWire));
        var innerText = envelope["result"]?["content"]?[0]?["text"]?.GetValue<string>();
        Assert.NotNull(innerText);

        Assert.Contains("Привет, мир — обзор кода.", innerText, StringComparison.Ordinal);
        Assert.Contains("中文测试：架构评审", innerText, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u041f", innerText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\\u4e2d", innerText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\\u0022", innerText, StringComparison.OrdinalIgnoreCase);

        var parsed = Assert.IsType<JsonObject>(JsonNode.Parse(innerText));
        Assert.Equal(peer.Id, parsed["item_id"]?.GetValue<string>());
        Assert.Equal(NonAsciiFixture, parsed["summary"]?.GetValue<string>());
    }

    [Fact]
    public async Task CollabMcpServer_error_envelope_keeps_literal_non_ascii_characters()
    {
        var ct = TestContext.Current.CancellationToken;
        using var server = new CollabMcpServer();
        Assert.True(server.Start());
        var token = server.IssueToken("caller-1");

        const string unknownMethod = "метод/未知方法";
        var rawWire = await PostJsonRpcAsync(
            server.EndpointUrl!,
            token,
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 2,
                ["method"] = unknownMethod,
            },
            ct);

        Assert.Contains(unknownMethod, rawWire, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u043c", rawWire, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\\u672a", rawWire, StringComparison.OrdinalIgnoreCase);

        var envelope = Assert.IsType<JsonObject>(JsonNode.Parse(rawWire));
        Assert.Equal(-32601, envelope["error"]?["code"]?.GetValue<int>());
        Assert.Contains(unknownMethod, envelope["error"]?["message"]?.GetValue<string>() ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task BotScheduleMcpServer_bot_read_chat_keeps_literal_non_ascii_and_preserves_json_escapes()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDir("octopus-mcp-escape-bot-");
        var paths = new TempPaths(dir.FullName);
        var settings = new InMemorySettingsStore();
        var home = new BotHomeManager(new BotRootOptions(Path.Combine(dir.FullName, "bots")));
        var bots = new BotService(
            new InMemoryBotStore(),
            new AgentCatalog(paths),
            new EmptyScanner(),
            settings,
            new PathComparer(!OperatingSystem.IsLinux()),
            home);
        var callerBot = bots.CreateBot(new NewBotRequest("主管-Лидер", "claude", "#5b5bd6", null, null));
        var targetBot = bots.CreateBot(new NewBotRequest("架构师-Бот", "codex", "#0ea5e9", null, null));
        var targetChat = targetBot.Chats[0];
        var callerChat = callerBot.Chats[0];

        using var scheduler = new BotScheduler(bots, () => null, TimeProvider.System);
        using var server = new BotScheduleMcpServer(bots, scheduler, TimeProvider.System)
        {
            ReadBotChatOverride = (_, _, _) => NonAsciiFixture,
        };
        Assert.True(server.Start());
        var config = server.BuildAcpServerConfig(callerChat.Id);
        Assert.NotNull(config);
        Assert.NotNull(config!.Url);
        var authHeader = Assert.Single(config.Headers, static h => string.Equals(h.Key, "Authorization", StringComparison.OrdinalIgnoreCase));
        var token = authHeader.Value["Bearer ".Length..];

        var rawWire = await PostJsonRpcAsync(
            config.Url!,
            token,
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 3,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "bot_read_chat",
                    ["arguments"] = new JsonObject
                    {
                        ["target_bot"] = targetBot.Id,
                        ["chat_id"] = targetChat.Id,
                    },
                },
            },
            ct);

        var envelope = Assert.IsType<JsonObject>(JsonNode.Parse(rawWire));
        var innerText = envelope["result"]?["content"]?[0]?["text"]?.GetValue<string>();
        Assert.NotNull(innerText);

        Assert.Contains("架构师-Бот", innerText, StringComparison.Ordinal);
        Assert.Contains("Привет, мир — обзор кода.", innerText, StringComparison.Ordinal);
        Assert.Contains("中文测试：架构评审", innerText, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u041f", innerText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\\u4e2d", innerText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\\u0022", innerText, StringComparison.OrdinalIgnoreCase);

        var parsed = Assert.IsType<JsonObject>(JsonNode.Parse(innerText));
        Assert.Equal("架构师-Бот", parsed["target_bot_name"]?.GetValue<string>());
        Assert.Equal(NonAsciiFixture, parsed["summary"]?.GetValue<string>());
    }

    [Fact]
    public void PluginMcpServer_NormalizeMcpResult_keeps_literal_non_ascii_and_preserves_json_escapes()
    {
        var rawObject = new JsonObject
        {
            ["title"] = "Отчёт / 报告",
            ["body"] = NonAsciiFixture,
        }.ToJsonString(CollabMcpServer.WireJsonOptions);

        var result = PluginMcpServer.NormalizeMcpResult(rawObject);
        var innerText = result["content"]?[0]?["text"]?.GetValue<string>();
        Assert.NotNull(innerText);

        Assert.Contains("Отчёт / 报告", innerText, StringComparison.Ordinal);
        Assert.Contains("Привет, мир — обзор кода.", innerText, StringComparison.Ordinal);
        Assert.Contains("中文测试：架构评审", innerText, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u041e", innerText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\\u62a5", innerText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\\u0022", innerText, StringComparison.OrdinalIgnoreCase);

        var parsed = Assert.IsType<JsonObject>(JsonNode.Parse(innerText));
        Assert.Equal("Отчёт / 报告", parsed["title"]?.GetValue<string>());
        Assert.Equal(NonAsciiFixture, parsed["body"]?.GetValue<string>());
    }

    private static async Task<string> PostJsonRpcAsync(string url, string bearerToken, JsonObject request, CancellationToken ct)
    {
        using var http = new HttpClient();
        using var message = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(request.ToJsonString(CollabMcpServer.WireJsonOptions), Encoding.UTF8, "application/json"),
        };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        using var response = await http.SendAsync(message, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(ct);
    }

    private sealed class TempDir(string prefix) : IDisposable
    {
        private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory(prefix);
        public string FullName => _dir.FullName;

        public void Dispose()
        {
            try { _dir.Delete(recursive: true); } catch { }
        }
    }

    private sealed class TempPaths(string root) : IAppPaths
    {
        public string DataDirectory => Path.Combine(root, "data");
        public string CacheDirectory => Path.Combine(root, "cache");
    }

    private sealed class EmptyScanner : IAgentScanner
    {
        public AgentScanResult Current { get; } = new();
        public bool IsScanning => false;
        public event EventHandler? Changed
        {
            add { }
            remove { }
        }
        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
        public AgentInstallation? Find(string agentId) => null;
    }

    private sealed class FakeSessionHost(string itemId, ICollabSessionBridge bridge) : IRuntimeSessionHost
    {
        public Func<Task>? CaptureForRelease(string id) => null;
        public IAgentConversationTarget? GetOrCreateConversationTarget(Project project, ProjectItem item) => null;
        public IAgentConversationTarget? FindConversationTarget(string id) => null;
        public ICollabSessionBridge? FindCollabBridge(string id) =>
            string.Equals(id, itemId, StringComparison.Ordinal) ? bridge : null;
    }

    private sealed class FakeCollabBridge(string itemId, string summary) : ICollabSessionBridge
    {
        public string ItemId => itemId;
        public string AgentId => "codex";
        public string DisplayTitle => "Peer";
        public string WorkingDirectory => "";
        public bool IsBusy => false;
        public bool IsConnected => true;
        public string? CurrentStatusDetail => null;
        public Task<bool> DeliverCollabPromptAsync(string promptText, string? senderDisplayName = null, string? correlationId = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
        public string ReadRecentSummary(int maxTurns = 5) => summary;
    }
}
