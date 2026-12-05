using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Acp.Dialects;
using Octopus.Acp.Protocol;

namespace Octopus.Acp.Tests;

public class AcpPromptSuggestionsTests
{
    [Fact]
    public async Task Codex_initialize_advertises_prompt_suggestions_and_air_meta_only_on_acp_v2()
    {
        var ct = TestContext.Current.CancellationToken;
        using var clientToAgentServer = new AnonymousPipeServerStream(PipeDirection.In);
        using var clientToAgentClient = new AnonymousPipeClientStream(PipeDirection.Out, clientToAgentServer.ClientSafePipeHandle);
        using var agentToClientServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var agentToClientClient = new AnonymousPipeClientStream(PipeDirection.In, agentToClientServer.ClientSafePipeHandle);

        await using var runtime = new AcpSessionRuntime(
            agentToClientClient,
            clientToAgentClient,
            new AcpSessionRuntimeOptions
            {
                Dialect = new CodexAdapterDialect(),
                PreferredProtocolVersion = 2,
            });

        var observed = new List<(int Version, JsonElement Capabilities)>();
        var serverTask = Task.Run(async () =>
        {
            using var reader = new StreamReader(clientToAgentServer, Encoding.UTF8);
            await using var writer = new StreamWriter(agentToClientServer, new UTF8Encoding(false)) { AutoFlush = true };

            var firstLine = await reader.ReadLineAsync(ct);
            using (var firstDoc = JsonDocument.Parse(firstLine!))
            {
                var init = firstDoc.RootElement.GetProperty("params");
                observed.Add((init.GetProperty("protocolVersion").GetInt32(), init.GetProperty("clientCapabilities").Clone()));
                await writer.WriteLineAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = firstDoc.RootElement.GetProperty("id").GetInt32(),
                    ["error"] = new JsonObject
                    {
                        ["code"] = -32602,
                        ["message"] = "Unsupported protocolVersion: 2",
                    },
                }.ToJsonString());
            }

            var secondLine = await reader.ReadLineAsync(ct);
            using (var secondDoc = JsonDocument.Parse(secondLine!))
            {
                var init = secondDoc.RootElement.GetProperty("params");
                observed.Add((init.GetProperty("protocolVersion").GetInt32(), init.GetProperty("clientCapabilities").Clone()));
                await writer.WriteLineAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = secondDoc.RootElement.GetProperty("id").GetInt32(),
                    ["result"] = new JsonObject
                    {
                        ["protocolVersion"] = 1,
                        ["agentInfo"] = new JsonObject { ["name"] = "codex-acp", ["version"] = "2.13.0" },
                    },
                }.ToJsonString());
            }
        }, ct);

        var result = await runtime.InitializeAsync(ct);
        await serverTask;

        Assert.Equal(1, result.ProtocolVersion);
        Assert.Equal([2, 1], observed.Select(x => x.Version).ToArray());
        Assert.True(observed[0].Capabilities.TryGetProperty("promptSuggestions", out _));
        Assert.True(observed[0].Capabilities.TryGetProperty("_meta", out var v2Meta));
        Assert.True(v2Meta.TryGetProperty("jetbrains", out var jetbrains));
        Assert.True(jetbrains.TryGetProperty("air", out _));
        Assert.False(observed[1].Capabilities.TryGetProperty("promptSuggestions", out _));
        Assert.False(
            observed[1].Capabilities.TryGetProperty("_meta", out var v1Meta)
            && v1Meta.TryGetProperty("jetbrains", out _));
    }

    [Fact]
    public async Task Session_runtime_emits_prompt_suggestions_for_standard_and_codex_meta_updates_without_clobbering_on_title_only_updates()
    {
        var ct = TestContext.Current.CancellationToken;
        using var clientToAgentServer = new AnonymousPipeServerStream(PipeDirection.In);
        using var clientToAgentClient = new AnonymousPipeClientStream(PipeDirection.Out, clientToAgentServer.ClientSafePipeHandle);
        using var agentToClientServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var agentToClientClient = new AnonymousPipeClientStream(PipeDirection.In, agentToClientServer.ClientSafePipeHandle);

        var events = new ConcurrentQueue<AcpRuntimeEvent>();
        await using var runtime = new AcpSessionRuntime(
            agentToClientClient,
            clientToAgentClient,
            new AcpSessionRuntimeOptions
            {
                Dialect = new CodexAdapterDialect(),
                PreferredProtocolVersion = 2,
            });
        runtime.EventReceived += events.Enqueue;

        var serverTask = Task.Run(async () =>
        {
            using var reader = new StreamReader(clientToAgentServer, Encoding.UTF8);
            await using var writer = new StreamWriter(agentToClientServer, new UTF8Encoding(false)) { AutoFlush = true };
            async Task SendAsync(JsonNode node) => await writer.WriteLineAsync(node.ToJsonString());

            var initLine = await reader.ReadLineAsync(ct);
            using (var initDoc = JsonDocument.Parse(initLine!))
            {
                await SendAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = initDoc.RootElement.GetProperty("id").GetInt32(),
                    ["result"] = new JsonObject
                    {
                        ["protocolVersion"] = 2,
                        ["agentInfo"] = new JsonObject { ["name"] = "codex-acp", ["version"] = "2.13.0" },
                    },
                });
            }

            var newLine = await reader.ReadLineAsync(ct);
            using (var newDoc = JsonDocument.Parse(newLine!))
            {
                await SendAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = newDoc.RootElement.GetProperty("id").GetInt32(),
                    ["result"] = new JsonObject { ["sessionId"] = "codex-sess-1" },
                });
            }

            async Task SendUpdateAsync(JsonObject update)
            {
                await SendAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["method"] = "session/update",
                    ["params"] = new JsonObject
                    {
                        ["sessionId"] = "codex-sess-1",
                        ["update"] = update,
                    },
                });
            }

            await SendUpdateAsync(new JsonObject
            {
                ["sessionUpdate"] = "prompt_suggestions_update",
                ["suggestions"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["prompt"] = new JsonArray
                        {
                            new JsonObject { ["type"] = "text", ["text"] = "  refactor\n\n the\t tests  " },
                        },
                    },
                    new JsonObject
                    {
                        ["prompt"] = new JsonArray
                        {
                            new JsonObject { ["type"] = "text", ["text"] = "NO_PREDICTION" },
                        },
                    },
                    new JsonObject
                    {
                        ["prompt"] = new JsonArray
                        {
                            new JsonObject { ["type"] = "text", ["text"] = "{\"text\":\"raw json\"}" },
                        },
                    },
                    new JsonObject
                    {
                        ["prompt"] = new JsonArray
                        {
                            new JsonObject { ["type"] = "text", ["text"] = "   " },
                        },
                    },
                },
            });
            await SendUpdateAsync(new JsonObject
            {
                ["sessionUpdate"] = "session_info_update",
                ["_meta"] = new JsonObject
                {
                    ["promptSuggestions"] = new JsonObject
                    {
                        ["suggestions"] = new JsonArray
                        {
                            new JsonObject { ["text"] = "explain the bugfix" },
                        },
                    },
                },
            });
            await SendUpdateAsync(new JsonObject
            {
                ["sessionUpdate"] = "session_info_update",
                ["title"] = "Title-only update",
            });
            await SendUpdateAsync(new JsonObject
            {
                ["sessionUpdate"] = "session_info_update",
                ["_meta"] = new JsonObject
                {
                    ["promptSuggestions"] = new JsonObject
                    {
                        ["suggestions"] = new JsonArray(),
                    },
                },
            });
            await SendUpdateAsync(new JsonObject
            {
                ["sessionUpdate"] = "session_info_update",
                ["title"] = "Prompt suggestions drained",
            });
        }, ct);

        var started = await runtime.StartSessionAsync("/tmp/codex-prompt-suggestions", cancellationToken: ct);
        await serverTask;
        Assert.Equal("codex-sess-1", started.SessionId);

        await WaitUntilAsync(() => events.OfType<AcpTitleUpdatedEvent>().Any(evt => evt.Title == "Prompt suggestions drained"), ct);
        var promptEvents = events.OfType<AcpPromptSuggestionsUpdatedEvent>().ToArray();
        Assert.Equal(3, promptEvents.Length);
        Assert.Equal(["refactor the tests"], promptEvents[0].Suggestions);
        Assert.Equal(["explain the bugfix"], promptEvents[1].Suggestions);
        Assert.Empty(promptEvents[2].Suggestions);
        Assert.All(promptEvents, evt => Assert.Equal("codex-sess-1", evt.SessionId));
        Assert.Contains(events, evt => evt is AcpTitleUpdatedEvent { Title: "Title-only update" });
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("NO_PREDICTION", null)]
    [InlineData("no_prediction", null)]
    [InlineData("{\"text\":\"raw json\"}", null)]
    [InlineData("[\"raw json\"]", null)]
    [InlineData("  refactor\n\n the\t tests  ", "refactor the tests")]
    [InlineData(" ordinary suggestion ", "ordinary suggestion")]
    public void Normalize_prompt_suggestion_text_sanitizes_boundary_payloads(string? raw, string? expected)
    {
        Assert.Equal(expected, AcpProtocolParser.NormalizePromptSuggestionText(raw));
    }

    [Fact]
    public void Normalize_prompt_suggestion_text_enforces_length_limit_after_normalization()
    {
        var exactlyLongEnough = new string('x', 1000);
        Assert.Equal(exactlyLongEnough, AcpProtocolParser.NormalizePromptSuggestionText(exactlyLongEnough));
        Assert.Null(AcpProtocolParser.NormalizePromptSuggestionText(new string('x', 1001)));
        Assert.Null(AcpProtocolParser.NormalizePromptSuggestionText(" \n" + new string('x', 1001) + "\t"));
    }

    [Fact]
    public void Prompt_suggestion_parsers_sanitize_entries_and_preserve_explicit_clear_invariant()
    {
        using var standardDoc = JsonDocument.Parse("""
            {
              "suggestions": [
                { "prompt": [ { "type": "text", "text": " first \n suggestion " } ] },
                { "prompt": [ { "type": "text", "text": "NO_PREDICTION" } ] },
                { "prompt": [ { "type": "text", "text": "   " } ] },
                { "prompt": [ { "type": "text", "text": "second" } ] },
                { "prompt": [
                  { "type": "text", "text": "multi-block" },
                  { "type": "text", "text": "suggestion" }
                ] }
              ]
            }
            """);
        Assert.True(AcpProtocolParser.TryParsePromptSuggestionsUpdate(standardDoc.RootElement, out var standard));
        Assert.Equal(["first suggestion", "second", "multi-block suggestion"], standard);

        using var standardClearDoc = JsonDocument.Parse("""{ "suggestions": [] }""");
        Assert.True(AcpProtocolParser.TryParsePromptSuggestionsUpdate(standardClearDoc.RootElement, out var standardCleared));
        Assert.Empty(standardCleared);

        using var missingStandardDoc = JsonDocument.Parse("""{ "other": true }""");
        Assert.False(AcpProtocolParser.TryParsePromptSuggestionsUpdate(missingStandardDoc.RootElement, out _));

        using var codexMetaDoc = JsonDocument.Parse("""
            {
              "promptSuggestions": {
                "suggestions": [ { "text": " codex\nnext " } ]
              }
            }
            """);
        Assert.True(AcpProtocolParser.TryExtractPromptSuggestionsFromMeta(codexMetaDoc.RootElement, out var codexSuggestions));
        Assert.Equal(["codex next"], codexSuggestions);

        using var explicitClearDoc = JsonDocument.Parse("""
            {
              "promptSuggestions": {
                "suggestions": []
              }
            }
            """);
        Assert.True(AcpProtocolParser.TryExtractPromptSuggestionsFromMeta(explicitClearDoc.RootElement, out var cleared));
        Assert.Empty(cleared);

        using var nullClearDoc = JsonDocument.Parse("""{ "promptSuggestions": null }""");
        Assert.True(AcpProtocolParser.TryExtractPromptSuggestionsFromMeta(nullClearDoc.RootElement, out var nullCleared));
        Assert.Empty(nullCleared);

        using var unrelatedMetaDoc = JsonDocument.Parse("""
            {
              "codex": { "title": "unrelated metadata" }
            }
            """);
        Assert.False(AcpProtocolParser.TryExtractPromptSuggestionsFromMeta(unrelatedMetaDoc.RootElement, out _));
        Assert.False(AcpProtocolParser.TryExtractPromptSuggestionsFromMeta(null, out _));
    }

    [Fact]
    public void Codex_air_isOther_form_restores_none_of_the_above_exactly_once()
    {
        var missing = ParseCodexUserInputForm(isOther: true, includeNoneOfTheAbove: false);
        var question = Assert.Single(missing.Questions, q => q.Id == "environment");
        var restored = Assert.Single(question.Options, o => o.Id == "None of the above");
        Assert.Equal("None of the above", restored.Label);
        Assert.Equal("Provide a different answer in the note field.", restored.Description);
        Assert.Contains(missing.Questions, q => q.Id == "environment_note" && q.AllowFreeText);

        var alreadyPresent = ParseCodexUserInputForm(isOther: true, includeNoneOfTheAbove: true);
        var alreadyQuestion = Assert.Single(alreadyPresent.Questions, q => q.Id == "environment");
        Assert.Single(alreadyQuestion.Options, o => o.Id == "None of the above");

        var notOther = ParseCodexUserInputForm(isOther: false, includeNoneOfTheAbove: false);
        var notOtherQuestion = Assert.Single(notOther.Questions, q => q.Id == "environment");
        Assert.DoesNotContain(notOtherQuestion.Options, o => o.Id == "None of the above");

        var absentMeta = ParseCodexUserInputForm(isOther: null, includeNoneOfTheAbove: false);
        var absentMetaQuestion = Assert.Single(absentMeta.Questions, q => q.Id == "environment");
        Assert.DoesNotContain(absentMetaQuestion.Options, o => o.Id == "None of the above");
    }

    private static AcpQuestionRequest ParseCodexUserInputForm(bool? isOther, bool includeNoneOfTheAbove)
    {
        var isOtherLiteral = isOther == true ? "true" : "false";
        var isOtherJson = isOther is null ? "" : $", \"isOther\": {isOtherLiteral}";
        var noneOption = includeNoneOfTheAbove
            ? ", { \"const\": \"None of the above\", \"title\": \"None of the above\", \"description\": \"Provide a different answer in the note field.\" }"
            : "";
        using var doc = JsonDocument.Parse($$"""
            {
              "mode": "form",
              "message": "Codex needs your input to continue.",
              "requestedSchema": {
                "type": "object",
                "required": [ "environment" ],
                "properties": {
                  "environment": {
                    "type": "string",
                    "title": "Which environment?",
                    "_meta": {
                      "codex": {
                        "isSecret": false{{isOtherJson}}
                      }
                    },
                    "oneOf": [
                      { "const": "Stable", "title": "Stable" },
                      { "const": "Nightly", "title": "Nightly" }{{noneOption}}
                    ]
                  },
                  "environment_note": {
                    "type": "string",
                    "title": "Additional answer or note",
                    "_meta": {
                      "codex": {
                        "questionId": "environment",
                        "role": "user_note",
                        "isSecret": false
                      }
                    }
                  }
                }
              }
            }
            """);
        var parsed = AcpProtocolParser.ParseFormElicitation(doc.RootElement, "codex-air-elicitation");
        return Assert.IsType<AcpQuestionRequest>(parsed);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                Assert.True(condition(), "Timed out waiting for condition.");
                return;
            }
            await Task.Delay(10, ct);
        }
    }
}
