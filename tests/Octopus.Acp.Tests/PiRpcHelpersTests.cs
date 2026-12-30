using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Core.Agents;

namespace Octopus.Acp.Tests;

public sealed class PiRpcHelpersTests
{
    [Theory]
    [InlineData("$VAR", "$$VAR")]
    [InlineData("${VAR}", "$${VAR}")]
    [InlineData("pa$word1", "pa$$word1")]
    [InlineData("!echo pwned", "$!echo pwned")]
    [InlineData("!$FOO", "$!$$FOO")]
    [InlineData("$!literal", "$$!literal")]
    [InlineData("$$", "$$$$")]
    [InlineData("", "")]
    [InlineData("plain-value", "plain-value")]
    public void EscapeConfigValue_escapes_dollar_and_leading_bang(string input, string expected)
    {
        Assert.Equal(expected, PiRpcMcpConfig.EscapeConfigValue(input));
    }

    [Fact]
    public void BuildPayload_normalizes_names_and_deduplicates_namespaces_without_consuming_skipped_names()
    {
        var servers = new List<AcpMcpServerConfig>
        {
            new() { Name = "My Server", Transport = "stdio", Command = "cmd-a" },
            new() { Name = "chrome.devtools", Transport = "stdio", Command = "cmd-b" },
            new() { Name = "foo@bar!", Transport = "stdio", Command = "cmd-c" },
            new() { Name = "my-server", Transport = "stdio", Command = "cmd-d" },
            new() { Name = "my_server", Transport = "stdio", Command = "cmd-e" },
            new() { Name = "skipped", Transport = "sse", Url = "https://example.com/sse" },
            new() { Name = "dup-check", Transport = "stdio", Command = "cmd-f" },
            new() { Name = "dup_check", Transport = "stdio", Command = "cmd-g" },
        };

        var (json, report) = PiRpcMcpConfig.BuildPayload(servers);
        Assert.NotNull(json);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var names = root.EnumerateObject().Select(static p => p.Name).ToList();
        var regex = new Regex("^[A-Za-z0-9_-]+$", RegexOptions.CultureInvariant);
        foreach (var name in names)
        {
            Assert.Matches(regex, name);
        }

        Assert.Contains("my-server", names);
        Assert.Contains("my-server-2", names);
        Assert.Equal(servers.Count(s => s.Transport == "stdio"), names.Count);
        var keys = names.Select(PiRpcMcpConfig.NormalizeNamespaceKey).ToList();
        Assert.Equal(keys.Count, keys.Distinct(StringComparer.Ordinal).Count());

        Assert.Equal(7, report.Count(r => r.State == AcpMcpAttachmentState.Loaded));
        Assert.Single(report, r => r.State == AcpMcpAttachmentState.SkippedUnsupportedTransport && r.Name == "skipped");

        // A skipped/invalid server with a colliding name must not consume the namespace slot of a valid one.
        var (json2, _) = PiRpcMcpConfig.BuildPayload(
        [
            new() { Name = "Bad Name", Transport = "http", Url = "not-a-url" },
            new() { Name = "bad_name", Transport = "stdio", Command = "ok" },
        ]);
        Assert.NotNull(json2);
        Assert.Single(JsonNode.Parse(json2)!.AsObject());
        Assert.True(JsonNode.Parse(json2)!.AsObject().ContainsKey("bad_name"));
    }

