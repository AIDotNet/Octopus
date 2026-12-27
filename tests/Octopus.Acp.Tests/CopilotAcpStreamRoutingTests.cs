using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Acp.Dialects;
using Octopus.Acp.Protocol;
using Octopus.Core.Agents;

namespace Octopus.Acp.Tests;

public sealed class CopilotAcpStreamRoutingTests
{
    [Fact]
    public void Search_code_subagent_launch_and_inner_agent_tools_are_distinguished()
    {
        var dialect = new CopilotAcpDialect();

        using var launchDoc = JsonDocument.Parse("""
            {
              "sessionUpdate": "tool_call",
              "toolCallId": "call_search1",
              "title": "search_code_subagent",
              "kind": "search",
              "status": "pending",
              "rawInput": { "query": "Locate cron-agent-background.ts" }
            }
            """);
        var launch = AcpProtocolParser.ParseToolCallUpdate(launchDoc.RootElement, dialect);
        Assert.True(launch.IsSubagentLaunch);
        Assert.Equal("search_code_subagent", launch.Name);
        Assert.Equal("search", launch.SubagentType);
        Assert.Equal("Locate cron-agent-background.ts", launch.SubagentPrompt);
        Assert.Equal("Locate cron-agent-background.ts", launch.Description);
        Assert.Null(launch.ParentToolCallId);

        using var innerDoc = JsonDocument.Parse("""
            {
              "sessionUpdate": "tool_call",
              "toolCallId": "call_inner1",
              "title": "Viewing agent-core-loop.ts",
              "kind": "read",
              "status": "pending",
              "rawInput": { "path": "src/agent-core-loop.ts" },
              "_meta": { "github.com/copilot": { "agentId": "3a4bc26f-4c6d-4254-95d8-13a4614a75ea" } }
            }
            """);
        var inner = AcpProtocolParser.ParseToolCallUpdate(innerDoc.RootElement, dialect);
        Assert.False(inner.IsSubagentLaunch);
        Assert.Equal("3a4bc26f-4c6d-4254-95d8-13a4614a75ea", inner.ParentToolCallId);

        using var taskDoneDoc = JsonDocument.Parse("""
            {
              "sessionUpdate": "tool_call_update",
              "toolCallId": "call_task1",
              "status": "completed",
              "rawOutput": {
                "content": "Agent response (agent_id: 3a4bc26f-4c6d-4254-95d8-13a4614a75ea):\n\nfound.ts",
                "detailedContent": "Agent response (agent_id: 3a4bc26f-4c6d-4254-95d8-13a4614a75ea):\n\nfound.ts"
              }
            }
            """);
        var taskDone = AcpProtocolParser.ParseToolCallUpdate(taskDoneDoc.RootElement, dialect);
        Assert.Equal("3a4bc26f-4c6d-4254-95d8-13a4614a75ea", taskDone.SubagentChildSessionId);
    }

