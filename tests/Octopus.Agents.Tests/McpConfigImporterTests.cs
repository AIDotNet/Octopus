using Octopus.Agents.Mcp;
using Octopus.Core.Mcp;

namespace Octopus.Agents.Tests;

public sealed class McpConfigImporterTests : IDisposable
{
    private readonly string _tempRoot;

    public McpConfigImporterTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "octopus-mcp-importer-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public void ParseJson_supports_claude_vscode_opencode_and_single_server_formats()
    {
        const string claudeJson = """
        {
          // trailing comma and comment allowed
          "mcpServers": {
            "filesystem": {
              "command": "npx",
              "args": ["-y", "@modelcontextprotocol/server-filesystem", "/tmp"],
              "env": { "NODE_ENV": "production", "API_TOKEN": "sec-123" }
            },
            "docs": {
              "type": "streamable-http",
              "url": "https://docs.example.test/mcp",
              "headers": { "Authorization": "Bearer tok-456" },
            }
          }
        }
        """;

        var claudeRes = McpConfigImporter.ParseJson(claudeJson);
        Assert.Null(claudeRes.Error);
        Assert.Equal(2, claudeRes.Servers.Count);
        Assert.Equal("filesystem", claudeRes.Servers[0].Name);
        Assert.Equal(McpTransportKinds.Stdio, claudeRes.Servers[0].Transport);
        Assert.Equal("npx", claudeRes.Servers[0].Command);
        Assert.Equal(["-y", "@modelcontextprotocol/server-filesystem", "/tmp"], claudeRes.Servers[0].Args);
        Assert.Equal("sec-123", claudeRes.Servers[0].Env["API_TOKEN"]);
        Assert.Equal("docs", claudeRes.Servers[1].Name);
        Assert.Equal(McpTransportKinds.Http, claudeRes.Servers[1].Transport);
        Assert.Equal("https://docs.example.test/mcp", claudeRes.Servers[1].Url);
        Assert.Equal("Bearer tok-456", claudeRes.Servers[1].Headers["Authorization"]);

        const string vsCodeJson = """
        {
          "servers": {
            "sse-srv": {
              "type": "sse",
              "url": "https://events.example.test/sse"
            }
          }
        }
        """;
        var vsRes = McpConfigImporter.ParseJson(vsCodeJson);
        var vsSrv = Assert.Single(vsRes.Servers);
        Assert.Equal("sse-srv", vsSrv.Name);
        Assert.Equal(McpTransportKinds.Sse, vsSrv.Transport);

        const string openCodeJson = """
        {
          "mcp": {
            "local-git": {
              "type": "local",
              "command": ["uvx", "mcp-server-git", "--repository", "."],
              "environment": { "GIT_PAGER": "cat" },
              "enabled": false
            }
          }
        }
        """;
        var ocRes = McpConfigImporter.ParseJson(openCodeJson);
        var ocSrv = Assert.Single(ocRes.Servers);
        Assert.Equal("local-git", ocSrv.Name);
        Assert.Equal("uvx", ocSrv.Command);
        Assert.Equal(["mcp-server-git", "--repository", "."], ocSrv.Args);
        Assert.Equal("cat", ocSrv.Env["GIT_PAGER"]);
        Assert.False(ocSrv.Enabled);

        const string singleJson = """
        {
          "command": "node",
          "args": ["server.js"]
        }
        """;
        var singleRes = McpConfigImporter.ParseJson(singleJson, fallbackSingleName: "my-node");
        var singleSrv = Assert.Single(singleRes.Servers);
        Assert.Equal("my-node", singleSrv.Name);
        Assert.Equal("node", singleSrv.Command);
        Assert.Equal(["server.js"], singleSrv.Args);
    }

    [Fact]
    public void ParseCodexToml_extracts_stdio_and_http_mcp_servers()
    {
        const string toml = """
        model = "gpt-5"

        [mcp_servers.context7]
        url = "https://mcp.context7.com/mcp"

        [mcp_servers.context7.http_headers]
        Authorization = "Bearer abc123"

        [mcp_servers.local_fs]
        command = "npx"
        args = ["-y", "@modelcontextprotocol/server-filesystem", "."]
        enabled = false

        [mcp_servers.local_fs.env]
        DEBUG = "1"
        """;

        var res = McpConfigImporter.ParseCodexToml(toml);
        Assert.Equal(2, res.Servers.Count);

        var c7 = Assert.Single(res.Servers, static s => s.Name == "context7");
        Assert.Equal(McpTransportKinds.Http, c7.Transport);
        Assert.Equal("https://mcp.context7.com/mcp", c7.Url);
        Assert.Equal("Bearer abc123", c7.Headers["Authorization"]);
        Assert.True(c7.Enabled);

        var fs = Assert.Single(res.Servers, static s => s.Name == "local_fs");
        Assert.Equal(McpTransportKinds.Stdio, fs.Transport);
        Assert.Equal("npx", fs.Command);
        Assert.Equal(["-y", "@modelcontextprotocol/server-filesystem", "."], fs.Args);
        Assert.Equal("1", fs.Env["DEBUG"]);
        Assert.False(fs.Enabled);
    }