    [Fact]
    public void BuildPayload_escapes_env_and_headers_and_extension_script_isolates_errors()
    {
        var servers = new List<AcpMcpServerConfig>
        {
            new()
            {
                Name = "env-srv",
                Transport = "stdio",
                Command = "run",
                Env = new Dictionary<string, string>
                {
                    ["TOKEN"] = "${TOKEN}",
                    ["PASSWORD"] = "pa$word1",
                    ["CMD"] = "!echo hi",
                    ["BANG_DOLLAR"] = "!$FOO",
                },
            },
            new()
            {
                Name = "http-srv",
                Transport = "http",
                Url = "https://example.com/mcp",
                Headers = new Dictionary<string, string>
                {
                    ["Authorization"] = "Bearer $TOKEN",
                    ["X-Cmd"] = "!whoami",
                },
            },
        };

        var (json, report) = PiRpcMcpConfig.BuildPayload(servers);
        Assert.NotNull(json);
        Assert.Equal(2, report.Count(static r => r.State == AcpMcpAttachmentState.Loaded));
        Assert.All(report, static r => Assert.Null(r.Reason));

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var env = root.GetProperty("env-srv").GetProperty("env");
        Assert.Equal("$${TOKEN}", env.GetProperty("TOKEN").GetString());
        Assert.Equal("pa$$word1", env.GetProperty("PASSWORD").GetString());
        Assert.Equal("$!echo hi", env.GetProperty("CMD").GetString());
        Assert.Equal("$!$$FOO", env.GetProperty("BANG_DOLLAR").GetString());

        var headers = root.GetProperty("http-srv").GetProperty("headers");
        Assert.Equal("Bearer $$TOKEN", headers.GetProperty("Authorization").GetString());
        Assert.Equal("$!whoami", headers.GetProperty("X-Cmd").GetString());

        var script = PiRpcMcpConfig.GenerateExtensionScript();
        var secondScript = PiRpcMcpConfig.GenerateExtensionScript();
        Assert.Contains("try", script, StringComparison.Ordinal);
        Assert.Contains("catch (err)", script, StringComparison.Ordinal);
        Assert.Contains("delete process.env[ENV_KEY]", script, StringComparison.Ordinal);
        Assert.Contains("Symbol.for(\"octopus.piRpc.mcpServers.", script, StringComparison.Ordinal);
        Assert.NotEqual(script, secondScript);
    }

    [Fact]
    public void WritePrivateExtension_creates_isolated_directories_and_cleanup_removes_them()
    {
        var first = PiRpcMcpConfig.WritePrivateExtension();
        var second = PiRpcMcpConfig.WritePrivateExtension();
        try
        {
            Assert.NotEqual(first.DirectoryPath, second.DirectoryPath);
            Assert.Contains("octopus-pi-rpc-", first.DirectoryPath, StringComparison.Ordinal);
            Assert.Contains("octopus-pi-rpc-", second.DirectoryPath, StringComparison.Ordinal);
            Assert.True(File.Exists(first.ScriptPath));
            Assert.True(File.Exists(second.ScriptPath));
        }
        finally
        {
            PiRpcMcpConfig.CleanupPrivateExtension(first);
            PiRpcMcpConfig.CleanupPrivateExtension(second);
        }

        Assert.False(Directory.Exists(first.DirectoryPath));
        Assert.False(Directory.Exists(second.DirectoryPath));
        PiRpcMcpConfig.CleanupPrivateExtension(null);
    }

    [Fact]
    public void ToolTracker_write_new_and_overwrite_files_produces_diffs_and_locations()
    {
        using var temp = new TempFolder();
        var tracker = new PiRpcToolTracker();
        var newPath = Path.Combine(temp.Root, "new.txt");

        var writeNew = new AcpToolCallUpdate { ToolCallId = "w1" };
        tracker.OnToolStart(writeNew, "w1", "write", Args(new { path = "new.txt", content = "hello world" }), temp.Root);
        File.WriteAllText(newPath, "hello world");
        tracker.OnToolEnd(writeNew, "w1", "write", false, null, temp.Root);

        Assert.Single(writeNew.Diffs);
        Assert.Null(writeNew.Diffs[0].OldText);
        Assert.Equal("hello world", writeNew.Diffs[0].NewText);
        Assert.Contains(writeNew.Locations, l => l.Path == Path.GetFullPath(newPath));

        File.WriteAllText(newPath, "original content");
        var overwrite = new AcpToolCallUpdate { ToolCallId = "w2" };
        tracker.OnToolStart(overwrite, "w2", "write", Args(new { path = newPath, content = "updated content" }), temp.Root);
        File.WriteAllText(newPath, "updated content");
        tracker.OnToolEnd(overwrite, "w2", "write", false, null, temp.Root);

        Assert.Single(overwrite.Diffs);
        Assert.Equal("original content", overwrite.Diffs[0].OldText);
        Assert.Equal("updated content", overwrite.Diffs[0].NewText);
    }