    [Fact]
    public async Task Session_info_warnings_subagent_final_answer_and_replay_are_routed_away_from_root_assistant()
    {
        using var clientToAgentServer = new AnonymousPipeServerStream(PipeDirection.In);
        using var clientToAgentClient = new AnonymousPipeClientStream(PipeDirection.Out, clientToAgentServer.ClientSafePipeHandle);
        using var agentToClientServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var agentToClientClient = new AnonymousPipeClientStream(PipeDirection.In, agentToClientServer.ClientSafePipeHandle);

        var ct = TestContext.Current.CancellationToken;
        var received = new ConcurrentQueue<AcpRuntimeEvent>();
        const string rootSessionId = "sess-copilot";

        await using var runtime = new AcpSessionRuntime(
            agentToClientClient,
            clientToAgentClient,
            new AcpSessionRuntimeOptions
            {
                Dialect = new CopilotAcpDialect(),
                GetActivePermissionMode = () => PermissionModes.Default,
            });
        runtime.EventReceived += received.Enqueue;

        var serverTask = Task.Run(async () =>
        {
            using var reader = new StreamReader(clientToAgentServer, Encoding.UTF8, false, 1024, leaveOpen: true);
            await using var writer = new StreamWriter(agentToClientServer, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };
            async Task SendAsync(JsonNode node) => await writer.WriteLineAsync(node.ToJsonString()).WaitAsync(ct);

            var initReq = await ReadRequestAsync(reader, "initialize", ct);
            await SendAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = initReq.Id,
                ["result"] = new JsonObject
                {
                    ["protocolVersion"] = 1,
                    ["agentInfo"] = new JsonObject { ["name"] = "Copilot", ["version"] = "1.0.129" },
                    ["agentCapabilities"] = new JsonObject(),
                },
            });

            var newReq = await ReadRequestAsync(reader, "session/new", ct);
            // Real Copilot emits this session.info warning during session/new, before any user prompt and with no messageId.
            await SendAsync(SessionUpdate(rootSessionId, new JsonObject
            {
                ["sessionUpdate"] = "agent_message_chunk",
                ["content"] = new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = "Warning: 11 of 53 skills exceeded the 15,000-character skill prompt budget and were partially or completely redacted. Set SKILL_CHAR_BUDGET to adjust (too many skills can degrade model performance).",
                },
            }));
            await SendAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = newReq.Id,
                ["result"] = new JsonObject { ["sessionId"] = rootSessionId },
            });

            // Replayed startup notice and replayed subagent chunk must not leak into replayed assistant text.
            await SendAsync(SessionUpdate(rootSessionId, new JsonObject
            {
                ["sessionUpdate"] = "agent_message_chunk",
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = "Warning: replayed skill budget notice" },
            }, isReplay: true));
            await SendAsync(SessionUpdate(rootSessionId, new JsonObject
            {
                ["sessionUpdate"] = "agent_message_chunk",
                ["messageId"] = "sub-replay",
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = "<final_answer>replayed</final_answer>" },
                ["_meta"] = SubagentMeta("call_search1"),
            }, isReplay: true));

            var promptReq = await ReadRequestAsync(reader, "session/prompt", ct);
            await SendAsync(SessionUpdate(rootSessionId, new JsonObject
            {
                ["sessionUpdate"] = "agent_message_chunk",
                ["messageId"] = "msg-1",
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = "主回答开头。" },
            }));
            await SendAsync(SessionUpdate(rootSessionId, new JsonObject
            {
                ["sessionUpdate"] = "tool_call",
                ["toolCallId"] = "call_search1",
                ["title"] = "search_code_subagent",
                ["kind"] = "search",
                ["status"] = "pending",
                ["rawInput"] = new JsonObject { ["query"] = "agent loop" },
            }));

            // Non-streamed search subagent final answer: no messageId, agentId in _meta matches launch toolCallId.
            await SendAsync(SessionUpdate(rootSessionId, new JsonObject
            {
                ["sessionUpdate"] = "agent_message_chunk",
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = "<final_answer>\nD:/repo/a.ts:1-10\n</final_answer>" },
                ["_meta"] = SubagentMeta("call_search1"),
            }));

            // task subagent inner tool + streamed message carry a GUID agentId in _meta.
            await SendAsync(SessionUpdate(rootSessionId, new JsonObject
            {
                ["sessionUpdate"] = "tool_call",
                ["toolCallId"] = "call_inner1",
                ["title"] = "Viewing Program.cs",
                ["kind"] = "read",
                ["status"] = "pending",
                ["rawInput"] = new JsonObject { ["path"] = "Program.cs" },
                ["_meta"] = SubagentMeta("guid-sub-1"),
            }));
            await SendAsync(SessionUpdate(rootSessionId, new JsonObject
            {
                ["sessionUpdate"] = "agent_message_chunk",
                ["messageId"] = "sub-msg-1",
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = "subagent intermediate note" },
                ["_meta"] = SubagentMeta("guid-sub-1"),
            }));

            await SendAsync(SessionUpdate(rootSessionId, new JsonObject
            {
                ["sessionUpdate"] = "agent_message_chunk",
                ["messageId"] = "msg-2",
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = "主回答结尾。" },
            }));
            await SendAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = promptReq.Id,
                ["result"] = new JsonObject { ["stopReason"] = "end_turn" },
            });

            var prompt2 = await ReadRequestAsync(reader, "session/prompt", ct);
            await SendAsync(SessionUpdate(rootSessionId, new JsonObject
            {
                ["sessionUpdate"] = "agent_message_chunk",
                ["content"] = new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = "Error: Execution failed: Model \"gpt-5\" is not available.",
                },
            }));
            await SendAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = prompt2.Id,
                ["result"] = new JsonObject { ["stopReason"] = "end_turn" },
            });
        }, CancellationToken.None);

        var started = await runtime.StartSessionAsync("D:\\workspace", cancellationToken: ct);
        Assert.Equal(rootSessionId, started.SessionId);

        var result1 = await runtime.PromptAsync("查找文件", cancellationToken: ct);
        Assert.Equal("end_turn", result1.StopReason);
        var result2 = await runtime.PromptAsync("换一个模型试试", cancellationToken: ct);
        Assert.Equal("end_turn", result2.StopReason);
        await serverTask.WaitAsync(ct);

        var rootDeltas = received.OfType<AcpTextDeltaEvent>()
            .Where(d => string.Equals(d.SessionId, rootSessionId, StringComparison.Ordinal))
            .ToList();
        Assert.Equal(["主回答开头。", "主回答结尾。"], rootDeltas.Select(static d => d.Text).ToArray());

        var notices = received.OfType<AcpSessionNoticeEvent>().ToList();
        Assert.Equal(2, notices.Count);
        Assert.Equal("warning", notices[0].Notice.Severity);
        Assert.Contains("11 of 53 skills exceeded", notices[0].Notice.Title, StringComparison.Ordinal);
        Assert.Equal("error", notices[1].Notice.Severity);
        Assert.Contains("Model \"gpt-5\" is not available", notices[1].Notice.Title, StringComparison.Ordinal);

        var searchSubDelta = Assert.Single(received.OfType<AcpTextDeltaEvent>(), static d => string.Equals(d.SessionId, "call_search1", StringComparison.Ordinal));
        Assert.Contains("<final_answer>", searchSubDelta.Text, StringComparison.Ordinal);

        var guidSubDelta = Assert.Single(received.OfType<AcpTextDeltaEvent>(), static d => string.Equals(d.SessionId, "guid-sub-1", StringComparison.Ordinal));
        Assert.Equal("subagent intermediate note", guidSubDelta.Text);

        var innerTool = Assert.Single(received.OfType<AcpToolCallEvent>(), static t => t.Update.ToolCallId == "call_inner1");
        Assert.Equal("guid-sub-1", innerTool.SessionId);
        Assert.Equal("guid-sub-1", innerTool.Update.ParentToolCallId);

        var launchTool = Assert.Single(received.OfType<AcpToolCallEvent>(), static t => t.Update.ToolCallId == "call_search1");
        Assert.Equal(rootSessionId, launchTool.SessionId);
        Assert.True(launchTool.Update.IsSubagentLaunch);
    }

    private static JsonObject SubagentMeta(string agentId) => new()
    {
        ["github.com/copilot"] = new JsonObject { ["agentId"] = agentId },
    };

    private static JsonObject SessionUpdate(string sessionId, JsonNode update, bool isReplay = false)
    {
        var env = new JsonObject
        {
            ["sessionId"] = sessionId,
            ["update"] = update,
        };
        if (isReplay)
        {
            env["_meta"] = new JsonObject { ["isReplay"] = true };
        }

        return new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "session/update",
            ["params"] = env,
        };
    }

    private static async Task<(int Id, string Method)> ReadRequestAsync(StreamReader reader, string expectedMethod, CancellationToken ct)
    {
        while (true)
        {
            var line = await reader.ReadLineAsync(ct);
            if (string.IsNullOrEmpty(line))
            {
                throw new Xunit.Sdk.XunitException($"Expected {expectedMethod} request but pipe closed.");
            }

            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!root.TryGetProperty("method", out var methodEl) || !root.TryGetProperty("id", out var idEl))
            {
                continue;
            }

            var method = methodEl.GetString();
            if (string.Equals(method, expectedMethod, StringComparison.Ordinal))
            {
                var id = idEl.ValueKind == JsonValueKind.Number
                    ? idEl.GetInt32()
                    : throw new Xunit.Sdk.XunitException($"Unexpected non-numeric id for {method}");
                return (id, expectedMethod);
            }
        }
    }
}