    [Fact]
    public void DiscoverLocalConfigs_scans_tools_and_project_and_skips_builtin_collab()
    {
        var fakeHome = Path.Combine(_tempRoot, "home");
        var fakeProject = Path.Combine(_tempRoot, "proj");
        Directory.CreateDirectory(Path.Combine(fakeHome, ".cursor"));
        Directory.CreateDirectory(Path.Combine(fakeHome, ".codex"));
        Directory.CreateDirectory(fakeProject);

        File.WriteAllText(Path.Combine(fakeHome, ".cursor", "mcp.json"), """
        {
          "mcpServers": {
            "octopus-collab": { "url": "http://127.0.0.1:9999/mcp" },
            "playwright": { "command": "npx", "args": ["-y", "@playwright/mcp@latest"] }
          }
        }
        """);

        File.WriteAllText(Path.Combine(fakeHome, ".codex", "config.toml"), """
        [mcp_servers.github]
        url = "https://api.githubcopilot.com/mcp/"
        """);

        File.WriteAllText(Path.Combine(fakeProject, ".mcp.json"), """
        {
          "mcpServers": {
            "proj-db": { "command": "uvx", "args": ["mcp-server-sqlite", "dev.db"] }
          }
        }
        """);

        var found = McpConfigImporter.DiscoverLocalConfigs(fakeHome, fakeProject, Path.Combine(_tempRoot, "appdata"));
        Assert.DoesNotContain(found, static d => d.Record.Name == "octopus-collab");
        Assert.Contains(found, static d => d.SourceLabel == "Cursor" && d.Record.Name == "playwright" && d.Record.Scope == McpScopes.Global);
        Assert.Contains(found, static d => d.SourceLabel == "Codex CLI" && d.Record.Name == "github");
        var projItem = Assert.Single(found, static d => d.Record.Name == "proj-db");
        Assert.Equal(McpScopes.Project, projItem.Record.Scope);
        Assert.Equal(fakeProject, projItem.Record.ProjectPath);
    }

    [Fact]
    public void ExportToStandardJson_masks_secrets_when_requested_and_round_trips()
    {
        var srv = new McpServerRecord
        {
            Name = "github",
            Transport = McpTransportKinds.Http,
            Url = "https://api.githubcopilot.com/mcp/",
            Headers = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Authorization"] = "Bearer ghp_supersecretvalue9999",
                ["X-Client"] = "octopus",
            },
        };

        var masked = McpConfigImporter.ExportToStandardJson(srv, maskSecrets: true);
        Assert.DoesNotContain("ghp_supersecretvalue9999", masked, StringComparison.Ordinal);
        Assert.Contains("9999", masked, StringComparison.Ordinal);
        Assert.Contains("octopus", masked, StringComparison.Ordinal);

        var raw = McpConfigImporter.ExportToStandardJson(srv, maskSecrets: false);
        var reparsed = McpConfigImporter.ParseJson(raw);
        var roundTrip = Assert.Single(reparsed.Servers);
        Assert.Equal("github", roundTrip.Name);
        Assert.Equal("https://api.githubcopilot.com/mcp/", roundTrip.Url);
        Assert.Equal("Bearer ghp_supersecretvalue9999", roundTrip.Headers["Authorization"]);
    }

    [Fact]
    public void BuildSampleArgumentsJson_generates_required_properties_with_types()
    {
        const string schema = """
        {
          "type": "object",
          "properties": {
            "path": { "type": "string" },
            "maxDepth": { "type": "integer", "default": 3 },
            "recursive": { "type": "boolean" },
            "optionalNote": { "type": "string" }
          },
          "required": ["path", "maxDepth", "recursive"]
        }
        """;

        var sample = McpConfigImporter.BuildSampleArgumentsJson(schema);
        Assert.Contains("\"path\": \"\"", sample, StringComparison.Ordinal);
        Assert.Contains("\"maxDepth\": 3", sample, StringComparison.Ordinal);
        Assert.Contains("\"recursive\": false", sample, StringComparison.Ordinal);
        Assert.DoesNotContain("optionalNote", sample, StringComparison.Ordinal);

        Assert.Equal("{}", McpConfigImporter.BuildSampleArgumentsJson(null));
    }
}