    [Fact]
    public void ToolTracker_edit_multi_and_legacy_formats_produce_line_and_patch()
    {
        using var temp = new TempFolder();
        var tracker = new PiRpcToolTracker();
        var file = Path.Combine(temp.Root, "edit.txt");
        File.WriteAllText(file, "alpha\nbeta\ngamma\ndelta\n");

        var multi = new AcpToolCallUpdate { ToolCallId = "e1" };
        var editsJson = "[{\"oldText\":\"beta\",\"newText\":\"BETA\"},{\"oldText\":\"gamma\",\"newText\":\"GAMMA\"}]";
        tracker.OnToolStart(multi, "e1", "edit", Args(new { path = file, edits = JsonNode.Parse(editsJson)! }), temp.Root);
        File.WriteAllText(file, "alpha\nBETA\nGAMMA\ndelta\n");
        tracker.OnToolEnd(multi, "e1", "edit", false, Details(firstChangedLine: 2, patch: "--- a\n+++ b\n"), temp.Root);

        Assert.Contains(multi.Locations, l => l.Path == Path.GetFullPath(file) && l.Line == 2);
        Assert.Contains(multi.Diffs, d => d.OldText == "alpha\nbeta\ngamma\ndelta\n"
            && d.NewText == "alpha\nBETA\nGAMMA\ndelta\n"
            && d.GitPatch != null);

        // JSON-string edits + legacy top-level oldText/newText.
        File.WriteAllText(file, "one\ntwo\nthree\n");
        var legacy = new AcpToolCallUpdate { ToolCallId = "e2" };
        var legacyArgs = JsonElement.Parse("""{"path":"edit.txt","edits":"[{\"oldText\":\"one\",\"newText\":\"ONE\"}]","oldText":"two","newText":"TWO"}""");
        tracker.OnToolStart(legacy, "e2", "edit", legacyArgs, temp.Root);
        File.WriteAllText(file, "ONE\nTWO\nthree\n");
        tracker.OnToolEnd(legacy, "e2", "edit", false, result: null, temp.Root);
        Assert.Contains(legacy.Locations, l => l.Line == 1);
        Assert.NotEmpty(legacy.Diffs);

        // Single edit object (not wrapped in an array).
        File.WriteAllText(file, "line1\nline2\n");
        var singleObj = new AcpToolCallUpdate { ToolCallId = "e3" };
        tracker.OnToolStart(singleObj, "e3", "edit", Args(new { path = "edit.txt", edits = new { oldText = "line2", newText = "LINE2" } }), temp.Root);
        File.WriteAllText(file, "line1\nLINE2\n");
        tracker.OnToolEnd(singleObj, "e3", "edit", false, null, temp.Root);
        Assert.Contains(singleObj.Locations, l => l.Path == Path.GetFullPath(file) && l.Line == 2);
        Assert.Single(singleObj.Diffs);
    }

    [Fact]
    public void ToolTracker_read_offset_and_replay_tool_calls_populate_metadata()
    {
        using var temp = new TempFolder();
        var tracker = new PiRpcToolTracker();
        var read = new AcpToolCallUpdate { ToolCallId = "r1" };
        tracker.OnToolStart(read, "r1", "read", Args(new { path = "a.cs", offset = 42 }), temp.Root);
        Assert.Contains(read.Locations, l => l.Path == Path.GetFullPath(Path.Combine(temp.Root, "a.cs")) && l.Line == 42);

        var replayEdit = new AcpToolCallUpdate { ToolCallId = "re1" };
        PiRpcToolTracker.PopulateReplayToolCall(
            replayEdit,
            "edit",
            Args(new { path = "b.cs", edits = new[] { new { oldText = "x", newText = "y" } } }),
            Details(firstChangedLine: 7, patch: "patch-body"),
            isError: false,
            temp.Root);
        Assert.Contains(replayEdit.Locations, l => l.Line == 7);
        Assert.Single(replayEdit.Diffs);
        Assert.Equal("patch-body", replayEdit.Diffs[0].GitPatch);
        Assert.Equal("x", replayEdit.Diffs[0].OldText);
        Assert.Equal("y", replayEdit.Diffs[0].NewText);

        var replayWrite = new AcpToolCallUpdate { ToolCallId = "rw1" };
        PiRpcToolTracker.PopulateReplayToolCall(
            replayWrite,
            "write",
            Args(new { path = "c.txt", content = "fresh content" }),
            toolResult: null,
            isError: false,
            temp.Root);
        Assert.Contains(replayWrite.Locations, l => l.Path == Path.GetFullPath(Path.Combine(temp.Root, "c.txt")));
        Assert.Single(replayWrite.Diffs);
        Assert.Null(replayWrite.Diffs[0].OldText);
        Assert.Equal("fresh content", replayWrite.Diffs[0].NewText);

        tracker.Clear();
    }

