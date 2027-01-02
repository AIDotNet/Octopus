using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Octopus.Agents.Providers;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Storage;

namespace Octopus.Agents.Tests;

public sealed class ProviderDiagnosticsAndPoolTests : IDisposable
{
    private readonly TempDir _temp = new();
    private readonly MemorySecretStore _secrets = new();
    private readonly TestPaths _paths;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ProviderDiagnosticsAndPoolTests()
    {
        _paths = new TestPaths(_temp.Path);
    }

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void ModelCatalog_loads_embedded_models_searches_by_protocol_and_enriches_specs()
    {
        Assert.NotEmpty(ModelCatalog.All);

        var opus = ModelCatalog.Find("anthropic/claude-opus-5.6");
        Assert.NotNull(opus);
        Assert.Equal("claude-opus-5-6", opus!.Id);
        Assert.Equal(1_000_000, opus.ContextWindow);
        Assert.Contains(ProviderProtocol.Anthropic, opus.Protocols);

        var anthropicMatches = ModelCatalog.Search("claude", [ProviderProtocol.Anthropic]);
        Assert.NotEmpty(anthropicMatches);
        Assert.All(anthropicMatches, m => Assert.Contains(ProviderProtocol.Anthropic, m.Protocols));

        var rawSpec = new ManagedModelSpec { Id = "gpt-6.3-astra" };
        ModelCatalog.Enrich(rawSpec);
        Assert.Equal("GPT-6.3 Astra", rawSpec.DisplayName);
        Assert.Equal(400_000, rawSpec.ContextWindow);
        Assert.NotNull(rawSpec.SupportedEfforts);
        Assert.Contains("persistent", rawSpec.SupportedEfforts!);
    }

    [Fact]
    public async Task LocalInferenceScanner_discovers_ollama_and_lmstudio_models()
    {
        var handler = new StubHttpHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.EndsWith("/api/tags", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"models":[{"name":"qwen3-coder:32b","details":{"parameter_size":"32B"}},{"name":"nomic-embed-text:latest"}]}""",
                        Encoding.UTF8,
                        "application/json"),
                };
            }
            if (url.EndsWith("/api/v0/models", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"data":[{"id":"deepseek-r1-distill","type":"llm","state":"loaded","loaded_context_length":65536},{"id":"bge-small","type":"embeddings","state":"loaded"}]}""",
                        Encoding.UTF8,
                        "application/json"),
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        using var scanner = new LocalInferenceScanner(http);
        var engines = await scanner.ScanAsync(Ct);

        var ollama = Assert.Single(engines, e => e.EngineId == "ollama-local");
        Assert.True(ollama.IsRunning);
        var ollamaModel = Assert.Single(ollama.Models);
        Assert.Equal("qwen3-coder:32b", ollamaModel.Id);
        Assert.Equal(2, ollama.Endpoints.Count);

        var lms = Assert.Single(engines, e => e.EngineId == "lmstudio-local");
        Assert.True(lms.IsRunning);
        var lmsModel = Assert.Single(lms.Models);
        Assert.Equal("deepseek-r1-distill", lmsModel.Id);
        Assert.Equal(65536, lmsModel.ContextWindow);

