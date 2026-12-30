using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Octopus.Agents.Providers;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Storage;

namespace Octopus.Agents.Tests;

public sealed class ProviderGatewayTests : IDisposable
{
    private readonly TempDir _temp = new();
    private readonly MemorySecretStore _secrets = new();
    private readonly ModelProviderService _providers;
    private readonly ProviderGateway _gateway;
    private readonly AgentTakeoverService _takeovers;
    private readonly TestPaths _paths;
    private readonly AgentBackendResolver _resolver;
    private readonly HttpClient _client = new(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(10) };
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ProviderGatewayTests()
    {
        _paths = new TestPaths(_temp.Path);
        _providers = new ModelProviderService(new InMemoryProviderStore(), _secrets);
        _gateway = new ProviderGateway(_providers);
        _takeovers = CreateTakeovers(_gateway);
        _resolver = new AgentBackendResolver(_providers, new ProviderMaterializer(_paths, _temp.Path), gateway: _gateway, takeovers: _takeovers);
    }

    private AgentTakeoverService CreateTakeovers(ProviderGateway gateway) =>
        new(_providers, gateway, _paths, _secrets, new FakeLoginEnvironment(), _temp.Path);

    private Task<ModelProviderRecord> SaveAsync(string id, string url, ProviderProtocol protocol = ProviderProtocol.Anthropic) =>
        _providers.SaveAsync(new ModelProviderRecord
        {
            Id = id,
            Name = id,
            BaseUrl = url,
            Protocol = protocol,
            AuthEnvPreference = "ANTHROPIC_API_KEY",
            Headers = { ["X-Provider"] = "upstream-only" },
            Models = [new ManagedModelSpec { Id = "test-model" }],
        }, "private-" + id, Ct);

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

    [Fact]
    public async Task Every_session_capable_builtin_can_use_the_gateway_without_writing_native_settings()
    {
        using var service = new AgentGatewayService(_providers, _gateway, _paths);
        var validation = new FakeRunner((_, _, _) => new ProcessResult(0, """{"valid":true}""", "", false));
        using var resolver = new AgentBackendResolver(_providers, new ProviderMaterializer(_paths, _temp.Path),
            gateway: _gateway, agentGateway: service, devinValidator: new DevinModelValidator(validation));
        var protocols = Enum.GetValues<ProviderProtocol>();
        foreach (var protocol in protocols)
        {
            await SaveAsync(protocol.ToString(), "https://example.invalid", protocol);
        }
        foreach (var agent in Builtins.All.Definitions)
        {
            if (!agent.SupportsManagedProviders)
            {
                service.Save(new AgentGatewayPolicy(agent.Id, true, ProviderProtocol.OpenAIChat, ["OpenAIChat"], true));
                Assert.Empty(service.Models(agent.Id));
                Assert.Null(service.OpenRemote(agent.Id, "b"));
                continue;
            }
            var supported = protocols.Where(candidate => ManagedClientConfiguration.Supports(agent, candidate)).ToList();
            Assert.NotEmpty(supported);
            foreach (var protocol in supported)
            {
                service.Save(new AgentGatewayPolicy(agent.Id, true, protocol, [protocol.ToString()], true));
                var profile = new AgentProfile { Command = Path.Combine(_temp.Path, agent.Id) };
                var result = await resolver.ResolveAsync(agent, profile, cancellationToken: Ct);
                using var local = result.Lease;
                Assert.Equal(AgentBackendRefs.PoolBackendRef, result.BackendRef);
                Assert.Equal(protocol, result.Provider?.Protocol);
                Assert.Equal(agent.ProviderSupport?.TerminalOnly == true, result.RequiresTerminal);
                var env = Assert.IsType<ManagedClientEnvironment>(result.Environment);
                Assert.DoesNotContain(env.Values, value => value.Contains("private-" + protocol, StringComparison.Ordinal));
                var endpoint = service.OpenRemote(agent.Id, "b");
                Assert.NotNull(endpoint);
                using var remote = endpoint.Lease;
                Assert.Equal("test-model", Assert.Single(endpoint.Models).Id);
            }
        }
        Assert.DoesNotContain(Directory.EnumerateDirectories(_temp.Path), d => Path.GetFileName(d).StartsWith('.'));
    }