    [Fact]
    public void ResolveSessionRoot_follows_priority_order_and_unset_environment()
    {
        using var temp = new TempFolder();
        var agentDir = Path.Combine(temp.Root, "agent");
        Directory.CreateDirectory(agentDir);
        var settingsSessionDir = Path.Combine(temp.Root, "from-settings");
        var envSessionDir = Path.Combine(temp.Root, "from-env");
        var argSessionDir = Path.Combine(temp.Root, "from-arg");

        // Default fallback: <agentDir>/sessions when no settings.json exists.
        var bare = CreatePlan(temp.Root, new Dictionary<string, string> { ["PI_CODING_AGENT_DIR"] = agentDir }, []);
        Assert.Equal(Path.Combine(agentDir, "sessions"), PiRpcSessionStore.ResolveSessionRoot(bare));

        File.WriteAllText(Path.Combine(agentDir, "settings.json"), JsonSerializer.Serialize(new { sessionDir = settingsSessionDir }));

        var withSettings = CreatePlan(temp.Root, new Dictionary<string, string> { ["PI_CODING_AGENT_DIR"] = agentDir }, []);
        Assert.Equal(settingsSessionDir, PiRpcSessionStore.ResolveSessionRoot(withSettings));

        var withEnv = CreatePlan(temp.Root, new Dictionary<string, string>
        {
            ["PI_CODING_AGENT_DIR"] = agentDir,
            ["PI_CODING_AGENT_SESSION_DIR"] = envSessionDir,
        }, []);
        Assert.Equal(envSessionDir, PiRpcSessionStore.ResolveSessionRoot(withEnv));

        var withArg = CreatePlan(temp.Root, new Dictionary<string, string>
        {
            ["PI_CODING_AGENT_DIR"] = agentDir,
            ["PI_CODING_AGENT_SESSION_DIR"] = envSessionDir,
        }, ["--mode", "rpc", $"--session-dir={argSessionDir}"]);
        Assert.Equal(argSessionDir, PiRpcSessionStore.ResolveSessionRoot(withArg));

        // Unset environment variable must be ignored.
        var unsetPlan = new AcpLaunchPlan(
            "pi",
            [],
            new Dictionary<string, string>
            {
                ["PI_CODING_AGENT_DIR"] = agentDir,
                ["PI_CODING_AGENT_SESSION_DIR"] = envSessionDir,
            },
            ["PI_CODING_AGENT_SESSION_DIR"],
            temp.Root,
            "pi-rpc",
            AcpPermissionStrategy.ClientApproval,
            "test");
        Assert.Equal(settingsSessionDir, PiRpcSessionStore.ResolveSessionRoot(unsetPlan));
    }

    [Fact]
    public async Task ListSessionsAsync_parses_metadata_filters_sorts_dedupes_and_pages()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempFolder();
        var sessionsRoot = Path.Combine(temp.Root, "sessions");
        Directory.CreateDirectory(Path.Combine(sessionsRoot, "--cwd-a--"));

        var projectA = Path.Combine(temp.Root, "proj-a");
        var projectB = Path.Combine(temp.Root, "proj-b");
        var t0 = new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

        WriteSession(
            Path.Combine(sessionsRoot, "s1.jsonl"),
            "s1", projectA, t0,
            extraLines:
            [
                new { type = "session_info", name = "Named A", timestamp = t0.AddMinutes(1).ToString("O") },
                new { type = "model_change", provider = "anthropic", modelId = "claude-4", timestamp = t0.AddMinutes(1).ToString("O") },
                Msg("user", "First user question for session 1", t0.AddMinutes(2)),
                Msg("assistant", "Reply 1", t0.AddMinutes(3)),
                Msg("assistant", "Latest assistant reply for session 1", t0.AddMinutes(4)),
                new { type = "message", message = new { role = "toolResult", content = "tool output" }, timestamp = t0.AddMinutes(5).ToString("O") },
            ]);

        WriteSession(
            Path.Combine(sessionsRoot, "--cwd-a--", "s2.jsonl"),
            "s2", projectA, t0.AddMinutes(10),
            extraLines:
            [
                Msg("user", "Second session prompt", t0.AddMinutes(11)),
                Msg("assistant", "Second reply", t0.AddMinutes(12)),
            ]);

        WriteSession(
            Path.Combine(sessionsRoot, "sb.jsonl"),
            "sb", projectB, t0.AddMinutes(20),
            extraLines: [Msg("user", "Other project prompt", t0.AddMinutes(21))]);

        // Duplicate session id with an older UpdatedAt: the newer s1 entry must win.
        WriteSession(
            Path.Combine(sessionsRoot, "s1-copy.jsonl"),
            "s1", projectA, t0.AddMinutes(1),
            extraLines: [Msg("user", "Stale duplicate", t0.AddMinutes(2))]);

        var plan = CreatePlan(temp.Root, new Dictionary<string, string> { ["PI_CODING_AGENT_SESSION_DIR"] = sessionsRoot }, []);