        var record = ollama.ToProviderRecord(preferChinese: true);
        Assert.Equal("本地 Ollama", record.Name);
        Assert.True(record.SupportsProtocol(ProviderProtocol.OpenAIChat));
        Assert.True(record.SupportsProtocol(ProviderProtocol.Anthropic));
    }

    [Fact]
    public async Task Diagnostics_anthropic_streaming_extracts_thinking_text_usage_and_redacts_secrets()
    {
        const string secretKey = "sk-ant-super-secret-token-99887766";
        var ssePayload = string.Join("\n",
        [
            "event: message_start",
            """data: {"type":"message_start","message":{"usage":{"input_tokens":14,"cache_read_input_tokens":4}}}""",
            "",
            "event: content_block_delta",
            """data: {"type":"content_block_delta","delta":{"type":"thinking_delta","thinking":"Thinking briefly."}}""",
            "",
            "event: content_block_delta",
            """data: {"type":"content_block_delta","delta":{"type":"text_delta","text":"OK"}}""",
            "",
            "event: message_delta",
            """data: {"type":"message_delta","usage":{"output_tokens":3}}""",
            "",
        ]);

        var handler = new StubHttpHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("https://gw.example.com/v1/messages", req.RequestUri!.AbsoluteUri);
            Assert.Equal($"Bearer {secretKey}", req.Headers.Authorization?.ToString());

            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ssePayload, Encoding.UTF8, "text/event-stream"),
            };
            resp.Headers.Add("x-request-id", "req_test_123");
            return resp;
        });

        using var http = new HttpClient(handler);
        var providers = new ModelProviderService(new InMemoryProviderStore(), _secrets, http);
        var provider = await providers.SaveAsync(new ModelProviderRecord
        {
            Id = "ds",
            Name = "DeepSeek",
            Endpoints =
            [
                new ProviderProtocolEndpoint { Protocol = ProviderProtocol.Anthropic, BaseUrl = "https://gw.example.com", Enabled = true, AuthEnvPreference = "ANTHROPIC_AUTH_TOKEN" },
            ],
            Models = [new ManagedModelSpec { Id = "deepseek-v4-pro", Enabled = true }],
        }, secretKey, Ct);

        var diagnostics = new ProviderDiagnosticsService(providers, http);
        var progressEvents = new List<ProviderDiagnosticProgress>();
        var outcome = await diagnostics.TestModelAsync(
            new ProviderDiagnosticRequest(provider, ProviderProtocol.Anthropic, "deepseek-v4-pro", Stream: true, MaxOutputTokens: 128),
            p => progressEvents.Add(p),
            Ct);

        Assert.True(outcome.Succeeded);
        Assert.Equal(200, outcome.StatusCode);
        Assert.Equal("OK", outcome.PreviewText);
        Assert.Equal("Thinking briefly.", outcome.ThinkingText);
        Assert.NotNull(outcome.TtftMs);
        Assert.Equal(14, outcome.Usage?.InputTokens);
        Assert.Equal(3, outcome.Usage?.OutputTokens);
        Assert.Equal(4, outcome.Usage?.CacheReadTokens);
        Assert.Contains(outcome.ResponseHeaders, h => h.Name.Equals("x-request-id", StringComparison.OrdinalIgnoreCase) && h.Value == "req_test_123");
        Assert.NotEmpty(progressEvents);

        // Secret must NEVER appear anywhere in diagnostic headers or URL.
        Assert.All(outcome.RequestHeaders, h => Assert.DoesNotContain(secretKey, h.Value, StringComparison.Ordinal));
        var authHeader = Assert.Single(outcome.RequestHeaders, h => h.Name.Equals("Authorization", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("***", authHeader.Value, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ProviderProtocol.OpenAIChat, "https://api.example.com/v1/chat/completions", "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"plan\",\"content\":\"OK\"}}]}\n\ndata: [DONE]\n\n", "OK", "plan")]
    [InlineData(ProviderProtocol.OpenAIResponses, "https://api.example.com/v1/responses", "event: response.reasoning_summary_text.delta\ndata: {\"type\":\"response.reasoning_summary_text.delta\",\"delta\":\"step\"}\n\nevent: response.output_text.delta\ndata: {\"type\":\"response.output_text.delta\",\"delta\":\"OK\"}\n\n", "OK", "step")]
    [InlineData(ProviderProtocol.Gemini, "https://api.example.com/v1beta/models/gemini-4-neon:streamGenerateContent?alt=sse", "data: {\"candidates\":[{\"content\":{\"parts\":[{\"thought\":true,\"text\":\"check\"},{\"text\":\"OK\"}]}}]}\n\n", "OK", "check")]
    public async Task Diagnostics_handles_openai_chat_responses_and_gemini_streaming(
        ProviderProtocol protocol,
        string expectedUrl,
        string sseBody,
        string expectedText,
        string expectedThinking)
    {
        var handler = new StubHttpHandler(req =>
        {
            Assert.Equal(expectedUrl, req.RequestUri!.AbsoluteUri);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sseBody, Encoding.UTF8, "text/event-stream"),
            };
        });

        using var http = new HttpClient(handler);
        var providers = new ModelProviderService(new InMemoryProviderStore(), _secrets, http);
        var provider = new ModelProviderRecord
        {
            Id = "multi",
            Name = "Multi",
            Endpoints =
            [
                new ProviderProtocolEndpoint { Protocol = ProviderProtocol.OpenAIChat, BaseUrl = "https://api.example.com/v1", Enabled = true },
                new ProviderProtocolEndpoint { Protocol = ProviderProtocol.OpenAIResponses, BaseUrl = "https://api.example.com/v1", Enabled = true },
                new ProviderProtocolEndpoint { Protocol = ProviderProtocol.Gemini, BaseUrl = "https://api.example.com", Enabled = true },
            ],
        };

        var diagnostics = new ProviderDiagnosticsService(providers, http);
        var modelId = protocol == ProviderProtocol.Gemini ? "gemini-4-neon" : "gpt-6.2-sol";
        var outcome = await diagnostics.TestModelAsync(
            new ProviderDiagnosticRequest(provider, protocol, modelId, Stream: true, OverrideApiKey: "sk-test-secret-123456"),
            cancellationToken: Ct);

        Assert.True(outcome.Succeeded, outcome.ErrorMessage);
        Assert.Equal(expectedText, outcome.PreviewText);
        Assert.Equal(expectedThinking, outcome.ThinkingText);
    }

    [Fact]
    public async Task Diagnostics_batch_runs_concurrently_and_reports_mixed_outcomes()
    {
        var handler = new StubHttpHandler(req =>
        {
            var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            if (body.Contains("bad-model", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("""{"error":{"message":"model not found"}}""", Encoding.UTF8, "application/json"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"message":{"content":"OK"}}]}""", Encoding.UTF8, "application/json"),
            };
        });

        using var http = new HttpClient(handler);
        var providers = new ModelProviderService(new InMemoryProviderStore(), _secrets, http);
        var provider = new ModelProviderRecord
        {
            Id = "batch",
            Name = "Batch",
            Protocol = ProviderProtocol.OpenAIChat,
            BaseUrl = "https://api.example.com/v1",
        };
        var diagnostics = new ProviderDiagnosticsService(providers, http);
        var events = new List<ProviderBatchModelEvent>();
        var results = await diagnostics.TestBatchAsync(
            new ProviderBatchTestRequest(provider, ProviderProtocol.OpenAIChat, ["good-1", "bad-model", "good-2"], Stream: false, OverrideApiKey: "sk-1234567890"),
            e => { lock (events) events.Add(e); },
            Ct);

        Assert.Equal(3, results.Count);
        Assert.True(results[0].Succeeded);
        Assert.False(results[1].Succeeded);
        Assert.Equal(404, results[1].StatusCode);
        Assert.Contains("model not found", results[1].ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.True(results[2].Succeeded);
        Assert.Equal(6, events.Count);
    }

    [Fact]
    public async Task ProbeSupportedEffortsAsync_detects_accepted_levels_extracts_error_hints_and_fails_cleanly_633()
    {
        // 1. Live probe accepts low, high, xhigh and rejects minimal, medium, max.
        using var liveHandler = new StubHttpHandler(req =>
        {
            var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            var effort = doc.RootElement.GetProperty("reasoning").GetProperty("effort").GetString();
            if (effort is "low" or "high" or "xhigh")
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"id":"resp_1","output_text":"OK"}""", System.Text.Encoding.UTF8, "application/json"),
                };
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"error":{"message":"Unsupported effort"}}""", System.Text.Encoding.UTF8, "application/json"),
            };
        });

        using var liveHttp = new HttpClient(liveHandler);
        var liveProviders = new ModelProviderService(new InMemoryProviderStore(), _secrets, liveHttp);
        var provider = new ModelProviderRecord
        {
            Id = "probe-633",
            Name = "Probe Provider",
            Protocol = ProviderProtocol.OpenAIResponses,
            BaseUrl = "https://api.example.com/v1",
        };
        var liveDiagnostics = new ProviderDiagnosticsService(liveProviders, liveHttp);
        var probed = await liveDiagnostics.ProbeSupportedEffortsAsync(
            provider,
            ProviderProtocol.OpenAIResponses,
            "gpt-5.4",
            overrideApiKey: "sk-probe-1234",
            cancellationToken: Ct);

        Assert.True(probed.Succeeded);
        Assert.Equal(["low", "high", "xhigh"], probed.SupportedEfforts);

        // 2. When all probes return 400 with "Supported values are: ...", extract the advertised levels.
        using var hintHandler = new StubHttpHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest)
        {
            Content = new StringContent(
                """{"error":{"message":"Invalid reasoning.effort. Supported values are: 'low', 'xhigh', 'max'."}}""",
                System.Text.Encoding.UTF8,
                "application/json"),
        });
        using var hintHttp = new HttpClient(hintHandler);
        var hintDiagnostics = new ProviderDiagnosticsService(liveProviders, hintHttp);
        var hinted = await hintDiagnostics.ProbeSupportedEffortsAsync(
            provider,
            ProviderProtocol.OpenAIResponses,
            "gpt-5.4",
            overrideApiKey: "sk-probe-1234",
            cancellationToken: Ct);

        Assert.True(hinted.Succeeded);
        Assert.Equal(["low", "xhigh", "max"], hinted.SupportedEfforts);

        // 3. Total upstream failure returns Succeeded=false so caller falls back to user's custom efforts.
        using var failHandler = new StubHttpHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("""{"error":{"message":"service unavailable"}}""", System.Text.Encoding.UTF8, "application/json"),
        });
        using var failHttp = new HttpClient(failHandler);
        var failDiagnostics = new ProviderDiagnosticsService(liveProviders, failHttp);
        var failed = await failDiagnostics.ProbeSupportedEffortsAsync(
            provider,
            ProviderProtocol.OpenAIResponses,
            "gpt-5.4",
            overrideApiKey: "sk-probe-1234",
            cancellationToken: Ct);

        Assert.False(failed.Succeeded);
        Assert.Empty(failed.SupportedEfforts);
    }

    [Fact]
    public async Task UnifiedGateway_routes_cross_provider_models_and_supports_cowork_takeover_and_slots()
    {
        using var upstream = Listen(out var upstreamUrl);
        var coworkBridge = new FakeCoWorkBridge(upstreamUrl + "/cowork", "cw-delegated-token");
        var providers = new ModelProviderService(new InMemoryProviderStore(), _secrets, cowork: coworkBridge);
        using var gateway = new ProviderGateway(providers, coworkFactory: () => coworkBridge);
        using var takeovers = new AgentTakeoverService(providers, gateway, _paths, _secrets, new FakeLoginEnvironment(), _temp.Path);

        await providers.SaveAsync(new ModelProviderRecord
        {
            Id = CoWorkProviderIds.Unified,
            Name = "CoWork",
            Endpoints =
            [
                new ProviderProtocolEndpoint { Protocol = ProviderProtocol.Anthropic, BaseUrl = upstreamUrl + "/cowork", Enabled = true, AuthEnvPreference = "ANTHROPIC_AUTH_TOKEN" },
                new ProviderProtocolEndpoint { Protocol = ProviderProtocol.OpenAIChat, BaseUrl = upstreamUrl + "/cowork/v1", Enabled = true },
            ],
            Models =
            [
                new ManagedModelSpec { Id = "claude-opus-5-6", DisplayName = "Claude Opus 5.6", Enabled = true, Tier = ModelSlotTier.Flagship },
            ],
        }, newApiKey: null, Ct);

        await providers.SaveAsync(new ModelProviderRecord
        {
            Id = "openrouter",
            Name = "OpenRouter",
            Endpoints =
            [
                new ProviderProtocolEndpoint { Protocol = ProviderProtocol.Anthropic, BaseUrl = upstreamUrl + "/or", Enabled = true, AuthEnvPreference = "ANTHROPIC_AUTH_TOKEN" },
            ],
            Models =
            [
                new ManagedModelSpec { Id = "anthropic/claude-haiku-5.5", DisplayName = "Haiku via OR", Enabled = true, Tier = ModelSlotTier.Fast },
            ],
        }, "sk-or-secret", Ct);

        // CoWork itself can now be taken over natively.
        var claude = Builtins.Get("claude");
        Assert.True(AgentTakeoverService.CanTakeOver(claude, providers.Find(CoWorkProviderIds.Unified)!));

        // Unified gateway takeover with cross-provider slot routing (Opus -> CoWork, Haiku -> OpenRouter model containing '/').
        var slots = new Dictionary<string, string>
        {
            ["flagship"] = "cowork/claude-opus-5-6",
            ["fast"] = "openrouter/anthropic/claude-haiku-5.5",
        };
        Assert.Equal(
            TakeoverResult.Applied,
            await takeovers.ApplyUnifiedAsync("claude", ProviderProtocol.Anthropic, "cowork/claude-opus-5-6", "cowork", slots, cancellationToken: Ct));

        var settingsPath = Path.Combine(_temp.Path, ".claude", "settings.json");
        var settingsJson = JsonNode.Parse(await File.ReadAllTextAsync(settingsPath, Ct));
        var env = settingsJson?["env"];
        var token = (string?)env?["ANTHROPIC_AUTH_TOKEN"];
        var baseUrl = (string?)env?["ANTHROPIC_BASE_URL"];
        Assert.NotNull(token);
        Assert.Equal("cowork/claude-opus-5-6", (string?)env?["ANTHROPIC_DEFAULT_OPUS_MODEL"]);
        Assert.Equal("openrouter/anthropic/claude-haiku-5.5", (string?)env?["ANTHROPIC_DEFAULT_HAIKU_MODEL"]);

        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        // 1. GET /v1/models aggregates both providers' models.
        using var modelsResp = await client.GetAsync(baseUrl + "/v1/models", Ct);
        Assert.Equal(HttpStatusCode.OK, modelsResp.StatusCode);
        var modelsBody = await modelsResp.Content.ReadAsStringAsync(Ct);
        Assert.Contains("cowork/claude-opus-5-6", modelsBody, StringComparison.Ordinal);
        Assert.Contains("openrouter/anthropic/claude-haiku-5.5", modelsBody, StringComparison.Ordinal);

        // 2. Request for CoWork routed model hits /cowork with delegated token and stripped model ID.
        var cwTask = client.PostAsync(baseUrl + "/v1/messages", new StringContent("""{"model":"cowork/claude-opus-5-6","messages":[]}""", Encoding.UTF8, "application/json"), Ct);
        var cwCtx = await upstream.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal("/cowork/v1/messages", cwCtx.Request.RawUrl);
        Assert.Equal("Bearer cw-delegated-token", cwCtx.Request.Headers["Authorization"]);
        using (var reader = new StreamReader(cwCtx.Request.InputStream))
        {
            var forwarded = await reader.ReadToEndAsync(Ct);
            Assert.Contains("\"claude-opus-5-6\"", forwarded, StringComparison.Ordinal);
            Assert.DoesNotContain("cowork/", forwarded, StringComparison.Ordinal);
        }
        cwCtx.Response.StatusCode = 200;
        cwCtx.Response.Close();
        using var cwResult = await cwTask;
        Assert.Equal(HttpStatusCode.OK, cwResult.StatusCode);

        // 3. Request for OpenRouter model containing a slash strips ONLY the leading "openrouter/" provider prefix!
        var orTask = client.PostAsync(baseUrl + "/v1/messages", new StringContent("""{"model":"openrouter/anthropic/claude-haiku-5.5","messages":[]}""", Encoding.UTF8, "application/json"), Ct);
        var orCtx = await upstream.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal("/or/v1/messages", orCtx.Request.RawUrl);
        Assert.Equal("Bearer sk-or-secret", orCtx.Request.Headers["Authorization"]);
        using (var reader = new StreamReader(orCtx.Request.InputStream))
        {
            var forwarded = await reader.ReadToEndAsync(Ct);
            Assert.Contains("\"anthropic/claude-haiku-5.5\"", forwarded, StringComparison.Ordinal);
            Assert.DoesNotContain("openrouter/", forwarded, StringComparison.Ordinal);
        }
        orCtx.Response.StatusCode = 200;
        orCtx.Response.Close();
        using var orResult = await orTask;
        Assert.Equal(HttpStatusCode.OK, orResult.StatusCode);

        Assert.Equal(TakeoverResult.Restored, await takeovers.RestoreAsync("claude", Ct));
    }

    private static HttpListener Listen(out string url)
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        url = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}";
        probe.Stop();
        var listener = new HttpListener();
        listener.Prefixes.Add(url + "/");
        listener.Start();
        return listener;
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class FakeCoWorkBridge(string baseUrl, string localKey) : ICoWorkProviderBridge
    {
        public bool IsSignedIn => true;

        public Task<CoWorkRuntimeEndpoint?> ResolveRuntimeEndpointAsync(ProviderProtocol protocol, CancellationToken cancellationToken = default) =>
            Task.FromResult<CoWorkRuntimeEndpoint?>(new CoWorkRuntimeEndpoint(baseUrl, localKey));
    }

    private sealed class FakeLoginEnvironment : ILoginEnvironment
    {
        public Task<IReadOnlyDictionary<string, string>> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>(StringComparer.Ordinal));
    }
}