    [Theory]
    [InlineData("kilo", ProviderMaterializer.KiloConfigContentEnv)]
    [InlineData("mimo", ProviderMaterializer.MiMoConfigContentEnv)]
    public void Overlay_preserves_plugins_without_inheriting_other_routes(string id, string variable)
    {
        var provider = new ModelProviderRecord { Id = "pool", Name = "pool", Protocol = ProviderProtocol.OpenAIChat, BaseUrl = "http://127.0.0.1:8000/v1" };
        var overlay = new ProviderMaterializer(_paths, _temp.Path).Materialize(Builtins.Get(id), provider, "local-only", "chosen");
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [variable] = """
                {"plugin":["one"],"enabled_providers":["native"],"provider":{"octopus":{"options":{"headers":{"X-Account":"native"}}}}}
                """,
        };
        new ManagedClientEnvironment(overlay.Environment).Apply(env, overlay.UnsetEnvironment);
        var config = JsonNode.Parse(env[variable]);
        Assert.Equal("one", config?["plugin"]?[0]?.GetValue<string>());
        Assert.Equal("octopus/chosen", config?["model"]?.GetValue<string>());
        Assert.DoesNotContain("native", env[variable]);
    }

    [Theory]
    [InlineData("http://127.0.0.1:8000/v1", "http://127.0.0.1:8000")]
    [InlineData("http://127.0.0.1:8000/t/alias/v1/", "http://127.0.0.1:8000/t/alias")]
    [InlineData("http://127.0.0.1:8000/t/alias", "http://127.0.0.1:8000/t/alias")]
    public void Poolside_standalone_preserves_tunnel_prefix_and_appends_its_own_api_version(string url, string expectedRoot)
    {
        var agent = Assert.IsType<AgentDefinition>(Builtins.All.Find("poolside"));
        var provider = new ModelProviderRecord { Id = "pool", Name = "pool", Protocol = ProviderProtocol.OpenAIChat, BaseUrl = url };
        var env = new ProviderMaterializer(_paths, _temp.Path).Materialize(agent, provider, "local-only", "chosen").Environment;
        Assert.Equal(expectedRoot, env["POOLSIDE_STANDALONE_BASE_URL"]);
        Assert.Equal("local-only", env["POOLSIDE_API_KEY"]);
        Assert.Equal("chosen", env["POOLSIDE_STANDALONE_MODEL"]);
        Assert.False(ManagedClientConfiguration.Supports(agent, ProviderProtocol.OpenAIResponses));
    }

    [Theory]
    [InlineData(0, "{\"valid\":true}", true)]
    [InlineData(2, "unrecognized subcommand", false)]
    [InlineData(0, "{\"valid\":false}", false)]
    [InlineData(0, "unexpected output", false)]
    public async Task Devin_requires_the_local_air_gapped_cli_to_accept_the_models_file(int code, string output, bool accepted)
    {
        using var service = new AgentGatewayService(_providers, _gateway, _paths);
        var agent = Assert.IsType<AgentDefinition>(Builtins.All.Find("devin"));
        var profile = new AgentProfile { Command = Path.Combine(_temp.Path, "devin") };
        var runner = new FakeRunner((executable, arguments, env) =>
        {
            Assert.Equal(profile.Command, executable);
            Assert.Null(env);
            var args = arguments.ToArray();
            Assert.Equal(["models", "validate", "--file", args[3], "--format", "json"], args);
            var content = File.ReadAllText(args[3]);
            Assert.DoesNotContain("private-", content);
            Assert.DoesNotContain("oct-local-", content);
            var model = JsonNode.Parse(content)?["models"]?[0];
            Assert.Equal("responses", model?["api"]?.GetValue<string>());
            Assert.Equal(ProviderMaterializer.ProviderKeyEnvName, model?["api_key"]?["env"]?.GetValue<string>());
            Assert.True(model?["default"]?.GetValue<bool>());
            return new ProcessResult(code, output, "", false);
        });
        using var resolver = new AgentBackendResolver(_providers, new ProviderMaterializer(_paths, _temp.Path),
            gateway: _gateway, agentGateway: service, devinValidator: new DevinModelValidator(runner));
        var account = await resolver.ResolveAsync(agent, profile, cancellationToken: Ct);
        Assert.False(account.IsProvider);
        Assert.Empty(runner.Calls);
        await SaveAsync("devin-upstream", "https://example.invalid/v1", ProviderProtocol.OpenAIResponses);
        service.Save(new AgentGatewayPolicy("devin", true, ProviderProtocol.OpenAIResponses, ["devin-upstream"]));
        if (accepted)
        {
            var result = await resolver.ResolveAsync(agent, profile, cancellationToken: Ct);
            using var lease = result.Lease;
            var env = Assert.IsType<ManagedClientEnvironment>(result.Environment);
            Assert.Equal(profile.Command, env.ValidatedExecutable);
            Assert.Equal("test-model", env["DEVIN_MODEL"]);
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => resolver.ResolveAsync(agent, profile, cancellationToken: Ct));
        }
        Assert.Single(runner.Calls);
    }

    [Fact]
    public async Task A_pinned_gateway_without_a_route_never_launches_the_native_account()
    {
        using var service = new AgentGatewayService(_providers, _gateway, _paths);
        using var resolver = new AgentBackendResolver(_providers, new ProviderMaterializer(_paths, _temp.Path),
            gateway: _gateway, agentGateway: service);
        foreach (var backend in new[] { AgentBackendRefs.PoolBackendRef, AgentBackendRefs.Tunnel("previous") })
        {
            var launch = new AgentLaunchOptions { BackendPinned = true, BackendRef = backend };
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                resolver.ResolveAsync(Builtins.Get("poolside"), new AgentProfile(), launch: launch, cancellationToken: Ct));
        }
    }

    [Fact]
    public void A_reconnected_gateway_cannot_overwrite_a_running_clients_route()
    {
        var agent = Builtins.Get("junie");
        var provider = new ModelProviderRecord { Id = "octopus-gateway-a", Name = "Octopus Gateway", Protocol = ProviderProtocol.OpenAIChat };
        var materializer = new ProviderMaterializer(_paths, _temp.Path);
        var first = materializer.Materialize(agent, provider, "local", "same-model", "http://127.0.0.1:8000/t/one/v1");
        var second = materializer.Materialize(agent, provider, "local", "same-model", "http://127.0.0.1:8000/t/two/v1");
        Assert.NotEqual(first.IsolatedConfigDir, second.IsolatedConfigDir);
        Assert.Contains("/t/one/v1/", File.ReadAllText(Path.Combine(first.Environment["JUNIE_HOME"], "models", "octopus.json")));
    }

    [Fact]
    public async Task Machine_policy_persists_order_deduplicates_models_and_limits_sharing()
    {
        await SaveAsync("first", "https://a.invalid/v1");
        var second = await SaveAsync("second", "https://b.invalid/v1");
        second.AllowRemoteTunnel = false;
        second.Models.Add(new ManagedModelSpec { Id = "second-only" });
        second.Models.Add(new ManagedModelSpec { Id = "disabled", Enabled = false });
        second.Models.Add(new ManagedModelSpec { Id = "incompatible", Protocols = [ProviderProtocol.OpenAIChat] });
        await _providers.SaveAsync(second, cancellationToken: Ct);
        using var service = new AgentGatewayService(_providers, _gateway, _paths);
        service.Save(new AgentGatewayPolicy("claude", true, ProviderProtocol.Anthropic, ["second", "first", "second"], true, ["other"]));
        service.SetPreference("other");
        Assert.Equal("second/test-model", _gateway.BuildPoolModels(ProviderProtocol.Anthropic, ["second", "first"])[0].Id);

        using var reopened = new AgentGatewayService(_providers, _gateway, _paths);
        Assert.Equal("other", reopened.Preference);
        Assert.Equal(["second", "first"], Assert.Single(reopened.Policies).ProviderIds);
        Assert.Equal(["test-model", "second-only"], reopened.Models("claude").Select(m => m.Id));
        Assert.Equal("test-model", Assert.Single(reopened.Models("claude", true, "other")).Id);
        Assert.Empty(reopened.Models("claude", true, "stranger"));
        Assert.Null(reopened.OpenRemote("claude"));
        Assert.Null(reopened.OpenRemote("claude", "stranger"));
        Assert.Null(reopened.OpenRemote("codex", "other"));
        reopened.Save(new AgentGatewayPolicy("claude", true, ProviderProtocol.Anthropic, [], true));
        Assert.Empty(reopened.Models("claude"));
        Assert.Null(reopened.OpenRemote("claude", "other"));
    }

    [Fact]
    public async Task Gateway_defaults_respect_explicit_choices_and_never_widen_empty_routes()
    {
        await SaveAsync("one", "https://a.invalid/v1");
        var agent = Builtins.Get("claude");
        var profile = new AgentProfile { Model = "unrelated-model" };
        using var service = new AgentGatewayService(_providers, _gateway, _paths);
        using var resolver = new AgentBackendResolver(_providers, new ProviderMaterializer(_paths, _temp.Path),
            gateway: _gateway, agentGateway: service);
        service.Save(new AgentGatewayPolicy("claude", true, ProviderProtocol.Anthropic, ["one"]));
        var resolved = await resolver.ResolveAsync(agent, profile, cancellationToken: Ct);
        using var lease = resolved.Lease;
        Assert.Equal(AgentBackendRefs.PoolBackendRef, resolved.BackendRef);
        Assert.Equal("test-model", Assert.IsType<ManagedClientEnvironment>(resolved.Environment).DefaultModel);
        Assert.Equal("one", lease?.CurrentProviderId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => resolver.ResolveAsync(agent, profile,
            launch: new AgentLaunchOptions { Model = "unavailable" }, cancellationToken: Ct));
        Assert.Equal("test-model", AgentBackendResolver.GatewayModel(service.Models("claude"), "stale-default"));
        var native = await resolver.ResolveAsync(agent, profile, launch: new AgentLaunchOptions { BackendRef = "" }, cancellationToken: Ct);
        Assert.False(native.IsProvider);
        service.SetPreference("native");
        Assert.False((await resolver.ResolveAsync(agent, profile, cancellationToken: Ct)).IsProvider);
        service.SetPreference("local");
        await Assert.ThrowsAsync<InvalidOperationException>(() => resolver.ResolveAsync(Builtins.Get("codex"), profile, cancellationToken: Ct));
        service.Save(new AgentGatewayPolicy("claude", true, ProviderProtocol.Anthropic, []));
        Assert.Null(lease?.CurrentProviderId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => resolver.ResolveAsync(agent, profile, cancellationToken: Ct));
        profile.DefaultBackend = AgentBackendRefs.Provider("one");
        Assert.Equal(profile.DefaultBackend, resolver.ResolvePreferredBackendRef(agent, profile));
        Assert.True(AgentGatewayService.HasExplicitBackend(agent, profile));
    }

    [Fact]
    public async Task Gateway_only_retries_matching_models_in_order_and_revokes_removed_devices()
    {
        using var backup = Listen(out var backupUrl);
        using var primary = Listen(out var primaryUrl);
        await SaveAsync("backup", backupUrl);
        await SaveAsync("primary", primaryUrl);
        using var service = new AgentGatewayService(_providers, _gateway, _paths);
        var policy = new AgentGatewayPolicy("claude", true, ProviderProtocol.Anthropic, ["primary", "backup"], true, ["b"]);
        service.Save(policy);
        var endpoint = service.OpenRemote("claude", "b");
        Assert.NotNull(endpoint);
        using var lease = endpoint.Lease;
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.LocalToken);
        var url = endpoint.BaseUrl + "/v1/messages";
        using var invalid = new StringContent("""{"model":"primary/not-enabled"}""");
        using var rejected = await _client.PostAsync(url, invalid, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
        using var request = new StringContent("""{"model":"test-model"}""");
        var pending = _client.PostAsync(url, request, Ct);
        var first = await primary.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal("private-primary", first.Request.Headers["x-api-key"]);
        first.Response.StatusCode = 429;
        first.Response.Close();
        var next = await backup.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal("private-backup", next.Request.Headers["x-api-key"]);
        next.Response.StatusCode = 200;
        next.Response.Close();
        using var success = await pending;
        Assert.True(success.IsSuccessStatusCode);
        service.Save(policy with { AllowedDeviceIds = [] });
        using var revoked = await _client.GetAsync(endpoint.BaseUrl + "/v1/models", Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(500)]
    [InlineData(502)]
    public async Task Agent_gateway_does_not_replay_denied_or_ambiguous_requests(int status)
    {
        using var primary = Listen(out var url);
        await SaveAsync("primary", url);
        await SaveAsync("other", "http://127.0.0.1:1");
        using var service = new AgentGatewayService(_providers, _gateway, _paths);
        service.Save(new AgentGatewayPolicy("claude", true, ProviderProtocol.Anthropic, ["primary", "other"], true));
        var endpoint = service.OpenRemote("claude", "b");
        Assert.NotNull(endpoint);
        using var lease = endpoint.Lease;
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.LocalToken);
        using var body = new StringContent("""{"model":"test-model"}""");
        var pending = _client.PostAsync(endpoint.BaseUrl + "/v1/messages", body, Ct);
        var request = await primary.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(5), Ct);
        request.Response.StatusCode = status;
        request.Response.Headers["x-original"] = "primary";
        request.Response.Close();
        using var result = await pending;
        Assert.Equal(status, (int)result.StatusCode);
        Assert.Equal("primary", Assert.Single(result.Headers.GetValues("x-original")));
    }

    [Fact]
    public async Task Remote_gateway_lease_is_scoped_to_session_and_fails_closed_when_unavailable()
    {
        var agent = Builtins.Get("codex");
        var profile = new AgentProfile();
        using var service = new AgentGatewayService(_providers, _gateway, _paths);
        service.SetPreference("device-a");
        using var lifetime = new CancellationTokenSource();
        var endpoint = new AgentGatewayEndpoint("http://127.0.0.1:38111/v1", "session-token", ProviderProtocol.OpenAIResponses,
            [new ManagedModelSpec { Id = "test-model" }], lifetime);
        var remote = new TestRemoteGateway(endpoint);
        using var resolver = new AgentBackendResolver(_providers, new ProviderMaterializer(_paths, _temp.Path),
            gateway: _gateway, agentGateway: service, remoteGateway: () => remote);
        var result = await resolver.ResolveAsync(agent, profile, cancellationToken: Ct);
        Assert.Equal(AgentBackendRefs.Tunnel("device-a"), result.BackendRef);
        var environment = Assert.IsType<ManagedClientEnvironment>(result.Environment);
        Assert.Equal("test-model", environment.DefaultModel);
        var config = await File.ReadAllTextAsync(Path.Combine(environment["CODEX_HOME"], "config.toml"), Ct);
        Assert.Contains("supports_websockets = false", config);
        Assert.NotNull(result.Lease);
        result.Lease.Dispose();
        Assert.Throws<ObjectDisposedException>(() => lifetime.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => resolver.ResolveAsync(agent, profile,
            launch: new AgentLaunchOptions { GatewayDeviceId = "offline" }, cancellationToken: Ct));
    }

    private sealed class TestRemoteGateway(AgentGatewayEndpoint endpoint) : IRemoteAgentGateway
    {
        public Task<AgentGatewayEndpoint?> OpenAsync(string deviceId, string agentId, CancellationToken cancellationToken) =>
            Task.FromResult(deviceId == "device-a" && agentId == "codex" ? endpoint : null);
    }

    [Fact]
    public async Task Session_replaces_auth_preserves_prefix_and_streams_before_upstream_closes()
    {
        using var upstream = Listen(out var url);
        var record = await SaveAsync("a", url + "/prefix/v1");
        var launch = new AgentLaunchOptions { BackendRef = AgentBackendRefs.Provider(record.Id) };
        var agent = Builtins.Get("claude");
        var result = await _resolver.ResolveAsync(agent, new AgentProfile(), launch: launch, cancellationToken: Ct);
        using var route = result.Lease;
        var env = Assert.IsType<ManagedClientEnvironment>(result.Environment);
        Assert.DoesNotContain("private-a", env.Values);
        Assert.DoesNotContain("upstream-only", env.Values);
        var address = env["ANTHROPIC_BASE_URL"] + "/v1/messages?beta=true";
        _client.DefaultRequestHeaders.Add("x-api-key", env["ANTHROPIC_API_KEY"]);
        _client.DefaultRequestHeaders.Add("X-Provider", "caller-value");
        _client.DefaultRequestHeaders.Add("Cookie", "ignored");
        using var message = new HttpRequestMessage(HttpMethod.Post, address) { Content = new StringContent("{\"stream\":true}") };
        var pending = _client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, Ct);
        var context = await upstream.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal("/prefix/v1/messages?beta=true", context.Request.RawUrl);
        Assert.Equal("private-a", context.Request.Headers["x-api-key"]);
        Assert.Equal("upstream-only", context.Request.Headers["X-Provider"]);
        Assert.Null(context.Request.Headers["Cookie"]);
        using var reader = new StreamReader(context.Request.InputStream);
        Assert.Equal("{\"stream\":true}", await reader.ReadToEndAsync(Ct));
        using var response = context.Response;
        response.ContentType = "text/event-stream";
        response.SendChunked = true;
        await response.OutputStream.WriteAsync("data: first\n\n"u8.ToArray(), Ct);
        await response.OutputStream.FlushAsync(Ct);
        using var received = await pending.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.True(received.Headers.ConnectionClose);
        Assert.NotEqual("close", context.Request.Headers["Connection"]);
        using var stream = new StreamReader(await received.Content.ReadAsStreamAsync(Ct));
        Assert.Equal("data: first", await stream.ReadLineAsync(Ct));
        response.Close();
        _providers.SetEnabled(record.Id, false);
        using var blocked = await _client.PostAsync(address, null, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);
        route?.Dispose();
        using var revoked = await _client.PostAsync(address, null, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
    }

    [Fact]
    public async Task Takeover_keeps_one_credential_across_restart_and_switch_then_restores_only_owned_fields()
    {
        using var upstream = Listen(out var url);
        await SaveAsync("a", url + "/a");
        await SaveAsync("b", url + "/b");
        var file = Path.Combine(_temp.Path, ".claude", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file) ?? _temp.Path);
        await File.WriteAllTextAsync(file, """{"env":{"ANTHROPIC_API_KEY":"original-key"},"unrelated":1}""", Ct);
        Assert.Equal(TakeoverResult.Applied, await _takeovers.ApplyAsync("claude", "a", cancellationToken: Ct));
        var text = await File.ReadAllTextAsync(file, Ct);
        var env = JsonNode.Parse(text)?["env"];
        var token = (string?)env?["ANTHROPIC_AUTH_TOKEN"];
        Assert.NotNull(token);
        Assert.DoesNotContain("private-a", text, StringComparison.Ordinal);
        Assert.DoesNotContain("original-key", text, StringComparison.Ordinal);
        var state = await File.ReadAllBytesAsync(Path.Combine(_paths.DataDirectory, "provider-gateway", "takeovers.dat"), Ct);
        Assert.DoesNotContain(token, Encoding.UTF8.GetString(state), StringComparison.Ordinal);
        Assert.DoesNotContain("original-key", Encoding.UTF8.GetString(state), StringComparison.Ordinal);
        var address = (string?)env?["ANTHROPIC_BASE_URL"] + "/v1/messages";
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        await CheckAsync("a");
        _gateway.Dispose();
        using var restarted = new ProviderGateway(_providers);
        using var takeovers = CreateTakeovers(restarted);
        Assert.True(await takeovers.StartAsync(Ct));
        Assert.Equal(_gateway.Port, restarted.Port);
        await CheckAsync("a");
        Assert.Equal(TakeoverResult.Applied, await takeovers.ApplyAsync("claude", "b", cancellationToken: Ct));
        await CheckAsync("b");
        text = await File.ReadAllTextAsync(file, Ct);
        await File.WriteAllTextAsync(file, text.Replace("\"unrelated\":1", "\"unrelated\":2", StringComparison.Ordinal), Ct);
        Assert.Equal(TakeoverResult.Restored, await takeovers.RestoreAsync("claude", Ct));
        var restored = JsonNode.Parse(await File.ReadAllTextAsync(file, Ct));
        Assert.Equal(2, (int?)restored?["unrelated"]);
        Assert.Equal("original-key", (string?)restored?["env"]?["ANTHROPIC_API_KEY"]);
        Assert.Null(restored?["env"]?["ANTHROPIC_AUTH_TOKEN"]);
        using var revoked = await _client.PostAsync(address, null, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
        Assert.Equal("false", Assert.Single(revoked.Headers.GetValues("x-should-retry")));
        Assert.Contains("authentication_error", await revoked.Content.ReadAsStringAsync(Ct));

        async Task CheckAsync(string id)
        {
            var pending = _client.PostAsync(address, null, Ct);
            var context = await upstream.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(5), Ct);
            Assert.Equal("/" + id + "/v1/messages", context.Request.RawUrl);
            Assert.Equal("private-" + id, context.Request.Headers["x-api-key"]);
            Assert.Null(context.Request.Headers["Authorization"]);
            context.Response.StatusCode = 429;
            context.Response.Close();
            using var result = await pending;
            Assert.Equal(HttpStatusCode.TooManyRequests, result.StatusCode);
        }
    }

    [Theory]
    [InlineData("claude", ProviderProtocol.Anthropic, ".claude/settings.json")]
    [InlineData("opencode", ProviderProtocol.OpenAIChat, ".config/opencode/opencode.json")]
    [InlineData("codex", ProviderProtocol.OpenAIResponses, ".codex/config.toml")]
    [InlineData("gemini", ProviderProtocol.Gemini, ".gemini/.env")]
    [InlineData("kimi", ProviderProtocol.OpenAIChat, ".kimi-code/config.toml")]
    [InlineData("pi", ProviderProtocol.Anthropic, ".pi/agent/models.json")]
    [InlineData("rpi", ProviderProtocol.OpenAIChat, ".rpi/agent/models.json")]
    [InlineData("omp", ProviderProtocol.OpenAIChat, ".omp/agent/models.yml")]
    [InlineData("cline", ProviderProtocol.OpenAIChat, ".cline/data/settings/providers.json")]
    [InlineData("codebuddy", ProviderProtocol.OpenAIChat, ".codebuddy/models.json")]
    [InlineData("openclaw", ProviderProtocol.OpenAIChat, ".openclaw/openclaw.json")]
    [InlineData("deepseek-harness", ProviderProtocol.OpenAIChat, ".dsh/.env")]
    public async Task Native_adapters_round_trip_without_leaking_upstream_credentials(string agentId, ProviderProtocol protocol, string path)
    {
        var file = Path.Combine(_temp.Path, path);
        if (agentId == "deepseek-harness")
        {
            var profile = Directory.CreateDirectory(Path.Combine(_temp.Path, ".dsh/profiles/desktop"));
            await File.WriteAllTextAsync(Path.Combine(profile.FullName, "cordis.patch.yml"), "- id: other\n  config: {}\n", Ct);
        }
        await SaveAsync("a", "https://provider.invalid/v1", protocol);
        Assert.Equal(TakeoverResult.Applied, await _takeovers.ApplyAsync(agentId, "a", cancellationToken: Ct));
        Assert.Equal(TakeoverResult.Applied, await _takeovers.ApplyAsync(agentId, "a", cancellationToken: Ct));
        var content = await File.ReadAllTextAsync(file, Ct);
        Assert.Contains("oct-local-", content, StringComparison.Ordinal);
        Assert.DoesNotContain("private-a", content, StringComparison.Ordinal);
        Assert.DoesNotContain("provider.invalid", content, StringComparison.Ordinal);
        Assert.Equal(TakeoverResult.Restored, await _takeovers.RestoreAsync(agentId, Ct));
        Assert.False(_takeovers.HasTakeovers);
        Assert.False(File.Exists(file) && File.ReadAllText(file).Contains("oct-local-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Rpi_takeover_writes_thinking_levels_and_restores_its_native_agent_home()
    {
        var provider = await SaveAsync("a", "https://provider.invalid/v1", ProviderProtocol.OpenAIChat);
        provider.Models[0].ContextWindow = 655360;
        provider.Models[0].SupportedEfforts = ["low", "medium", "high"];
        await _providers.SaveAsync(provider, cancellationToken: Ct);
        var dir = Path.Combine(_temp.Path, ".rpi/agent");
        Directory.CreateDirectory(dir);
        var models = Path.Combine(dir, "models.json");
        const string original = """
            {"providers":{"17an":{"api":"openai-completions","baseUrl":"https://ai.17an.com/v1","models":[{"id":"old"}]}}}
            """;
        await File.WriteAllTextAsync(models, original, Ct);

        Assert.Equal(TakeoverResult.Applied, await _takeovers.ApplyAsync("rpi", "a", cancellationToken: Ct));

        var settings = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(dir, "settings.json"), Ct));
        Assert.Equal("octopus", (string?)settings?["defaultProvider"]);
        Assert.Equal("test-model", (string?)settings?["defaultModel"]);
        var octopus = JsonNode.Parse(await File.ReadAllTextAsync(models, Ct))?["providers"]?["octopus"];
        Assert.Equal("openai-completions", (string?)octopus?["api"]);
        Assert.Equal(_gateway.RootUrl + "/v1", (string?)octopus?["baseUrl"]);
        Assert.StartsWith("oct-local-", (string?)octopus?["apiKey"], StringComparison.Ordinal);
        Assert.DoesNotContain("private-a", await File.ReadAllTextAsync(models, Ct), StringComparison.Ordinal);
        var model = octopus?["models"]?[0];
        Assert.Equal("test-model", (string?)model?["id"]);
        Assert.Equal(655360, (int?)model?["contextWindow"]);
        Assert.True((bool?)model?["reasoning"]);
        var levels = Assert.IsType<JsonArray>(model?["supportedThinkingLevels"])
            .Select(v => v!.GetValue<string>()).ToArray();
        Assert.Equal(["off", "low", "medium", "high"], levels);

        Assert.Equal(TakeoverResult.Restored, await _takeovers.RestoreAsync("rpi", Ct));
        Assert.Equal(original, await File.ReadAllTextAsync(models, Ct));
        Assert.False(File.Exists(Path.Combine(dir, "settings.json")));
    }

    [Fact]
    public async Task Rpi_shared_host_sessions_share_one_gateway_token_until_last_session_closes()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "rpi Host areas are Unix-only.");
        await SaveAsync("a", "https://provider.invalid/v1", ProviderProtocol.OpenAIChat);
        var rpi = Builtins.Get("rpi");
        var profile = new AgentProfile { DefaultBackend = "provider:a" };

        var first = await _resolver.ResolveAsync(rpi, profile, cancellationToken: Ct);
        var second = await _resolver.ResolveAsync(rpi, profile, cancellationToken: Ct);
        Assert.NotNull(first.Lease);
        Assert.NotNull(second.Lease);
        Assert.Equal(first.Lease!.Token, second.Lease!.Token);

        // Disposing the second session must keep the shared token valid for the still-open first session.
        second.Lease.Dispose();
        second.Lease.Dispose();
        Assert.Equal("a", first.Lease.CurrentProviderId);

        // Once the last session closes, the shared token is revoked cleanly.
        first.Lease.Dispose();
        Assert.Null(first.Lease.CurrentProviderId);
    }

    [Fact]
    public async Task OpenCode_requires_both_context_and_output_limits_in_native_and_session_settings()
    {
        var provider = await SaveAsync("a", "https://provider.invalid/v1", ProviderProtocol.OpenAIChat);
        provider.Models[0].ContextWindow = 131072;
        provider.Models.Add(new ManagedModelSpec { Id = "title-model", Tier = ModelSlotTier.Fast });
        await _providers.SaveAsync(provider, cancellationToken: Ct);
        var backend = await _resolver.ResolveAsync(Builtins.Get("opencode"), new AgentProfile { DefaultBackend = "provider:a" }, cancellationToken: Ct);
        using var lease = backend.Lease;
        var overlay = Assert.IsType<ManagedClientEnvironment>(backend.Environment)[ProviderMaterializer.OpenCodeConfigContentEnv];
        Assert.Equal(TakeoverResult.Applied, await _takeovers.ApplyAsync("opencode", "a", cancellationToken: Ct));
        var file = Path.Combine(_temp.Path, ".config/opencode/opencode.json");
        foreach (var json in new[] { overlay, await File.ReadAllTextAsync(file, Ct) })
        {
            var config = JsonNode.Parse(json);
            Assert.Equal("octopus/test-model", (string?)config?["model"]);
            Assert.Equal("octopus/title-model", (string?)config?["small_model"]);
            var limit = config?["provider"]?["octopus"]?["models"]?["test-model"]?["limit"];
            Assert.Equal(131072, (int?)limit?["context"]);
            Assert.Equal(0, (int?)limit?["output"]);
        }
        Assert.Equal("https://opencode.ai/config.json", (string?)JsonNode.Parse(await File.ReadAllTextAsync(file, Ct))?["$schema"]);
        Assert.Equal(TakeoverResult.Restored, await _takeovers.RestoreAsync("opencode", Ct));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task OpenCode_routes_auxiliary_requests_via_the_gateway_and_restores_the_old_small_model()
    {
        await SaveAsync("a", "https://provider.invalid/v1", ProviderProtocol.OpenAIChat);
        var dir = Directory.CreateDirectory(Path.Combine(_temp.Path, ".config/opencode"));
        var file = Path.Combine(dir.FullName, "opencode.jsonc");
        const string original = """
            {
              // configured elsewhere
              "model": "previous/main",
              "small_model": "other/fast"
            }
            """;
        await File.WriteAllTextAsync(file, original, Ct);
        Assert.Equal(TakeoverResult.Applied, await _takeovers.ApplyAsync("opencode", "a", cancellationToken: Ct));
        Assert.Contains("\"small_model\": \"octopus/test-model\"", await File.ReadAllTextAsync(file, Ct), StringComparison.Ordinal);
        Assert.Equal(TakeoverResult.Restored, await _takeovers.RestoreAsync("opencode", Ct));
        Assert.Equal(original, await File.ReadAllTextAsync(file, Ct));
    }

    [Fact]
    public async Task OpenClaw_suspends_direct_fallbacks_until_the_original_model_is_restored()
    {
        await SaveAsync("a", "https://a.invalid", ProviderProtocol.OpenAIChat);
        await SaveAsync("b", "https://b.invalid", ProviderProtocol.OpenAIChat);
        var dir = Directory.CreateDirectory(Path.Combine(_temp.Path, ".openclaw"));
        var file = Path.Combine(dir.FullName, "openclaw.json");
        const string original = """{"agents":{"defaults":{"model":{"primary":"prior/main","fallbacks":[ "prior/a", "prior/b" ]}}}}""";
        await File.WriteAllTextAsync(file, original, Ct);
        foreach (var id in new[] { "a", "b" })
        {
            Assert.Equal(TakeoverResult.Applied, await _takeovers.ApplyAsync("openclaw", id, cancellationToken: Ct));
            var model = JsonNode.Parse(await File.ReadAllTextAsync(file, Ct))?["agents"]?["defaults"]?["model"];
            Assert.Equal("octopus/test-model", (string?)model?["primary"]);
            Assert.Empty(Assert.IsType<JsonArray>(model?["fallbacks"]));
        }
        Assert.Equal(TakeoverResult.Restored, await _takeovers.RestoreAsync("openclaw", Ct));
        Assert.Equal(original, await File.ReadAllTextAsync(file, Ct));
    }

    [Fact]
    public async Task CodeBuddy_replaces_the_existing_model_by_id_and_restores_its_original_entry()
    {
        await SaveAsync("a", "https://a.invalid", ProviderProtocol.OpenAIChat);
        var dir = Directory.CreateDirectory(Path.Combine(_temp.Path, ".codebuddy"));
        var file = Path.Combine(dir.FullName, "models.json");
        const string original = """
            {"models":[
                { "name": "Original", "id": "test-model", "apiKey": "prior", "url": "https://prior.invalid" },
                { "name": "Other", "id": "keep" }
            ]}
            """;
        await File.WriteAllTextAsync(file, original, Ct);
        Assert.Equal(TakeoverResult.Applied, await _takeovers.ApplyAsync("codebuddy", "a", cancellationToken: Ct));
        var models = Assert.IsType<JsonArray>(JsonNode.Parse(await File.ReadAllTextAsync(file, Ct))?["models"]);
        Assert.Equal(2, models.Count);
        Assert.Equal(_gateway.RootUrl + "/v1/chat/completions", (string?)models[0]?["url"]);
        Assert.Equal("keep", (string?)models[1]?["id"]);
        Assert.Equal(TakeoverResult.Restored, await _takeovers.RestoreAsync("codebuddy", Ct));
        Assert.Equal(original, await File.ReadAllTextAsync(file, Ct));
    }

    [Fact]
    public async Task Cline_accepts_a_valid_timestamp_and_can_switch_after_the_cli_refreshes_it()
    {
        await SaveAsync("a", "https://a.invalid", ProviderProtocol.OpenAIChat);
        await SaveAsync("b", "https://b.invalid", ProviderProtocol.OpenAIChat);
        var dir = Directory.CreateDirectory(Path.Combine(_temp.Path, ".cline/data/settings"));
        var file = Path.Combine(dir.FullName, "providers.json");
        const string saved = """
            {"version":1,"modes":{},"lastUsedProvider":"openai-compatible","providers":{"openai-compatible":{
              "settings":{"provider":"openai-compatible","apiKey":"original","model":"old"},
              "updatedAt":"2026-01-01T00:00:00.000Z","tokenSource":"manual"}}}
            """;
        await File.WriteAllTextAsync(file, saved, Ct);
        foreach (var id in new[] { "a", "b" })
        {
            Assert.Equal(TakeoverResult.Applied, await _takeovers.ApplyAsync("cline", id, cancellationToken: Ct));
            var root = Assert.IsType<JsonObject>(JsonNode.Parse(await File.ReadAllTextAsync(file, Ct)));
            var entry = Assert.IsType<JsonObject>(root["providers"]?["openai-compatible"]);
            Assert.EndsWith("Z", (string?)entry["updatedAt"], StringComparison.Ordinal);
            Assert.True(entry["updatedAt"]?.GetValue<DateTimeOffset>() > DateTimeOffset.UnixEpoch);
            // Cline rewrites the entry on every launch, including its timestamp and property order.
            root["providers"]?["openai-compatible"] = new JsonObject
            {
                ["settings"] = entry["settings"]?.DeepClone(),
                ["updatedAt"] = "2026-10-11T10:29:02.123Z",
                ["tokenSource"] = "manual",
            };
            await File.WriteAllTextAsync(file, root.ToJsonString(), Ct);
        }
        Assert.Equal(TakeoverResult.Restored, await _takeovers.RestoreAsync("cline", Ct));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(saved), JsonNode.Parse(await File.ReadAllTextAsync(file, Ct))));
    }

    [Fact]
    public async Task Omp_removes_its_empty_yaml_files_but_preserves_settings_added_after_takeover()
    {
        await SaveAsync("a", "https://a.invalid", ProviderProtocol.OpenAIChat);
        var dir = Path.Combine(_temp.Path, ".omp/agent");
        var settings = Path.Combine(dir, "config.yml");
        var models = Path.Combine(dir, "models.yml");
        Assert.Equal(TakeoverResult.Applied, await _takeovers.ApplyAsync("omp", "a", cancellationToken: Ct));
        await File.AppendAllTextAsync(settings, "theme: dark\n", Ct);
        Assert.Equal(TakeoverResult.Restored, await _takeovers.RestoreAsync("omp", Ct));
        Assert.False(File.Exists(models));
        Assert.Equal("theme: dark\n", await File.ReadAllTextAsync(settings, Ct));
    }

    [Fact]
    public async Task DeepSeek_configures_headless_and_acp_without_requiring_a_desktop_profile()
    {
        await SaveAsync("a", "https://a.invalid", ProviderProtocol.OpenAIChat);
        var home = Directory.CreateDirectory(Path.Combine(_temp.Path, ".dsh"));
        var file = Path.Combine(home.FullName, "cordis.patch.yml");
        var acp = Path.Combine(home.FullName, "profiles/acp/cordis.patch.yml");
        const string previous = """
            # current selection
            - id: agent-default-model
              config:
                provider: prior
                model: old
                reasoningEffort: high
            """;
        await File.WriteAllTextAsync(file, previous, Ct);
        Assert.Equal(TakeoverResult.Applied, await _takeovers.ApplyAsync("deepseek-harness", "a", cancellationToken: Ct));
        var patch = await File.ReadAllTextAsync(file, Ct);
        Assert.Contains("OCTOPUS_GATEWAY_API_KEY", patch, StringComparison.Ordinal);
        Assert.DoesNotContain("reasoningEffort", patch, StringComparison.Ordinal);
        Assert.Contains("test-model", await File.ReadAllTextAsync(acp, Ct), StringComparison.Ordinal);
        Assert.Equal(TakeoverResult.Restored, await _takeovers.RestoreAsync("deepseek-harness", Ct));
        Assert.Equal(previous, await File.ReadAllTextAsync(file, Ct));
        Assert.False(File.Exists(acp));
    }

    [Fact]
    public async Task Global_binding_beats_profile_but_not_project_or_explicit_session_and_drift_is_preserved()
    {
        foreach (var id in new[] { "profile", "global", "project", "session" }) await SaveAsync(id, "https://provider.invalid");
        var agent = Builtins.Get("claude");
        var profile = new AgentProfile { DefaultBackend = "provider:profile" };
        var project = new Project { AgentBackends = { ["claude"] = "provider:project" } };
        Assert.Equal(TakeoverResult.Applied, await _takeovers.ApplyAsync("claude", "global", cancellationToken: Ct));
        Assert.Equal("provider:global", _resolver.ResolvePreferredBackendRef(agent, profile));
        Assert.Equal("provider:project", _resolver.ResolvePreferredBackendRef(agent, profile, project));
        var result = await _resolver.ResolveAsync(agent, profile, project, new AgentLaunchOptions { BackendRef = "provider:session" }, Ct);
        using var lease = result.Lease;
        Assert.Equal("provider:session", result.BackendRef);
        var file = Path.Combine(_temp.Path, ".claude/settings.json");
        var content = await File.ReadAllTextAsync(file, Ct);
        await File.WriteAllTextAsync(file, content.Replace("test-model", "user-model", StringComparison.Ordinal), Ct);
        Assert.Equal(TakeoverResult.Conflict, await _takeovers.ApplyAsync("claude", "profile", cancellationToken: Ct));
        Assert.Equal(TakeoverResult.RestoredWithConflicts, await _takeovers.RestoreAsync("claude", Ct));
        Assert.Contains("user-model", await File.ReadAllTextAsync(file, Ct), StringComparison.Ordinal);
        Assert.Equal("provider:profile", _resolver.ResolvePreferredBackendRef(agent, profile));
    }

    [Fact]
    public async Task Claude_restores_existing_api_key_in_place_after_switching_providers()
    {
        await SaveAsync("a", "https://a.invalid");
        await SaveAsync("b", "https://b.invalid");
        var dir = Directory.CreateDirectory(Path.Combine(_temp.Path, ".claude"));
        var file = Path.Combine(dir.FullName, "settings.json");
        const string original = """{"env":{"ANTHROPIC_API_KEY":"original-key","OTHER":"keep"},"model":"sonnet"}""";
        await File.WriteAllTextAsync(file, original, Ct);
        foreach (var id in new[] { "a", "b" })
        {
            Assert.Equal(TakeoverResult.Applied, await _takeovers.ApplyAsync("claude", id, cancellationToken: Ct));
            var env = JsonNode.Parse(await File.ReadAllTextAsync(file, Ct))?["env"];
            Assert.True(string.IsNullOrEmpty((string?)env?["ANTHROPIC_API_KEY"]));
            Assert.StartsWith("oct-local-", (string?)env?["ANTHROPIC_AUTH_TOKEN"], StringComparison.Ordinal);
        }
        Assert.Equal(TakeoverResult.Restored, await _takeovers.RestoreAsync("claude", Ct));
        Assert.Equal(original, await File.ReadAllTextAsync(file, Ct));
    }

    [Fact]
    public async Task Changed_endpoint_keeps_the_encrypted_credential_until_a_safe_restore_can_be_retried()
    {
        await SaveAsync("a", "https://provider.invalid");
        var dir = Directory.CreateDirectory(Path.Combine(_temp.Path, ".claude"));
        var file = Path.Combine(dir.FullName, "settings.json");
        await File.WriteAllTextAsync(file, """{"env":{"ANTHROPIC_API_KEY":"original-key"}}""", Ct);
        Assert.Equal(TakeoverResult.Applied, await _takeovers.ApplyAsync("claude", "a", cancellationToken: Ct));
        var config = Assert.IsType<JsonObject>(JsonNode.Parse(await File.ReadAllTextAsync(file, Ct)));
        var env = Assert.IsType<JsonObject>(config["env"]);
        env["ANTHROPIC_BASE_URL"] = "https://unrelated.invalid";
        var edited = config.ToJsonString();
        await File.WriteAllTextAsync(file, edited, Ct);

        Assert.Equal(TakeoverResult.EndpointConflict, await _takeovers.RestoreAsync("claude", Ct));
        Assert.Equal(TakeoverResult.EndpointConflict, await _takeovers.RestoreAllAsync(Ct));
        Assert.True(_takeovers.HasTakeovers);
        Assert.Equal(edited, await File.ReadAllTextAsync(file, Ct));
        _gateway.Dispose();
        Assert.False(await AgentTakeoverService.RestoreOfflineAsync(_paths, _secrets, Ct));
        Assert.Equal(edited, await File.ReadAllTextAsync(file, Ct));

        Assert.True(env.Remove("ANTHROPIC_BASE_URL"));
        await File.WriteAllTextAsync(file, config.ToJsonString(), Ct);
        Assert.True(await AgentTakeoverService.RestoreOfflineAsync(_paths, _secrets, Ct));
        var restored = JsonNode.Parse(await File.ReadAllTextAsync(file, Ct));
        Assert.Equal("original-key", (string?)restored?["env"]?["ANTHROPIC_API_KEY"]);
        Assert.Null(restored?["env"]?["ANTHROPIC_AUTH_TOKEN"]);
    }

    [Fact]
    public async Task Explicit_unusable_route_never_falls_through_to_another_account()
    {
        var profile = new AgentProfile();
        var launch = new AgentLaunchOptions { BackendRef = "provider:missing" };
        await Assert.ThrowsAsync<InvalidOperationException>(() => _resolver.ResolveAsync(Builtins.Get("codex"), profile, launch: launch, cancellationToken: Ct));
        await SaveAsync("chat", "https://provider.invalid/v1", ProviderProtocol.OpenAIChat);
        Assert.Equal(TakeoverResult.Unsupported, await _takeovers.ApplyAsync("codex", "chat", cancellationToken: Ct));
        Assert.False(Directory.Exists(Path.Combine(_temp.Path, ".codex")));
    }

    [Fact]
    public async Task Occupied_port_blocks_start_but_does_not_prevent_offline_recovery()
    {
        var file = Path.Combine(_temp.Path, ".codex/config.toml");
        Directory.CreateDirectory(Path.GetDirectoryName(file) ?? _temp.Path);
        await File.WriteAllTextAsync(file, "# keep\nmodel_provider = 'work'\n[mcp_servers.local]\ncommand = 'tool'\n", Ct);
        await SaveAsync("a", "https://provider.invalid/v1", ProviderProtocol.OpenAIResponses);
        Assert.Equal(TakeoverResult.Applied, await _takeovers.ApplyAsync("codex", "a", cancellationToken: Ct));
        _gateway.Dispose();
        using var occupied = new TcpListener(IPAddress.Loopback, _gateway.Port);
        occupied.Start();
        using var other = new ProviderGateway(_providers);
        using var takeover = CreateTakeovers(other);
        Assert.False(await takeover.StartAsync(Ct));
        Assert.True(takeover.Unavailable);
        Assert.True(await AgentTakeoverService.RestoreOfflineAsync(_paths, _secrets, Ct));
        var content = await File.ReadAllTextAsync(file, Ct);
        Assert.Contains("# keep", content, StringComparison.Ordinal);
        Assert.Contains("command = 'tool'", content, StringComparison.Ordinal);
        Assert.Contains("model_provider = 'work'", content, StringComparison.Ordinal);
        Assert.DoesNotContain("octopus", content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Gemini_uses_the_cli_home_and_prevents_project_dotenv_shadowing_without_changing_trust()
    {
        await SaveAsync("a", "https://provider.invalid", ProviderProtocol.Gemini);
        var home = Path.Combine(_temp.Path, "custom");
        var dir = Directory.CreateDirectory(Path.Combine(home, ".gemini"));
        var file = Path.Combine(dir.FullName, "settings.json");
        const string original = """{"advanced":{"ignoreLocalEnv":false},"security":{"auth":{"selectedType":"oauth-personal"}}}""";
        await File.WriteAllTextAsync(file, original, Ct);
        using var service = new AgentTakeoverService(_providers, _gateway, _paths, _secrets, new GeminiEnvironment(home), _temp.Path);
        Assert.Equal(TakeoverResult.Applied, await service.ApplyAsync("gemini", "a", cancellationToken: Ct));
        Assert.False(Directory.Exists(Path.Combine(_temp.Path, ".gemini")));
        Assert.True(File.Exists(Path.Combine(dir.FullName, ".env")));
        var config = JsonNode.Parse(await File.ReadAllTextAsync(file, Ct));
        Assert.Equal("gemini-api-key", (string?)config?["security"]?["auth"]?["selectedType"]);
        Assert.True((bool?)config?["advanced"]?["ignoreLocalEnv"]);
        Assert.Null(config?["security"]?["folderTrust"]);
        Assert.False(File.Exists(Path.Combine(dir.FullName, "trustedFolders.json")));
        Assert.Equal(TakeoverResult.Restored, await service.RestoreAsync("gemini", Ct));
        Assert.Equal(original, await File.ReadAllTextAsync(file, Ct));
        Assert.False(File.Exists(Path.Combine(dir.FullName, ".env")));
    }

    private sealed class GeminiEnvironment(string home) : ILoginEnvironment
    {
        public Task<IReadOnlyDictionary<string, string>> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string> { ["GEMINI_CLI_HOME"] = home });
    }

    [Fact]
    public async Task Gemini_session_uses_its_own_auth_method_before_during_and_after_takeover_without_granting_trust()
    {
        var home = Directory.CreateDirectory(Path.Combine(_temp.Path, ".gemini")).FullName;
        var original = Path.Combine(home, "settings.json");
        var trust = Path.Combine(home, "trustedFolders.json");
        const string native = """{"security":{"auth":{"selectedType":"oauth-personal"}}}""";
        await File.WriteAllTextAsync(original, native, Ct);
        await File.WriteAllTextAsync(trust, "{}", Ct);
        await SaveAsync("native", "https://provider.invalid", ProviderProtocol.Gemini);
        await SaveAsync("explicit", "https://example.invalid", ProviderProtocol.GeminiOfficialKey);
        var agent = Builtins.Get("gemini");
        var launch = new AgentLaunchOptions { BackendRef = "provider:explicit" };
        var result = await _resolver.ResolveAsync(agent, new AgentProfile(), launch: launch, cancellationToken: Ct);
        using var lease = result.Lease;
        var env = Assert.IsType<ManagedClientEnvironment>(result.Environment);
        Assert.Equal(trust, env["GEMINI_CLI_TRUSTED_FOLDERS_PATH"]);
        Assert.DoesNotContain("GEMINI_CLI_TRUST_WORKSPACE", env.Keys);
        var settings = Path.Combine(env["GEMINI_CLI_HOME"], ".gemini", "settings.json");
        var initial = await File.ReadAllTextAsync(settings, Ct);
        Assert.Equal("gemini-api-key", (string?)JsonNode.Parse(initial)?["security"]?["auth"]?["selectedType"]);
        Assert.DoesNotContain("oct-local-", initial);
        Assert.Equal(native, await File.ReadAllTextAsync(original, Ct));
        Assert.Equal(TakeoverResult.Applied, await _takeovers.ApplyAsync(agent.Id, "native", cancellationToken: Ct));
        Assert.Equal(TakeoverResult.Restored, await _takeovers.RestoreAsync(agent.Id, Ct));
        Assert.Equal("explicit", lease?.CurrentProviderId);
        Assert.Equal(initial, await File.ReadAllTextAsync(settings, Ct));
        Assert.Equal("oauth-personal", (string?)JsonNode.Parse(await File.ReadAllTextAsync(original, Ct))?["security"]?["auth"]?["selectedType"]);
        Assert.Equal("{}", await File.ReadAllTextAsync(trust, Ct));
    }

    [Fact]
    public async Task Gemini_restores_empty_env_values_and_rejects_ambiguous_duplicate_overrides()
    {
        await SaveAsync("a", "https://provider.invalid", ProviderProtocol.Gemini);
        var dir = Directory.CreateDirectory(Path.Combine(_temp.Path, ".gemini"));
        var file = Path.Combine(dir.FullName, ".env");
        const string original = "# client settings\r\nGEMINI_API_KEY=\r\nOTHER=true\r\n";
        const string duplicate = original + "export GEMINI_API_KEY=other\r\n";
        await File.WriteAllTextAsync(file, duplicate, Ct);
        Assert.Equal(TakeoverResult.Unavailable, await _takeovers.ApplyAsync("gemini", "a", cancellationToken: Ct));
        Assert.Equal(duplicate, await File.ReadAllTextAsync(file, Ct));
        Assert.False(_takeovers.HasTakeovers);

        await File.WriteAllTextAsync(file, original, Ct);
        Assert.Equal(TakeoverResult.Applied, await _takeovers.ApplyAsync("gemini", "a", cancellationToken: Ct));
        Assert.Equal(TakeoverResult.Restored, await _takeovers.RestoreAsync("gemini", Ct));
        Assert.Equal(original, await File.ReadAllTextAsync(file, Ct));
    }

    [Fact]
    public async Task Invalid_second_file_does_not_change_the_first_or_register_a_binding()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_temp.Path, ".gemini")).FullName;
        var file = Path.Combine(dir, ".env");
        await File.WriteAllTextAsync(file, "GEMINI_API_KEY=unchanged\n", Ct);
        await File.WriteAllTextAsync(Path.Combine(dir, "settings.json"), "{broken", Ct);
        await SaveAsync("a", "https://provider.invalid", ProviderProtocol.Gemini);
        Assert.Equal(TakeoverResult.Unavailable, await _takeovers.ApplyAsync("gemini", "a", cancellationToken: Ct));
        Assert.Equal("GEMINI_API_KEY=unchanged\n", await File.ReadAllTextAsync(file, Ct));
        Assert.False(_takeovers.HasTakeovers);
    }

    [Fact]
    public async Task Takeover_only_client_follows_native_settings_without_an_artificial_session_overlay()
    {
        await SaveAsync("a", "https://provider.invalid/v1", ProviderProtocol.OpenAIChat);
        var client = Builtins.Get("cline");
        Assert.False(client.SupportsManagedProviders);
        Assert.Equal(TakeoverResult.Applied, await _takeovers.ApplyAsync("cline", "a", cancellationToken: Ct));
        var result = await _resolver.ResolveAsync(client, new AgentProfile(), cancellationToken: Ct);
        Assert.True(result.IsProvider);
        Assert.Equal("provider:a", result.BackendRef);
        Assert.True(result.RequiresTerminal);
        Assert.Null(result.Lease);
        Assert.Null(result.Environment);
        Assert.Equal(TakeoverResult.Restored, await _takeovers.RestoreAllAsync(Ct));
    }

    [Fact]
    public async Task Gateway_uses_current_key_and_does_not_forward_Gemini_client_key_or_follow_redirects()
    {
        using var upstream = Listen(out var url);
        var record = await SaveAsync("gemini", url + "/v1beta", ProviderProtocol.Gemini);
        using var lease = _gateway.Open(record);
        var path = _gateway.RootUrl + "/v1beta/models/test:streamGenerateContent?key=" + lease.Token + "&alt=sse";
        await _providers.SaveAsync(record, "rotated", Ct);
        var pending = _client.PostAsync(path, null, Ct);
        var context = await upstream.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal("/v1beta/models/test:streamGenerateContent?alt=sse", context.Request.RawUrl);
        Assert.Equal("rotated", context.Request.Headers["x-goog-api-key"]);
        context.Response.Redirect(url + "/never");
        context.Response.Close();
        using var received = await pending;
        Assert.Equal(HttpStatusCode.Found, received.StatusCode);
        Assert.Null(received.Headers.Location);
        _client.DefaultRequestHeaders.Add("x-goog-api-key", lease.Token);
        using var wrongApi = await _client.PostAsync(_gateway.RootUrl + "/v1/responses", null, Ct);
        Assert.Equal(HttpStatusCode.NotFound, wrongApi.StatusCode);
    }

    [Fact]
    public async Task A_Claude_session_started_before_takeover_never_watches_the_native_credential_file()
    {
        var provider = await SaveAsync("explicit", "https://example.invalid");
        provider.IsolateConfigDir = false;
        await _providers.SaveAsync(provider, cancellationToken: Ct);
        var launch = new AgentLaunchOptions { BackendRef = "provider:explicit" };
        var result = await _resolver.ResolveAsync(Builtins.Get("claude"), new AgentProfile(), launch: launch, cancellationToken: Ct);
        using var lease = result.Lease;
        var env = Assert.IsType<ManagedClientEnvironment>(result.Environment);
        Assert.StartsWith(_paths.DataDirectory, env["CLAUDE_CONFIG_DIR"], StringComparison.Ordinal);
        await SaveAsync("native", "https://provider.invalid");
        Assert.Equal(TakeoverResult.Applied, await _takeovers.ApplyAsync("claude", "native", cancellationToken: Ct));
        Assert.False(File.Exists(Path.Combine(env["CLAUDE_CONFIG_DIR"], "settings.json")));
        Assert.Equal(TakeoverResult.Restored, await _takeovers.RestoreAsync("claude", Ct));
        Assert.Equal("explicit", lease?.CurrentProviderId);
        Assert.False(_providers.Find("explicit")?.IsolateConfigDir);
    }

    [Theory]
    [InlineData("codebuddy")]
    [InlineData("openclaw")]
    [InlineData("cline")]
    public async Task Takeover_only_clients_reject_conflicting_session_choices_without_rebinding(string id)
    {
        await SaveAsync("native", "https://provider.invalid/v1", ProviderProtocol.OpenAIChat);
        await SaveAsync("other", "https://other.invalid/v1", ProviderProtocol.OpenAIChat);
        var agent = Builtins.Get(id);
        Assert.Equal(TakeoverResult.Applied, await _takeovers.ApplyAsync(id, "native", cancellationToken: Ct));
        var launch = new AgentLaunchOptions { BackendRef = "provider:other" };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _resolver.ResolveAsync(agent, new AgentProfile(), launch: launch, cancellationToken: Ct));
        var result = await _resolver.ResolveAsync(agent, new AgentProfile(), cancellationToken: Ct);
        Assert.True(result.FollowsTakeover);
        Assert.Equal("provider:native", result.BackendRef);
        Assert.Null(result.Lease);
        Assert.Equal(TakeoverResult.Restored, await _takeovers.RestoreAsync(id, Ct));
    }

    [Fact]
    public async Task Switching_and_restoring_only_affects_followers_of_that_agent_not_explicit_project_or_other_agent_sessions()
    {
        using var upstream = Listen(out var url);
        foreach (var id in new[] { "a", "b", "c" }) await SaveAsync(id, url + "/" + id);
        var agent = Builtins.Get("claude");
        var profile = new AgentProfile { DefaultBackend = "provider:c" };
        var project = new Project { AgentBackends = { [agent.Id] = "provider:a" } };
        Assert.Equal(TakeoverResult.Applied, await _takeovers.ApplyAsync(agent.Id, "a", cancellationToken: Ct));
        Assert.Equal(TakeoverResult.Applied, await _takeovers.ApplyAsync("pi", "a", cancellationToken: Ct));
        var path = Path.Combine(_temp.Path, ".claude/settings.json");
        var native = (string?)JsonNode.Parse(await File.ReadAllTextAsync(path, Ct))?["env"]?["ANTHROPIC_AUTH_TOKEN"];
        Assert.NotNull(native);
        var launches = await Task.WhenAll(Enumerable.Range(0, 12).Select(index => Task.Run(() =>
            _resolver.ResolveAsync(index == 11 ? Builtins.Get("pi") : agent, profile, index == 10 ? project : null,
                new AgentLaunchOptions { BackendRef = index switch { 8 => "provider:a", 9 => "provider:c", _ => null } }, Ct), Ct)));
        var tokens = launches.Select(launch => Assert.IsType<ProviderSessionLease>(launch.Lease).Token).ToArray();
        Assert.Equal(tokens.Length + 1, tokens.Append(native).Distinct(StringComparer.Ordinal).Count());
        var inFlight = PostAsync(tokens[0]);
        var original = await upstream.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal("/a/v1/messages", original.Request.RawUrl);
        launches[1].Lease?.Dispose();
        // Pinning a follower to its current provider must detach it even though the provider id didn't change.
        Assert.True(launches[2].Lease?.TrySwitchTo(Assert.IsType<ProviderSessionLease>(launches[8].Lease),
            new Dictionary<string, string> { ["KEY"] = tokens[2] }, new Dictionary<string, string> { ["KEY"] = tokens[8] }));
        Assert.Equal(TakeoverResult.Applied, await _takeovers.ApplyAsync(agent.Id, "b", cancellationToken: Ct));
        original.Response.Close();
        Assert.Equal(HttpStatusCode.OK, await inFlight);
        Assert.Equal(HttpStatusCode.Unauthorized, await PostAsync(tokens[1]));
        await CheckAsync([(native, "b"), (tokens[0], "b"), (tokens[2], "a"), (tokens[8], "a"), (tokens[9], "c"),
            (tokens[10], "a"), (tokens[11], "a"), .. tokens[3..8].Select(token => (token, "b"))]);
        Assert.Equal(TakeoverResult.Restored, await _takeovers.RestoreAsync(agent.Id, Ct));
        Assert.Equal("provider:c", _resolver.ResolvePreferredBackendRef(agent, profile));
        Assert.Equal(TakeoverResult.Applied, await _takeovers.ApplyAsync(agent.Id, "a", cancellationToken: Ct));
        Assert.All(await Task.WhenAll(tokens[..8].Except([tokens[2]]).Append(native).Select(PostAsync)),
            status => Assert.Equal(HttpStatusCode.Unauthorized, status));
        await CheckAsync([(tokens[2], "a"), (tokens[8], "a"), (tokens[9], "c"), (tokens[10], "a"), (tokens[11], "a")]);
        foreach (var launch in launches) launch.Lease?.Dispose();

        async Task<HttpStatusCode> PostAsync(string token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _gateway.RootUrl + "/v1/messages");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await _client.SendAsync(request, Ct);
            return response.StatusCode;
        }

        async Task CheckAsync((string Token, string Provider)[] expected)
        {
            var requests = expected.Select(pair => PostAsync(pair.Token)).ToArray();
            foreach (var _ in expected)
            {
                var context = await upstream.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(5), Ct);
                var id = context.Request.RawUrl?.Split('/')[1];
                Assert.Equal("private-" + id, context.Request.Headers["x-api-key"]);
                context.Response.StatusCode = Code(id);
                context.Response.Close();
            }
            Assert.Equal(expected.Select(pair => Code(pair.Provider)), (await Task.WhenAll(requests)).Select(status => (int)status));
            static int Code(string? id) => id switch { "a" => 200, "b" => 201, "c" => 202, _ => 400 };
        }
    }

    [Fact]
    public async Task Switching_protocol_retires_the_native_token_and_followers_without_disabling_explicit_sessions()
    {
        await SaveAsync("a", "https://provider.invalid/v1", ProviderProtocol.OpenAIChat);
        await SaveAsync("b", "https://provider.invalid", ProviderProtocol.Anthropic);
        var agent = Builtins.Get("opencode");
        Assert.Equal(TakeoverResult.Applied, await _takeovers.ApplyAsync(agent.Id, "a", cancellationToken: Ct));
        var oldToken = _takeovers.FindEntry(agent.Id)?.Token;
        Assert.NotNull(oldToken);
        using var follower = (await _resolver.ResolveAsync(agent, new AgentProfile(), cancellationToken: Ct)).Lease;
        Assert.NotNull(follower);
        var launch = new AgentLaunchOptions { BackendRef = "provider:a" };
        using var pinned = (await _resolver.ResolveAsync(agent, new AgentProfile(), launch: launch, cancellationToken: Ct)).Lease;
        Assert.NotNull(pinned);
        Assert.Equal(TakeoverResult.Applied, await _takeovers.ApplyAsync(agent.Id, "b", cancellationToken: Ct));
        Assert.Null(_gateway.CurrentProviderId(ProviderGateway.Fingerprint(oldToken)));
        Assert.Equal(TakeoverResult.Applied, await _takeovers.ApplyAsync(agent.Id, "a", cancellationToken: Ct));
        Assert.Null(follower.CurrentProviderId);
        Assert.Equal("a", pinned.CurrentProviderId);
    }

    [Theory]
    [InlineData("codex", ProviderProtocol.OpenAIResponses, "CODEX_HOME", "config.toml")]
    [InlineData("kimi", ProviderProtocol.OpenAIChat, "KIMI_CODE_HOME", "config.toml")]
    [InlineData("deepseek-harness", ProviderProtocol.OpenAIChat, "DSH_HOME", "cordis.patch.yml")]
    public async Task Parallel_model_overlays_do_not_overwrite_the_default_or_native_config(
        string id, ProviderProtocol protocol, string variable, string file)
    {
        await SaveAsync("a", "https://provider.invalid/v1", protocol);
        var agent = Builtins.Get(id);
        Assert.Equal(TakeoverResult.Applied, await _takeovers.ApplyAsync(id, "a", cancellationToken: Ct));
        var launches = await Task.WhenAll(Enumerable.Range(0, 10).Select(index => Task.Run(() =>
            _resolver.ResolveAsync(agent, new AgentProfile(), launch: index % 2 == 0 ? null : new AgentLaunchOptions
            {
                BackendRef = "provider:a",
                Model = "other-model",
            }, cancellationToken: Ct), Ct)));
        Assert.Equal(TakeoverResult.Restored, await _takeovers.RestoreAsync(id, Ct));
        var dirs = launches.Select(launch => launch.Environment?[variable]).ToArray();
        Assert.NotEqual(dirs[0], dirs[1]);
        for (var index = 0; index < launches.Length; index++)
        {
            using var lease = launches[index].Lease;
            Assert.Equal(dirs[index % 2], dirs[index]);
            var text = await File.ReadAllTextAsync(Path.Combine(Assert.IsType<string>(dirs[index]), file), Ct);
            var model = index % 2 == 0 ? "test-model" : "other-model";
            Assert.Contains((id switch { "kimi" => "default_model = ", "codex" => "model = ", _ => "model: " }) + $"\"{model}\"", text);
            if (id == "kimi") Assert.Contains("max_context_size = 131072", text);
            Assert.DoesNotContain("oct-local-", text);
        }
    }

    [Fact]
    public async Task Two_launches_are_isolated_and_a_compatible_route_can_change_without_replacing_the_client_token()
    {
        using var upstream = Listen(out var url);
        using var first = _gateway.Open(await SaveAsync("a", url + "/first"));
        using var second = _gateway.Open(await SaveAsync("b", url + "/second"));
        var a = new Dictionary<string, string> { ["KEY"] = first.Token };
        var b = new Dictionary<string, string> { ["KEY"] = second.Token };
        Assert.NotEqual(first.Token, second.Token);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", first.Token);
        var pending = _client.PostAsync(_gateway.RootUrl + "/v1/messages", null, Ct);
        var original = await upstream.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal("/first/v1/messages", original.Request.RawUrl);
        Assert.True(first.TrySwitchTo(second, a, b));
        second.Dispose();
        var next = _client.PostAsync(_gateway.RootUrl + "/v1/messages", null, Ct);
        var switched = await upstream.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal("/second/v1/messages", switched.Request.RawUrl);
        original.Response.Close();
        switched.Response.Close();
        using var previous = await pending;
        using var after = await next;
        Assert.True(previous.IsSuccessStatusCode && after.IsSuccessStatusCode);
    }

    [Fact]
    public async Task An_open_Responses_socket_reconnects_on_switch_without_terminating_an_explicit_socket()
    {
        using var upstream = Listen(out var url);
        var provider = await SaveAsync("a", url + "/a/v1", ProviderProtocol.OpenAIResponses);
        await SaveAsync("b", url + "/b/v1", ProviderProtocol.OpenAIResponses);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        Assert.Equal(TakeoverResult.Applied, await _takeovers.ApplyAsync("codex", "a", cancellationToken: ct));
        using var follower = (await _resolver.ResolveAsync(Builtins.Get("codex"), new AgentProfile(), cancellationToken: ct)).Lease;
        Assert.NotNull(follower);
        using var pinned = _gateway.Open(provider);
        using var first = new ClientWebSocket();
        using var second = new ClientWebSocket();
        using var followingServer = await ConnectAsync(first, follower, "a");
        using var pinnedServer = await ConnectAsync(second, pinned, "a");
        var bytes = new Memory<byte>(new byte[32]);
        Assert.Equal(TakeoverResult.Applied, await _takeovers.ApplyAsync("codex", "b", cancellationToken: ct));
        try
        {
            Assert.Equal(WebSocketMessageType.Close, (await followingServer.ReceiveAsync(bytes, ct)).MessageType);
        }
        catch (WebSocketException e) when (e.WebSocketErrorCode == WebSocketError.ConnectionClosedPrematurely)
        {
            // The gateway aborted the old upstream rather than allowing another turn through it.
        }
        using var reconnected = new ClientWebSocket();
        using var nextServer = await ConnectAsync(reconnected, follower, "b");
        Assert.Equal(TakeoverResult.Restored, await _takeovers.RestoreAsync("codex", ct));
        await second.SendAsync("still-a"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, ct);
        var received = await pinnedServer.ReceiveAsync(bytes, ct);
        Assert.Equal("still-a", Encoding.UTF8.GetString(bytes.Span[..received.Count]));

        async Task<WebSocket> ConnectAsync(ClientWebSocket socket, ProviderSessionLease lease, string expected)
        {
            socket.Options.SetRequestHeader("Authorization", "Bearer " + lease.Token);
            var pending = socket.ConnectAsync(new Uri($"ws://127.0.0.1:{_gateway.Port}/v1/responses"), ct);
            var context = await upstream.GetContextAsync().WaitAsync(ct);
            Assert.Equal($"/{expected}/v1/responses", context.Request.RawUrl);
            Assert.Equal("Bearer private-" + expected, context.Request.Headers["Authorization"]);
            var server = (await context.AcceptWebSocketAsync(null)).WebSocket;
            await pending;
            return server;
        }
    }

    [Fact]
    public async Task Responses_socket_forwards_native_frames_without_exposing_the_upstream_key()
    {
        using var upstream = Listen(out var url);
        using var lease = _gateway.Open(await SaveAsync("a", url + "/v1", ProviderProtocol.OpenAIResponses));
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + lease.Token);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var ct = timeout.Token;
        var connecting = socket.ConnectAsync(new Uri($"ws://127.0.0.1:{_gateway.Port}/v1/responses"), ct);
        var context = await upstream.GetContextAsync().WaitAsync(ct);
        Assert.Equal("Bearer private-a", context.Request.Headers["Authorization"]);
        using var server = (await context.AcceptWebSocketAsync(null)).WebSocket;
        await connecting;
        var bytes = new Memory<byte>(new byte[128]);
        await socket.SendAsync("request"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, ct);
        var request = await server.ReceiveAsync(bytes, ct);
        Assert.Equal("request", Encoding.UTF8.GetString(bytes.Span[..request.Count]));
        await server.SendAsync("response"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, ct);
        var response = await socket.ReceiveAsync(bytes, ct);
        Assert.Equal("response", Encoding.UTF8.GetString(bytes.Span[..response.Count]));
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, ct);
    }

    [Fact]
    public async Task Managed_launch_wins_over_conflicting_profile_and_launch_environment()
    {
        await SaveAsync("example", "https://provider.invalid");
        var agent = Builtins.Get("claude");
        var profile = new AgentProfile { Env = { ["ANTHROPIC_AUTH_TOKEN"] = "conflict" } };
        var launch = new AgentLaunchOptions
        {
            BackendRef = "provider:example",
            Env = new Dictionary<string, string> { ["ANTHROPIC_BASE_URL"] = "https://wrong.invalid" },
        };
        var resolved = await _resolver.ResolveAsync(agent, profile, launch: launch, cancellationToken: Ct);
        using var lease = resolved.Lease;
        var command = new AgentCommandCompiler(new TestShellBuilder()).Compile(new AgentCompileRequest(
            agent, profile, launch, "default", null, AccountEnvironment: resolved.Environment, UnsetEnvironment: resolved.UnsetEnvironment));
        Assert.Equal(_gateway.RootUrl, command.Environment["ANTHROPIC_BASE_URL"]);
        Assert.Equal(lease?.Token, command.Environment["ANTHROPIC_API_KEY"]);
        Assert.DoesNotContain("ANTHROPIC_AUTH_TOKEN", command.Environment.Keys);
        Assert.Contains("ANTHROPIC_AUTH_TOKEN", command.UnsetEnvironment ?? []);
    }

    public void Dispose()
    {
        _client.Dispose();
        _resolver.Dispose();
        _takeovers.Dispose();
        _gateway.Dispose();
        _temp.Dispose();
    }
}