        var all = await PiRpcSessionStore.ListSessionsAsync(plan, workingDirectory: null, cursor: null, ct);
        Assert.Equal(3, all.Sessions.Count);
        Assert.Null(all.NextCursor);
        Assert.Equal("sb", all.Sessions[0].SessionId);

        var s1 = Assert.Single(all.Sessions, s => s.SessionId == "s1");
        Assert.Equal("Named A", s1.Title);
        Assert.Equal("anthropic/claude-4", s1.Model);
        Assert.Equal("Latest assistant reply for session 1", s1.Summary);
        Assert.Equal("assistant", s1.SummaryRole);
        Assert.Equal(4, s1.MessageCount);
        Assert.Equal(t0, s1.CreatedAt);
        Assert.Equal(t0.AddMinutes(5), s1.UpdatedAt);

        var filtered = await PiRpcSessionStore.ListSessionsAsync(plan, projectA + Path.DirectorySeparatorChar, cursor: null, ct);
        Assert.Equal(2, filtered.Sessions.Count);
        Assert.All(filtered.Sessions, s => Assert.Equal(projectA, s.Cwd));

        // Title fallback to first user text when session_info is absent.
        var s2 = Assert.Single(filtered.Sessions, s => s.SessionId == "s2");
        Assert.Equal("Second session prompt", s2.Title);

        // Pagination with DefaultPageSize=50.
        var manyRoot = Path.Combine(temp.Root, "many-sessions");
        Directory.CreateDirectory(manyRoot);
        for (var i = 0; i < 55; i++)
        {
            WriteSession(
                Path.Combine(manyRoot, $"m{i:D3}.jsonl"),
                $"m{i:D3}", projectA, t0.AddMinutes(i),
                extraLines: [Msg("user", $"msg {i}", t0.AddMinutes(i).AddSeconds(1))]);
        }
        var manyPlan = CreatePlan(temp.Root, new Dictionary<string, string> { ["PI_CODING_AGENT_SESSION_DIR"] = manyRoot }, []);
        var page1 = await PiRpcSessionStore.ListSessionsAsync(manyPlan, null, cursor: "invalid", ct);
        Assert.Equal(50, page1.Sessions.Count);
        Assert.Equal("50", page1.NextCursor);
        var page2 = await PiRpcSessionStore.ListSessionsAsync(manyPlan, null, cursor: page1.NextCursor, ct);
        Assert.Equal(5, page2.Sessions.Count);
        Assert.Null(page2.NextCursor);

        // TryFindSessionFile matches id + cwd and never hits another project's session.
        var found = PiRpcSessionStore.TryFindSessionFile(plan, s2.SessionId, projectA);
        Assert.NotNull(found);
        Assert.True(File.Exists(found));
        Assert.Null(PiRpcSessionStore.TryFindSessionFile(plan, s2.SessionId, projectB));
        Assert.Null(PiRpcSessionStore.TryFindSessionFile(plan, "nonexistent-id", projectA));
        Assert.Equal(found, PiRpcSessionStore.TryFindSessionFileAnyCwd(plan, s2.SessionId));
        Assert.Equal(Path.GetFullPath(found), PiRpcSessionStore.TryFindSessionFile(plan, found, projectB));
    }

    private static AcpLaunchPlan CreatePlan(string cwd, Dictionary<string, string> env, IReadOnlyList<string> args) =>
        new(
            "pi",
            args,
            env,
            [],
            cwd,
            "pi-rpc",
            AcpPermissionStrategy.ClientApproval,
            "test");

    private static JsonElement Args<T>(T value) =>
        JsonSerializer.SerializeToElement(value);

    private static JsonElement Details(int firstChangedLine, string patch) =>
        JsonSerializer.SerializeToElement(new { details = new { firstChangedLine, patch } });

    private static object Msg(string role, string text, DateTimeOffset at) =>
        new { type = "message", message = new { role, content = new[] { new { type = "text", text } } }, timestamp = at.ToString("O") };

    private static void WriteSession(string path, string id, string cwd, DateTimeOffset timestamp, object[] extraLines)
    {
        var lines = new List<string>
        {
            JsonSerializer.Serialize(new { type = "session", id, cwd, timestamp = timestamp.ToString("O") }),
        };
        lines.AddRange(extraLines.Select(static l => JsonSerializer.Serialize(l)));
        File.WriteAllLines(path, lines);
    }

    private sealed class TempFolder : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("octopus-pi-helpers-test-").FullName;

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}

