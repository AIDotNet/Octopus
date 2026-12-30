using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Octopus.Agents.Accounts;
using Octopus.Agents.Providers;
using Octopus.Agents.Providers.Subscription;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Storage;

namespace Octopus.Agents.Tests;

public sealed class CodexSubscriptionTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _fakeHome;
    private readonly TestAppPaths _paths;
    private readonly InMemorySecretStore _secrets;
    private readonly JsonProviderStore _store;

    public CodexSubscriptionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "octopus-codex-sub-" + Guid.NewGuid().ToString("N"));
        _fakeHome = Path.Combine(_tempDir, "home");
        Directory.CreateDirectory(_tempDir);
        Directory.CreateDirectory(_fakeHome);
        _paths = new TestAppPaths(_tempDir);
        _secrets = new InMemorySecretStore();
        _store = new JsonProviderStore(_paths);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void Preset_exposes_only_OpenAIResponses_and_latest_0_180_models()
    {
        var preset = Assert.Single(ProviderPresets.All, static p => p.Id == "openai-codex-subscription");
        Assert.Equal(ProviderPresetCategory.Subscription, preset.Category);
        Assert.Equal(ProviderAuthKind.OAuthSubscription, preset.AuthKind);
        Assert.False(preset.RequiresApiKey);

        var endpoints = preset.GetEffectiveEndpoints();
        var only = Assert.Single(endpoints);
        Assert.Equal(ProviderProtocol.OpenAIResponses, only.Protocol);
        Assert.Equal(CodexSubscriptionProtocol.BackendBaseUrl, only.BaseUrl);
        Assert.True(only.EnabledByDefault);

        Assert.Contains(preset.DefaultModels, static m => m.Id == "gpt-6.3-astra");
        Assert.Contains(preset.DefaultModels, static m => m.Id == "gpt-6.2-sol" && m.ContextWindow == 500_000);
        Assert.Contains(preset.DefaultModels, static m => m.Id == "gpt-6.1-terra");

        var record = ProviderPresets.CreateRecord(preset, preferChinese: false);
        Assert.True(record.IsCodexSubscription);
        Assert.Equal(ProviderSubscriptionSwitchModes.Failover, record.Subscription?.SwitchMode);
    }

    [Fact]
    public void ResolveClientVersion_upgrades_to_newer_installed_and_never_downgrades_below_baseline()
    {
        Assert.Equal("0.180.0", CodexSubscriptionProtocol.ResolveClientVersion());
        Assert.Equal("0.180.0", CodexSubscriptionProtocol.ResolveClientVersion(null, "0.164.0"));
        Assert.Equal("0.185.2", CodexSubscriptionProtocol.ResolveClientVersion(null, "0.185.2"));
        Assert.Equal("0.190.0", CodexSubscriptionProtocol.ResolveClientVersion("0.190.0", "0.185.2"));
        Assert.Equal("codex_cli_rs/0.180.0", CodexSubscriptionProtocol.UserAgentFor());
    }

    [Fact]
    public void BuildAuthorizeUrl_includes_pkce_originator_and_select_account_prompt()
    {
        var (_, challenge) = OAuthPkce.Create();
        var url = CodexOAuthClient.BuildAuthorizeUrl("http://localhost:1455/auth/callback", "st-123", challenge, selectAccount: true);

        Assert.Contains("response_type=code", url, StringComparison.Ordinal);
        Assert.Contains($"client_id={CodexSubscriptionProtocol.ClientId}", url, StringComparison.Ordinal);
        Assert.Contains("code_challenge_method=S256", url, StringComparison.Ordinal);
        Assert.Contains("codex_cli_simplified_flow=true", url, StringComparison.Ordinal);
        Assert.Contains("originator=codex_cli_rs", url, StringComparison.Ordinal);
        Assert.Contains("prompt=select_account", url, StringComparison.Ordinal);
    }

    [Fact]
    public void AuthFileParser_and_CredentialImport_parse_and_reject_invalid_inputs()
    {
        var jwt = BuildJwt("alice@example.com", "plus", "acct_alice_01", DateTimeOffset.UtcNow.AddHours(2));
        var authJson = BuildAuthJson(jwt, "rt_alice_12345678901234567890");

        var parsed = CodexAuthFileParser.Parse(authJson, out var err);
        Assert.Null(err);
        Assert.NotNull(parsed);
        Assert.Equal("alice@example.com", parsed.Email);
        Assert.Equal("plus", parsed.Plan);
        Assert.Equal("acct_alice_01", parsed.AccountId);

        var apiKeyAuth = """{"auth_mode":"apikey","OPENAI_API_KEY":"sk-test"}""";
        Assert.Null(CodexAuthFileParser.Parse(apiKeyAuth, out var apiKeyErr));
        Assert.NotNull(apiKeyErr);

        var entries = CodexCredentialImportParser.SplitEntries("# comment\nrt_token_one_1234567890123456\n" + authJson + "\nsk-proj-12345678901234567890");
        Assert.Equal(3, entries.Count);
        Assert.Equal(ParsedCodexCredentialKind.RefreshToken, CodexCredentialImportParser.Classify(entries[0], out _)?.Kind);
        Assert.Equal(ParsedCodexCredentialKind.CodexAuthJson, CodexCredentialImportParser.Classify(entries[1], out _)?.Kind);
        Assert.Null(CodexCredentialImportParser.Classify(entries[2], out var skErr));
        Assert.Contains("API key", skErr!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LocalCodexDiscovery_and_explicit_import_supports_multiple_accounts_and_separate_workspaces()
    {
        var ct = TestContext.Current.CancellationToken;
        var provider = await CreateSavedCodexProviderAsync(ct);

        // Default ~/.codex has Personal Plus workspace
        var defaultCodexDir = Path.Combine(_fakeHome, ".codex");
        Directory.CreateDirectory(defaultCodexDir);
        var personalJwt = BuildJwt("alice@example.com", "plus", "acct_personal", DateTimeOffset.UtcNow.AddHours(3));
        await File.WriteAllTextAsync(
            Path.Combine(defaultCodexDir, "auth.json"),
            BuildAuthJson(personalJwt, "rt_personal_1234567890123456"),
            ct);

        // Managed Codex account directory has Team workspace under the SAME email but different chatgpt_account_id
        var accountStore = new InMemoryAccountStore();
        var catalog = new AgentCatalog(_paths);
        var agentAccounts = new AgentAccountService(accountStore, _paths, _secrets, new TestShellBuilder(), home: _fakeHome);
        var codexDef = catalog.Find("codex")!;
        var managedTeam = agentAccounts.CreateManaged(codexDef, "Work Team");
        var teamJwt = BuildJwt("alice@example.com", "team", "acct_work_team", DateTimeOffset.UtcNow.AddHours(3));
        await File.WriteAllTextAsync(
            Path.Combine(managedTeam.Directory!, "auth.json"),
            BuildAuthJson(teamJwt, "rt_team_12345678901234567890"),
            ct);

        using var quotaClient = CreateMockHttpClient(_ => JsonResponse(HttpStatusCode.OK, """{"plan_type":"team","rate_limits":{"primary_window":{"used_percent":12,"resets_in_seconds":3600}}}"""));
        using var subService = new ProviderSubscriptionService(
            _store,
            _secrets,
            quota: new CodexSubscriptionQuotaService(httpClient: quotaClient),
            catalog: catalog,
            agentAccounts: agentAccounts,
            home: _fakeHome);

        var discovered = subService.DiscoverLocalCodexAccounts(provider.Id);
        Assert.Equal(2, discovered.Count);
        Assert.Contains(discovered, static c => c.ChatGptAccountId == "acct_personal" && c.Plan == "plus");
        Assert.Contains(discovered, static c => c.ChatGptAccountId == "acct_work_team" && c.Plan == "team");

        var imported = await subService.ImportLocalCodexAccountsAsync(
            provider.Id,
            discovered.Select(static c => c.AuthFilePath).ToList(),
            ct);
        Assert.Equal(2, imported.ImportedCount);
        Assert.Equal(0, imported.FailedCount);

        // Both workspaces stay distinct because their UpstreamAccountId differs!
        var storedAccounts = subService.ListAccounts(provider.Id);
        Assert.Equal(2, storedAccounts.Count);

        // Tokens never appear in providers.json on disk
        var diskJson = await File.ReadAllTextAsync(Path.Combine(_tempDir, "providers.json"), ct);
        Assert.DoesNotContain("rt_personal_", diskJson, StringComparison.Ordinal);
        Assert.DoesNotContain("rt_team_", diskJson, StringComparison.Ordinal);

        // Re-importing the same auth file updates in place instead of duplicating
        var reimported = await subService.ImportLocalCodexAccountsAsync(provider.Id, [discovered[0].AuthFilePath], ct);
        Assert.Equal(1, reimported.ImportedCount);
        Assert.Equal(SubscriptionImportItemStatus.Updated, reimported.Items[0].Status);
        Assert.Equal(2, subService.ListAccounts(provider.Id).Count);

        // Export round-trip includes both refresh tokens
        var exported = await subService.ExportCredentialsAsync(provider.Id, ct);
        Assert.Equal(2, exported.ExportedCount);
        Assert.Contains("rt_personal_1234567890123456", exported.Text, StringComparison.Ordinal);
        Assert.Contains("rt_team_12345678901234567890", exported.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Quota_ignores_Cloudflare_403_HTML_and_falls_back_to_wham_usage_and_redeems_reset_credit()
    {
        var ct = TestContext.Current.CancellationToken;
        var provider = await CreateSavedCodexProviderAsync(ct);
        var jwt = BuildJwt("bob@example.com", "pro", "acct_bob", DateTimeOffset.UtcNow.AddHours(2));
        var authJson = BuildAuthJson(jwt, "rt_bob_12345678901234567890");

        var usageHit = 0;
        var consumed = false;
        using var http = CreateMockHttpClient(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/codex/usage", StringComparison.Ordinal))
            {
                // Simulate Cloudflare WAF 403 HTML block
                return new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    Content = new StringContent("<html><body>Just a moment...</body></html>", Encoding.UTF8, "text/html"),
                };
            }

            if (url.Contains("/wham/usage", StringComparison.Ordinal))
            {
                usageHit++;
                var pct = consumed ? 0 : 100;
                var usageJson = "{\"plan_type\":\"pro\",\"rate_limit\":{\"primary_window\":{\"used_percent\":" + pct
                    + ",\"reset_at\":1900000000,\"limit_window_seconds\":18000},\"secondary_window\":{\"used_percent\":35,\"reset_at\":1900500000,\"limit_window_seconds\":604800}}}";
                return JsonResponse(HttpStatusCode.OK, usageJson);
            }

            if (url.EndsWith("/wham/rate-limit-reset-credits", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """{"available_count":1,"credits":[{"id":"cred_1","status":"available"}]}""");
            }

            if (url.EndsWith("/wham/rate-limit-reset-credits/consume", StringComparison.Ordinal))
            {
                consumed = true;
                return JsonResponse(HttpStatusCode.OK, """{"ok":true}""");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var subService = new ProviderSubscriptionService(
            _store,
            _secrets,
            quota: new CodexSubscriptionQuotaService(httpClient: http),
            home: _fakeHome);

        var batch = await subService.ImportCredentialsAsync(provider.Id, authJson, cancellationToken: ct);
        Assert.Equal(1, batch.ImportedCount);
        var account = Assert.Single(subService.ListAccounts(provider.Id));
        Assert.Equal(SubscriptionAccountStatus.Active, account.Status);
        Assert.Equal(100, account.Quota?.Session?.UsedPercent);
        Assert.Equal(35, account.Quota?.Weekly?.UsedPercent);
        Assert.True(usageHit >= 1);

        // Simulate 429 cooldown then redeem a reset credit -> cooldown should lift automatically
        _ = await subService.FailOverAsync(provider.Id, account.Id, DateTimeOffset.UtcNow.AddHours(1), "429 Rate limited.", [account.Id], ct);
        var cooling = Assert.Single(subService.ListAccounts(provider.Id));
        Assert.True(cooling.IsCooling(DateTimeOffset.UtcNow));

        var credits = await subService.ListResetCreditsAsync(provider.Id, account.Id, ct);
        Assert.NotNull(credits);
        Assert.Equal(1, credits.AvailableCount);

        var afterRedeem = await subService.ConsumeResetCreditAsync(provider.Id, account.Id, "cred_1", ct);
        Assert.Equal(0, afterRedeem.Quota?.Session?.UsedPercent);
        Assert.False(afterRedeem.IsCooling(DateTimeOffset.UtcNow));
        Assert.Equal(0, afterRedeem.ResetCredits?.AvailableCount);
    }

    [Fact]
    public void Scheduler_supports_balanced_sticky_affinity_and_quota_aware_modes()
    {
        var now = DateTimeOffset.UtcNow;
        var scheduler = new SubscriptionAccountScheduler();

        var accA = new ProviderSubscriptionAccount
        {
            Id = "a",
            DisplayName = "A",
            Enabled = true,
            Status = SubscriptionAccountStatus.Active,
            SortOrder = 0,
            Quota = new ProviderQuotaSnapshot
            {
                FetchedAtUtc = now,
                Session = new ProviderQuotaWindow { UsedPercent = 60, ResetsAtUtc = now.AddHours(2) },
                Weekly = new ProviderQuotaWindow { UsedPercent = 50, ResetsAtUtc = now.AddDays(1) },
            },
        };
        var accB = new ProviderSubscriptionAccount
        {
            Id = "b",
            DisplayName = "B",
            Enabled = true,
            Status = SubscriptionAccountStatus.Active,
            SortOrder = 1,
            Quota = new ProviderQuotaSnapshot
            {
                FetchedAtUtc = now,
                Session = new ProviderQuotaWindow { UsedPercent = 15, ResetsAtUtc = now.AddHours(4) },
                Weekly = new ProviderQuotaWindow { UsedPercent = 10, ResetsAtUtc = now.AddDays(5) },
            },
        };
        IReadOnlyList<ProviderSubscriptionAccount> accounts = [accA, accB];

        // Usage mode prefers lowest utilization (accB at 15%)
        using (var usagePick = scheduler.Pick("p1", accounts, ProviderSubscriptionSwitchModes.Usage))
        {
            Assert.Equal("b", usagePick?.AccountId);
        }

        // Smart mode prefers soonest-resetting healthy account (accA resets in 2h vs 4h)
        using (var smartPick = scheduler.Pick("p1", accounts, ProviderSubscriptionSwitchModes.Smart))
        {
            Assert.Equal("a", smartPick?.AccountId);
        }

        // Balanced mode spreads concurrent requests and keeps sticky session bound
        using var lease1 = scheduler.Pick("p1", accounts, ProviderSubscriptionSwitchModes.Balanced, stickyKey: "sess-1");
        Assert.Equal("a", lease1?.AccountId);
        using var lease2 = scheduler.Pick("p1", accounts, ProviderSubscriptionSwitchModes.Balanced, stickyKey: "sess-2");
        Assert.Equal("b", lease2?.AccountId);
        using var lease1Again = scheduler.Pick("p1", accounts, ProviderSubscriptionSwitchModes.Balanced, stickyKey: "sess-1");
        Assert.Equal("a", lease1Again?.AccountId);
        Assert.Equal("affinity", lease1Again?.Reason);
    }

    [Fact]
    public async Task CodexGatewayShaping_shapes_body_compresses_zstd_and_collapses_SSE_for_non_streaming_callers()
    {
        var ct = TestContext.Current.CancellationToken;
        var rawRequest = """
            {
              "model": "gpt-6.3-astra",
              "input": "hello codex",
              "stream": false,
              "store": true,
              "max_output_tokens": 256,
              "temperature": 0.7,
              "user": "u1",
              "prompt_cache_key": "conv-42"
            }
            """;

        var shaped = CodexGatewayShaping.ShapeResponsesRequestBody(Encoding.UTF8.GetBytes(rawRequest));
        Assert.False(shaped.ClientWantedStream);
        Assert.Equal("conv-42", shaped.PromptCacheKey);

        var obj = JsonNode.Parse(shaped.Body)!.AsObject();
        Assert.False(obj["store"]!.GetValue<bool>());
        Assert.True(obj["stream"]!.GetValue<bool>());
        Assert.Equal("", obj["instructions"]!.GetValue<string>());
        Assert.Null(obj["max_output_tokens"]);
        Assert.Null(obj["temperature"]);
        Assert.Null(obj["user"]);
        var inputArr = Assert.IsType<JsonArray>(obj["input"]);
        Assert.Equal("user", inputArr[0]!["role"]!.GetValue<string>());

        // zstd round-trip via .NET 11 built-in ZstandardStream
        var compressed = CodexGatewayShaping.CompressZstd(shaped.Body);
        var decompressed = CodexGatewayShaping.DecompressIfNeeded(compressed, "zstd");
        Assert.Equal(shaped.Body, decompressed);

        // SSE collapse back to single JSON object
        var sse = "event: response.output_text.delta\ndata: {\"type\":\"response.output_text.delta\",\"delta\":\"OK\"}\n\n"
            + "event: response.completed\ndata: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_1\",\"status\":\"completed\",\"output_text\":\"OK\"}}\n\n";
        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes(sse));
        var collapsed = await CodexGatewayShaping.CollapseSseToCompletedResponseJsonAsync(ms, ct);
        Assert.NotNull(collapsed);
        var collapsedJson = JsonNode.Parse(collapsed!)!.AsObject();
        Assert.Equal("resp_1", collapsedJson["id"]!.GetValue<string>());
        Assert.Equal("OK", collapsedJson["output_text"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProviderGateway_forwards_codex_headers_fails_over_on_429_and_collapses_non_stream(bool shared)
    {
        var ct = TestContext.Current.CancellationToken;
        var provider = await CreateSavedCodexProviderAsync(ct);

        var jwtA = BuildJwt("a@example.com", "plus", "acct_A", DateTimeOffset.UtcNow.AddHours(2));
        var jwtB = BuildJwt("b@example.com", "pro", "acct_B", DateTimeOffset.UtcNow.AddHours(2));
        var authA = BuildAuthJson(jwtA, "rt_a_12345678901234567890");
        var authB = BuildAuthJson(jwtB, "rt_b_12345678901234567890");

        var seenAccounts = new List<string>();
        string? seenOriginator = null;
        string? seenUserAgent = null;
        string? seenContentEncoding = null;
        string? decompressedUpstreamBody = null;

        using var upstreamHttp = CreateMockHttpClient(req =>
        {
            var acct = req.Headers.TryGetValues("chatgpt-account-id", out var acctVals) ? acctVals.FirstOrDefault() ?? "" : "";
            seenAccounts.Add(acct);
            seenOriginator = req.Headers.TryGetValues("originator", out var orig) ? orig.FirstOrDefault() : null;
            seenUserAgent = req.Headers.UserAgent.ToString();
            seenContentEncoding = req.Content?.Headers.ContentEncoding.FirstOrDefault();

            if (req.Content is not null)
            {
                var rawBytes = req.Content.ReadAsByteArrayAsync(ct).GetAwaiter().GetResult();
                var plain = CodexGatewayShaping.DecompressIfNeeded(rawBytes, seenContentEncoding);
                decompressedUpstreamBody = Encoding.UTF8.GetString(plain);
            }

            if (acct == "acct_A")
            {
                var limited = new HttpResponseMessage((HttpStatusCode)429)
                {
                    Content = new StringContent("""{"error":{"message":"rate limit exceeded"}}""", Encoding.UTF8, "application/json"),
                };
                limited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(15));
                return limited;
            }

            var sse = "event: response.completed\ndata: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_ok\",\"status\":\"completed\"}}\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
            };
        });

        using var quotaHttp = CreateMockHttpClient(_ => JsonResponse(HttpStatusCode.OK, """{"plan_type":"pro","rate_limits":{"primary_window":{"used_percent":10,"resets_in_seconds":3600}}}"""));
        using var subService = new ProviderSubscriptionService(_store, _secrets, quota: new CodexSubscriptionQuotaService(httpClient: quotaHttp), home: _fakeHome);
        await subService.ImportCredentialsAsync(provider.Id, authA + "\n" + authB, cancellationToken: ct);

        using var providerService = new ModelProviderService(_store, _secrets, httpClient: upstreamHttp, subscriptionFactory: () => subService);
        using var gateway = new ProviderGateway(providerService, subscriptionFactory: () => subService, httpClient: upstreamHttp);
        using var service = new AgentGatewayService(providerService, gateway, _paths);
        service.Save(new AgentGatewayPolicy("codex", true, ProviderProtocol.OpenAIResponses, [provider.Id], true, ["b"]));
        var endpoint = shared ? service.OpenRemote("codex", "b") : null;
        if (shared) Assert.NotNull(endpoint);
        using var lease = endpoint?.Lease ?? gateway.Open(provider.WithProtocolView(ProviderProtocol.OpenAIResponses));

        using var downstream = new HttpClient();
        using var req = new HttpRequestMessage(HttpMethod.Post, gateway.ClientUrl(ProviderProtocol.OpenAIResponses) + "/responses")
        {
            Content = new StringContent("""{"model":"gpt-6.3-astra","input":"ping","stream":false,"max_output_tokens":64}""", Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", endpoint?.LocalToken ?? Assert.IsType<ProviderSessionLease>(lease).Token);

        using var resp = await downstream.SendAsync(req, ct);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var respBody = await resp.Content.ReadAsStringAsync(ct);
        Assert.Contains("resp_ok", respBody, StringComparison.Ordinal);

        // Verified: Account A hit 429, cooled down, automatically failed over to Account B
        Assert.Equal(["acct_A", "acct_B"], seenAccounts);
        Assert.Equal(CodexSubscriptionProtocol.Originator, seenOriginator);
        Assert.Equal("codex_cli_rs/0.180.0", seenUserAgent);
        Assert.Equal("zstd", seenContentEncoding);
        Assert.NotNull(decompressedUpstreamBody);
        Assert.Contains("\"stream\":true", decompressedUpstreamBody!, StringComparison.Ordinal);
        Assert.Contains("\"store\":false", decompressedUpstreamBody!, StringComparison.Ordinal);
        Assert.DoesNotContain("max_output_tokens", decompressedUpstreamBody!, StringComparison.Ordinal);

        var accountsAfter = subService.ListAccounts(provider.Id);
        var accA = Assert.Single(accountsAfter, static a => a.UpstreamAccountId == "acct_A");
        var accB = Assert.Single(accountsAfter, static a => a.UpstreamAccountId == "acct_B");
        Assert.True(accA.IsCooling(DateTimeOffset.UtcNow));
        Assert.True(accB.IsCurrent);
    }

    [Fact]
    public async Task FetchRemoteModels_sends_latest_client_version_and_codex_headers()
    {
        var ct = TestContext.Current.CancellationToken;
        var provider = await CreateSavedCodexProviderAsync(ct);
        var jwt = BuildJwt("models@example.com", "pro", "acct_models", DateTimeOffset.UtcNow.AddHours(2));
        var auth = BuildAuthJson(jwt, "rt_models_12345678901234567");

        Uri? capturedUri = null;
        using var http = CreateMockHttpClient(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/models", StringComparison.Ordinal))
            {
                capturedUri = req.RequestUri;
                return JsonResponse(HttpStatusCode.OK, """{"models":[{"slug":"gpt-6.3-astra","display_name":"GPT-6.3 Astra","visibility":"list","priority":1,"context_window":272000},{"slug":"gpt-reserve","visibility":"hide","priority":2}]}""");
            }

            return JsonResponse(HttpStatusCode.OK, """{"plan_type":"pro","rate_limits":{"primary_window":{"used_percent":5,"resets_in_seconds":3600}}}""");
        });

        using var subService = new ProviderSubscriptionService(_store, _secrets, quota: new CodexSubscriptionQuotaService(httpClient: http), home: _fakeHome);
        await subService.ImportCredentialsAsync(provider.Id, auth, cancellationToken: ct);
        using var providerService = new ModelProviderService(_store, _secrets, httpClient: http, subscriptionFactory: () => subService);

        var models = await providerService.FetchRemoteModelsAsync(provider, cancellationToken: ct);
        Assert.NotNull(capturedUri);
        Assert.Contains("client_version=0.180.0", capturedUri!.Query, StringComparison.Ordinal);
        var only = Assert.Single(models);
        Assert.Equal("gpt-6.3-astra", only.Id);
        Assert.Equal(272_000, only.ContextWindow);
    }

    [Fact]
    public async Task SaveAsync_preserves_live_subscription_accounts_and_unified_pool_handles_zstd_and_tunnel_rebind()
    {
        var ct = TestContext.Current.CancellationToken;
        var provider = await CreateSavedCodexProviderAsync(ct);

        var jwt = BuildJwt("pool@example.com", "pro", "acct_pool", DateTimeOffset.UtcNow.AddHours(2));
        var auth = BuildAuthJson(jwt, "rt_pool_12345678901234567890");

        string? seenUpstreamModel = null;
        using var http = CreateMockHttpClient(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/responses", StringComparison.Ordinal))
            {
                var raw = req.Content!.ReadAsByteArrayAsync(ct).GetAwaiter().GetResult();
                var plain = CodexGatewayShaping.DecompressIfNeeded(raw, req.Content.Headers.ContentEncoding.FirstOrDefault());
                seenUpstreamModel = JsonNode.Parse(plain)!["model"]!.GetValue<string>();
                var sse = "event: response.completed\ndata: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_pool\",\"status\":\"completed\"}}\n\n";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
                };
            }

            return JsonResponse(HttpStatusCode.OK, """{"plan_type":"pro","rate_limits":{"primary_window":{"used_percent":5,"resets_in_seconds":3600}}}""");
        });

        using var subService = new ProviderSubscriptionService(_store, _secrets, quota: new CodexSubscriptionQuotaService(httpClient: http), home: _fakeHome);
        await subService.ImportCredentialsAsync(provider.Id, auth, cancellationToken: ct);
        Assert.Single(subService.ListAccounts(provider.Id));

        // Saving a stale UI clone (with outdated/empty accounts) must NEVER wipe live subscription accounts!
        using var providerService = new ModelProviderService(_store, _secrets, httpClient: http, subscriptionFactory: () => subService);
        var staleClone = provider.WithProtocolView(ProviderProtocol.OpenAIResponses);
        staleClone.Name = "Renamed Codex Sub";
        staleClone.Subscription!.Accounts = [];
        await providerService.SaveAsync(staleClone, cancellationToken: ct);
        Assert.Single(subService.ListAccounts(provider.Id));

        // Unified Model Pool + zstd-compressed client body must route cleanly without double-decompression.
        using var gateway = new ProviderGateway(providerService, subscriptionFactory: () => subService, httpClient: http);
        using var poolLease = gateway.OpenPool(ProviderProtocol.OpenAIResponses);
        using var downstream = new HttpClient();
        var zstdPayload = CodexGatewayShaping.CompressZstd(Encoding.UTF8.GetBytes("""{"model":"codex-sub/gpt-6.3-astra","input":"hi","stream":false}"""));
        using var poolReq = new HttpRequestMessage(HttpMethod.Post, gateway.ClientUrl(ProviderProtocol.OpenAIResponses) + "/responses")
        {
            Content = new ByteArrayContent(zstdPayload),
        };
        poolReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        poolReq.Content.Headers.ContentEncoding.Add("zstd");
        poolReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", poolLease.Token);

        using var poolResp = await downstream.SendAsync(poolReq, ct);
        Assert.Equal(HttpStatusCode.OK, poolResp.StatusCode);
        Assert.Equal("gpt-6.3-astra", seenUpstreamModel);

        // EnsureTunnelEndpoint must recover after disable -> re-enable cycle.
        var (_, firstToken) = gateway.EnsureTunnelEndpoint(providerService.Find(provider.Id)!);
        providerService.SetEnabled(provider.Id, false);
        providerService.SetEnabled(provider.Id, true);
        var (reboundUrl, secondToken) = gateway.EnsureTunnelEndpoint(providerService.Find(provider.Id)!);
        Assert.NotEqual(firstToken, secondToken);
        Assert.StartsWith("http://127.0.0.1:", reboundUrl, StringComparison.Ordinal);
    }

    private async Task<ModelProviderRecord> CreateSavedCodexProviderAsync(CancellationToken ct)
    {
        var preset = ProviderPresets.All.First(static p => p.Id == "openai-codex-subscription");
        var record = ProviderPresets.CreateRecord(preset);
        record.Id = "codex-sub";
        using var svc = new ModelProviderService(_store, _secrets);
        return await svc.SaveAsync(record, cancellationToken: ct);
    }

    private static string BuildAuthJson(string jwt, string refreshToken) =>
        new JsonObject
        {
            ["auth_mode"] = "chatgpt",
            ["tokens"] = new JsonObject
            {
                ["access_token"] = jwt,
                ["refresh_token"] = refreshToken,
                ["id_token"] = jwt,
            },
        }.ToJsonString();

    private static string BuildJwt(string email, string plan, string chatGptAccountId, DateTimeOffset expiresAt)
    {
        var header = Base64Url("""{"alg":"none","typ":"JWT"}""");
        var payloadObj = new JsonObject
        {
            ["email"] = email,
            ["exp"] = expiresAt.ToUnixTimeSeconds(),
            ["https://api.openai.com/auth"] = new JsonObject
            {
                ["chatgpt_account_id"] = chatGptAccountId,
                ["chatgpt_plan_type"] = plan,
            },
        };
        var payload = Base64Url(payloadObj.ToJsonString());
        return $"{header}.{payload}.sig";
    }

    private static string Base64Url(string text) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static HttpClient CreateMockHttpClient(Func<HttpRequestMessage, HttpResponseMessage> handler) =>
        new(new DelegateHandler(handler));

    private static HttpResponseMessage JsonResponse(HttpStatusCode code, string json) =>
        new(code)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class TestAppPaths(string dir) : IAppPaths
    {
        public string DataDirectory => dir;
        public string CacheDirectory => dir;
        public string LogDirectory => dir;
    }

    private sealed class InMemorySecretStore : ISecretStore
    {
        private readonly Dictionary<(string Service, string Key), string> _map = [];
        public bool IsAvailable => true;

        public Task<string?> GetAsync(string service, string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(_map.GetValueOrDefault((service, key)));

        public Task SetAsync(string service, string key, string secret, CancellationToken cancellationToken = default)
        {
            _map[(service, key)] = secret;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string service, string key, CancellationToken cancellationToken = default)
        {
            _map.Remove((service, key));
            return Task.CompletedTask;
        }
    }
}
