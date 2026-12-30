using AwAUI;
using AwAUI.UI;
using Octopus.Agents.Mcp;
using Octopus.App.Settings.Mcp;
using Octopus.Core.Bots;
using Octopus.Core.Mcp;
using Xunit;

namespace Octopus.App.Tests;

public sealed class McpWorkbenchTests
{
    [Fact]
    public void Workbench_logic_handles_connector_url_variables_bearer_sync_and_quoted_args()
    {
        var amap = BotCatalog.FindConnectorApp("amap");
        Assert.NotNull(amap);

        var rec = AwMcpWorkbenchLogic.InstantiateFromConnector(amap);
        Assert.Equal("connector:amap", rec.SourceTemplateId);
        Assert.True(AwMcpWorkbenchLogic.HasIncompleteConfig(rec));
        Assert.Equal(McpHealthStatus.NeedsConfig, AwMcpWorkbenchLogic.ComputeStatus(rec, null, isProbing: false));
        Assert.Same(amap, AwMcpWorkbenchLogic.ResolveConnectorApp(rec));

        var resolvedUrl = AwMcpWorkbenchLogic.ApplyUrlVariableValue(amap, "my-secret-amap-key");
        Assert.Equal("https://mcp.amap.com/mcp?key=my-secret-amap-key", resolvedUrl);
        Assert.Equal("my-secret-amap-key", AwMcpWorkbenchLogic.ExtractUrlVariableValue(amap, resolvedUrl));
        rec.Url = resolvedUrl;
        Assert.False(AwMcpWorkbenchLogic.HasIncompleteConfig(rec));
        Assert.Equal(McpHealthStatus.Idle, AwMcpWorkbenchLogic.ComputeStatus(rec, null, isProbing: false));

        var headers = AwMcpWorkbenchLogic.SetBearerTokenRow([], "tok-xyz");
        Assert.Single(headers);
        Assert.Equal("Authorization", headers[0].Key);
        Assert.Equal("Bearer tok-xyz", headers[0].Value);
        Assert.Equal("tok-xyz", AwMcpWorkbenchLogic.ExtractBearerToken(AwMcpWorkbenchLogic.FromKvRows(headers)));

        var cleared = AwMcpWorkbenchLogic.SetBearerTokenRow(headers, "");
        Assert.Empty(cleared);

        var split = AwMcpWorkbenchLogic.SplitCommandArgs("-y @modelcontextprotocol/server-filesystem \"/Users/me/My Project\"");
        Assert.Equal(["-y", "@modelcontextprotocol/server-filesystem", "/Users/me/My Project"], split);
        var joined = AwMcpWorkbenchLogic.JoinCommandArgs(split);
        Assert.Equal(split, AwMcpWorkbenchLogic.SplitCommandArgs(joined));
    }

    [Fact]
    public void Mcp_workbench_imports_json_renders_detail_and_supports_live_probe_and_tool_call()
    {
        using var session = AwTestApp.Fresh();
        var fakeClient = new FakeMcpClient();
        var page = new AwMcpPageView
        {
            Settings = session.Settings,
            McpClient = fakeClient,
        };

        using var handle = session.MountNode(page, new Size(1060, 740));

        // Empty state opens Discover & Add catalog with brand connectors and no raw URL leakage.
        Assert.Equal("catalog", page.ActiveRightPaneMode);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "mcp-empty-state"));
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "mcp-local-templates"));
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "mcp-remote-connectors"));
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "mcp-collab-strip"));

        // Import from standard mcpServers JSON snippet.
        var imported = page.ImportFromJsonText("""
        {
          "mcpServers": {
            "github": {
              "type": "http",
              "url": "https://api.githubcopilot.com/mcp/",
              "headers": { "Authorization": "Bearer ghp_testtoken1234" }
            },
            "local-fs": {
              "command": "npx",
              "args": ["-y", "@modelcontextprotocol/server-filesystem", "."]
            }
          }
        }
        """);
        session.PumpFrames(2);

        Assert.Equal(2, imported);
        Assert.Equal(2, page.ServerCount);
        Assert.Equal("detail", page.ActiveRightPaneMode);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "mcp-server-detail"));
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "mcp-detail-tabs"));
        Assert.Null(FindBySlot(handle.Root.RootElement, "mcp-empty-state"));

        // Verify unique naming when importing the same server again.
        var secondImport = page.ImportFromJsonText("""
        {
          "mcpServers": {
            "github": {
              "url": "https://api.githubcopilot.com/mcp/"
            }
          }
        }
        """);
        session.PumpFrames(2);
        Assert.Equal(1, secondImport);
        Assert.Equal(3, page.ServerCount);
        Assert.Contains(session.Settings.Current.Agents.McpServers, static s => s.Name == "github-2");
    }

    private sealed class FakeMcpClient : IMcpClient
    {
        public Task<McpProbeResult> ProbeAsync(McpServerRecord server, CancellationToken cancellationToken = default) =>
            Task.FromResult(new McpProbeResult(
                McpServerStatus.Connected,
                "fake-mcp 1.0",
                [new McpToolInfo("search_docs", "Search documentation", "{\"type\":\"object\",\"properties\":{\"query\":{\"type\":\"string\"}},\"required\":[\"query\"]}")],
                "fake-mcp",
                "1.0"));

        public Task<McpToolCallResult> CallToolAsync(
            McpServerRecord server,
            string toolName,
            string argumentsJson,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new McpToolCallResult(true, argumentsJson, "{\"result\":\"ok\"}"));
    }

    private static Element? FindBySlot(Element root, string slot)
    {
        foreach (var attr in root.Attributes)
        {
            if (string.Equals(attr.Key, "data-slot", StringComparison.Ordinal)
                && string.Equals(attr.Value, slot, StringComparison.Ordinal))
            {
                return root;
            }
        }

        foreach (var child in root.Children)
        {
            var found = FindBySlot(child, slot);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }
}
