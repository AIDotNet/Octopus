using System.Net;
using Octopus.Agents.Providers;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Storage;

namespace Octopus.Agents.Tests;

public sealed class AgentKeySetupServiceTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CheckAsync_skips_agents_without_setup_or_with_existing_access()
    {
        using var dir = new TempDir();
        var paths = new TestPaths(dir.Path);
        var secrets = new InMemorySecretStore();
        var providers = new ModelProviderService(new JsonProviderStore(paths), secrets);
        var backends = new AgentBackendResolver(providers, new ProviderMaterializer(paths));
        var env = new DictLoginEnvironment { ["HOME"] = dir.Path };
        var service = new AgentKeySetupService(providers, backends, env);
        var dsh = Builtins.Get("deepseek-harness");

        // Agent without KeySetup returns null.
        Assert.Null(await service.CheckAsync(Builtins.Get("claude"), new AgentProfile(), Token));

        // Fresh DeepSeek Harness needs setup.
        var initial = await service.CheckAsync(dsh, new AgentProfile(), Token);
        Assert.NotNull(initial);
        Assert.Equal("deepseek-anthropic", initial.Preset.Id);
        Assert.Null(initial.Existing);

        // Profile env key skips.
        var withProfileEnv = new AgentProfile { Env = { ["DEEPSEEK_API_KEY"] = "sk-env" } };
        Assert.Null(await service.CheckAsync(dsh, withProfileEnv, Token));

        // Login env key skips.
        env["DEEPSEEK_API_KEY"] = "sk-login";
        Assert.Null(await service.CheckAsync(dsh, new AgentProfile(), Token));
        env.Remove("DEEPSEEK_API_KEY");

        // Empty own file does NOT skip; non-empty own file DOES skip.
        var dshDir = Path.Combine(dir.Path, ".dsh");
        Directory.CreateDirectory(dshDir);
        var envFile = Path.Combine(dshDir, ".env");
        await File.WriteAllTextAsync(envFile, "", Token);
        Assert.NotNull(await service.CheckAsync(dsh, new AgentProfile(), Token));
        await File.WriteAllTextAsync(envFile, "DEEPSEEK_API_KEY=sk-own\n", Token);
        Assert.Null(await service.CheckAsync(dsh, new AgentProfile(), Token));
        File.Delete(envFile);

        // Profile custom DSH_HOME own file skips too.
        var customHome = Path.Combine(dir.Path, "custom-dsh");
        Directory.CreateDirectory(customHome);
        await File.WriteAllTextAsync(Path.Combine(customHome, ".credentials.yaml"), "api_key: sk-1\n", Token);
        Assert.Null(await service.CheckAsync(dsh, new AgentProfile { Env = { ["DSH_HOME"] = customHome } }, Token));

        // Configured default provider skips.
        var saved = await providers.SaveAsync(new ModelProviderRecord
        {
            Name = "DeepSeek Saved",
            Protocol = ProviderProtocol.OpenAIChat,
            BaseUrl = "https://api.deepseek.com/v1",
        }, "sk-saved", Token);
        Assert.Null(await service.CheckAsync(dsh, new AgentProfile { DefaultBackend = AgentBackendRefs.Provider(saved.Id) }, Token));
    }

    [Fact]
    public async Task CheckAsync_skips_when_cowork_supplies_the_default_backend()
    {
        using var dir = new TempDir();
        var paths = new TestPaths(dir.Path);
        var cowork = new FakeCoWorkBridge();
        var providers = new ModelProviderService(new JsonProviderStore(paths), new InMemorySecretStore(), cowork: cowork);
        await providers.SaveAsync(new ModelProviderRecord
        {
            Id = CoWorkProviderIds.OpenAIChat,
            Name = "CoWork",
            Protocol = ProviderProtocol.OpenAIChat,
            BaseUrl = "https://cowork.example/v1",
            Enabled = true,
        }, newApiKey: null, Token);
        var backends = new AgentBackendResolver(providers, new ProviderMaterializer(paths), cowork: cowork);
        var service = new AgentKeySetupService(providers, backends, new DictLoginEnvironment { ["HOME"] = dir.Path });

        Assert.Null(await service.CheckAsync(Builtins.Get("deepseek-harness"), new AgentProfile(), Token));
    }

    [Fact]
    public async Task CheckAsync_offers_existing_enabled_same_vendor_provider_with_secret()
    {
        using var dir = new TempDir();
        var paths = new TestPaths(dir.Path);
        var secrets = new InMemorySecretStore();
        var providers = new ModelProviderService(new JsonProviderStore(paths), secrets);
        var backends = new AgentBackendResolver(providers, new ProviderMaterializer(paths));
        var service = new AgentKeySetupService(providers, backends, new DictLoginEnvironment { ["HOME"] = dir.Path });
        var dsh = Builtins.Get("deepseek-harness");

        // Keyless provider is not offered as an existing one-click option.
        await providers.SaveAsync(new ModelProviderRecord
        {
            Name = "Keyless DS",
            Protocol = ProviderProtocol.OpenAIChat,
            BaseUrl = "https://api.deepseek.com/v1",
        }, newApiKey: null, Token);
        var withoutSecret = await service.CheckAsync(dsh, new AgentProfile(), Token);
        Assert.NotNull(withoutSecret);
        Assert.Null(withoutSecret.Existing);

        // Disabled provider with secret is ignored.
        await providers.SaveAsync(new ModelProviderRecord
        {
            Name = "Disabled DS",
            Protocol = ProviderProtocol.OpenAIChat,
            BaseUrl = "https://api.deepseek.com/v1",
            Enabled = false,
        }, "sk-disabled", Token);
        Assert.Null((await service.CheckAsync(dsh, new AgentProfile(), Token))?.Existing);

        // Enabled same-vendor provider with secret is offered for one-click binding.
        var ready = await providers.SaveAsync(new ModelProviderRecord
        {
            Name = "My DeepSeek",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://api.deepseek.com/anthropic",
            Enabled = true,
        }, "sk-ready", Token);
        var request = await service.CheckAsync(dsh, new AgentProfile(), Token);
        Assert.NotNull(request);
        Assert.Equal(ready.Id, request.Existing?.Id);
    }

    [Fact]
    public async Task SaveAsync_rejects_bad_keys_reports_failures_and_saves_verified_key_with_models()
    {
        using var dir = new TempDir();
        var paths = new TestPaths(dir.Path);
        var secrets = new InMemorySecretStore();
        var handler = new StubHttpHandler();
        using var http = new HttpClient(handler);
        var providers = new ModelProviderService(new JsonProviderStore(paths), secrets, http);
        var backends = new AgentBackendResolver(providers, new ProviderMaterializer(paths));
        var service = new AgentKeySetupService(providers, backends, new DictLoginEnvironment { ["HOME"] = dir.Path });
        var dsh = Builtins.Get("deepseek-harness");

        // Blank or non-ASCII keys fail immediately without making HTTP calls.
        Assert.Equal(AgentKeySetupStatus.Rejected, (await service.SaveAsync(dsh, "   ", "DeepSeek", Token)).Status);
        Assert.Equal(AgentKeySetupStatus.Rejected, (await service.SaveAsync(dsh, "sk-中文", "DeepSeek", Token)).Status);
        Assert.Equal(0, handler.Requests);

        // 401 -> Rejected, nothing saved.
        handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);
        Assert.Equal(AgentKeySetupStatus.Rejected, (await service.SaveAsync(dsh, "sk-wrong", "DeepSeek", Token)).Status);
        Assert.Empty(providers.ListProviders());

        // 500 -> Unreachable, nothing saved.
        handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError);
        Assert.Equal(AgentKeySetupStatus.Unreachable, (await service.SaveAsync(dsh, "sk-down", "DeepSeek", Token)).Status);
        Assert.Empty(providers.ListProviders());

        // 200 -> verifies, syncs remote models, stores secret, returns provider ref.
        handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"data":[{"id":"deepseek-chat"},{"id":"deepseek-reasoner"}]}"""),
        };
        var saved = await service.SaveAsync(dsh, " sk-live-123 ", "DeepSeek", Token);
        Assert.Equal(AgentKeySetupStatus.Saved, saved.Status);
        Assert.Equal("provider:deepseek-anthropic", saved.BackendRef);
        Assert.Equal("sk-live-123", await providers.ReadSecretAsync("deepseek-anthropic", Token));
        var record = providers.Find("deepseek-anthropic");
        Assert.NotNull(record);
        Assert.True(record.SupportsProtocol(ProviderProtocol.Anthropic));
        Assert.True(record.SupportsProtocol(ProviderProtocol.OpenAIChat));
        Assert.Equal(["deepseek-chat", "deepseek-reasoner"], record.Models.Select(m => m.Id));
    }

    [Fact]
    public async Task SaveAsync_completes_keyless_provider_and_reports_unusable_secret_store()
    {
        using var dir = new TempDir();
        var paths = new TestPaths(dir.Path);
        var secrets = new InMemorySecretStore();
        var handler = new StubHttpHandler
        {
            Respond = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[{"id":"deepseek-chat"}]}"""),
            },
        };
        using var http = new HttpClient(handler);
        var providers = new ModelProviderService(new JsonProviderStore(paths), secrets, http);
        var existing = await providers.SaveAsync(new ModelProviderRecord
        {
            Id = "my-ds",
            Name = "My DeepSeek",
            Protocol = ProviderProtocol.OpenAIChat,
            BaseUrl = "https://api.deepseek.com/v1",
        }, newApiKey: null, Token);

        var service = new AgentKeySetupService(providers, new AgentBackendResolver(providers, new ProviderMaterializer(paths)),
            new DictLoginEnvironment { ["HOME"] = dir.Path });
        var result = await service.SaveAsync(Builtins.Get("deepseek-harness"), "sk-fill", "DeepSeek", Token);
        Assert.Equal(AgentKeySetupStatus.Saved, result.Status);
        Assert.Equal(AgentBackendRefs.Provider(existing.Id), result.BackendRef);
        Assert.Single(providers.ListProviders());
        Assert.Equal("sk-fill", await providers.ReadSecretAsync(existing.Id, Token));

        // Failing secret store yields NotStored.
        var brokenProviders = new ModelProviderService(new JsonProviderStore(paths), new BrokenSecretStore(), http);
        var brokenService = new AgentKeySetupService(brokenProviders,
            new AgentBackendResolver(brokenProviders, new ProviderMaterializer(paths)),
            new DictLoginEnvironment { ["HOME"] = dir.Path });
        var notStored = await brokenService.SaveAsync(Builtins.Get("deepseek-harness"), "sk-ok", "DeepSeek", Token);
        Assert.Equal(AgentKeySetupStatus.NotStored, notStored.Status);
    }

    private sealed class DictLoginEnvironment : Dictionary<string, string>, ILoginEnvironment
    {
        public Task<IReadOnlyDictionary<string, string>> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>(this, StringComparer.Ordinal));
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        public int Requests { get; private set; }
        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } =
            _ => new HttpResponseMessage(HttpStatusCode.OK);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(Respond(request));
        }
    }

    private sealed class InMemorySecretStore : ISecretStore
    {
        private readonly Dictionary<(string Service, string Name), string> _values = [];

        public bool IsAvailable => true;

        public Task<string?> GetAsync(string service, string name, CancellationToken cancellationToken = default) =>
            Task.FromResult(_values.GetValueOrDefault((service, name)));

        public Task SetAsync(string service, string name, string value, CancellationToken cancellationToken = default)
        {
            _values[(service, name)] = value;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string service, string name, CancellationToken cancellationToken = default)
        {
            _values.Remove((service, name));
            return Task.CompletedTask;
        }
    }

    private sealed class BrokenSecretStore : ISecretStore
    {
        public bool IsAvailable => false;

        public Task<string?> GetAsync(string service, string name, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);

        public Task SetAsync(string service, string name, string value, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("no keychain");

        public Task DeleteAsync(string service, string name, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class FakeCoWorkBridge : ICoWorkProviderBridge
    {
        public bool IsSignedIn => true;

        public Task<CoWorkRuntimeEndpoint?> ResolveRuntimeEndpointAsync(
            ProviderProtocol protocol, CancellationToken cancellationToken = default) =>
            Task.FromResult<CoWorkRuntimeEndpoint?>(new CoWorkRuntimeEndpoint("https://cowork.example/v1", "local-key"));
    }
}
