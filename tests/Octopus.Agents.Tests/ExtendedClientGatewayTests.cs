using System.Text.Json.Nodes;
using Octopus.Agents.Providers;
using Octopus.Core.Agents;

namespace Octopus.Agents.Tests;

public sealed class ExtendedClientGatewayTests : IDisposable
{
    private const string Root = "http://127.0.0.1:38222";
    private const string Chosen = "custom/second:β";
    private readonly TempDir _temp = new();

    public void Dispose() => _temp.Dispose();

    private static ModelProviderRecord Provider(ProviderProtocol protocol = ProviderProtocol.OpenAIChat) => new()
    {
        Id = "vendor",
        Name = "Upstream",
        Protocol = protocol,
        BaseUrl = "https://upstream.invalid/v1",
        Headers = { ["X-Backend"] = "private-header" },
        Models =
        [
            new() { Id = "first" },
            new() { Id = "off", Enabled = false },
            new() { Id = Chosen, ContextWindow = 128000 },
        ],
    };

    private ProviderMaterialization Create(
        string id, ModelProviderRecord provider, string token, string? model = Chosen, string url = Root + "/v1") =>
        ManagedClientConfiguration.Create(new ProviderMaterializer(new TestPaths(_temp.Path), _temp.Path), Builtins.Get(id), provider,
            url, token, model, true, provider.Protocol);

    [Theory]
    [InlineData("crow")]
    [InlineData("minion")]
    public void Chat_client_uses_the_selected_model_in_an_isolated_config_and_reads_the_token_from_environment(string id)
    {
        var token = ProviderGateway.NewToken();
        var agent = Builtins.Get(id);
        Assert.True(ManagedClientConfiguration.Supports(agent, ProviderProtocol.OpenAIChat));
        Assert.False(ManagedClientConfiguration.Supports(agent, ProviderProtocol.OpenAIResponses));
        var overlay = Create(id, Provider(), token);
        var home = Assert.IsType<string>(overlay.IsolatedConfigDir);
        var other = Create(id, Provider(), ProviderGateway.NewToken(), "first");
        Assert.NotEqual(home, other.IsolatedConfigDir);
        var file = Path.Combine(id == "crow" ? home : Path.Combine(home, "config"), "config.yaml");
        var text = File.ReadAllText(file);
        Assert.DoesNotContain(token, text);
        Assert.DoesNotContain("upstream.invalid", text);
        Assert.DoesNotContain("private-header", text);
        var config = Assert.IsType<JsonObject>(JsonNode.Parse(text));
        var models = Assert.IsType<JsonObject>(config["models"]);
        Assert.Equal(Chosen, models[Chosen]?["model"]?.GetValue<string>());
        Assert.Equal("first", models["first"]?["model"]?.GetValue<string>());
        Assert.Null(models["off"]);

        var command = new AgentCommandCompiler(new TestShellBuilder()).Compile(new AgentCompileRequest(
            agent, new AgentProfile(), null, "default", null, AccountEnvironment: overlay.Environment,
            UnsetEnvironment: overlay.UnsetEnvironment, BackendArgs: overlay.ExtraArgs));
        if (id == "crow")
        {
            Assert.Equal(["run", "--interactive", "--config-dir", home, "--model", Chosen], command.Arguments);
            Assert.Equal(Chosen, models.First().Key);
            Assert.Equal("octopus", models[Chosen]?["provider"]?.GetValue<string>());
            var provider = Assert.IsType<JsonObject>(config["providers"]?["octopus"]);
            Assert.Equal("${OCTOPUS_PROVIDER_KEY}", provider["api_key"]?.GetValue<string>());
            Assert.Equal("${OCTOPUS_CROW_URL}", provider["base_url"]?.GetValue<string>());
            Assert.Equal(token, command.Environment[ProviderMaterializer.ProviderKeyEnvName]);
            Assert.Equal(Root + "/v1", command.Environment["OCTOPUS_CROW_URL"]);
            Assert.Equal(Path.Combine(home, "crow.db"), command.Environment["CROW_MEMORY_DB"]);
        }
        else
        {
            Assert.Equal(["--model", Chosen], command.Arguments);
            Assert.Equal(Chosen, models["default"]?["model"]?.GetValue<string>());
            Assert.Equal("${OPENAI_API_KEY}", models[Chosen]?["api_key"]?.GetValue<string>());
            Assert.Equal("${OPENAI_BASE_URL}", models[Chosen]?["base_url"]?.GetValue<string>());
            Assert.Equal(home, command.Environment["HOME"]);
            Assert.Equal(home, command.Environment["USERPROFILE"]);
            Assert.Equal(home, command.Environment["MINION_ROOT"]);
            Assert.Equal(token, command.Environment["OPENAI_API_KEY"]);
            Assert.Equal(Root + "/v1", command.Environment["OPENAI_BASE_URL"]);
        }
        Assert.False(Directory.Exists(Path.Combine(_temp.Path, ".agents")));
        Assert.False(Directory.Exists(Path.Combine(_temp.Path, ".minion")));
    }

    [Theory]
    [InlineData(ProviderProtocol.OpenAIChat, "openai-compatible")]
    [InlineData(ProviderProtocol.OpenAIResponses, "openai-responses")]
    [InlineData(ProviderProtocol.Anthropic, "anthropic")]
    [InlineData(ProviderProtocol.Gemini, "gemini")]
    [InlineData(ProviderProtocol.GeminiOfficialKey, "gemini")]
    public void Dim_imports_only_the_loopback_route_and_uses_a_fresh_database_for_each_lease(ProviderProtocol protocol, string adapter)
    {
        var provider = Provider(protocol);
        var token = ProviderGateway.NewToken();
        var url = protocol is ProviderProtocol.OpenAIChat or ProviderProtocol.OpenAIResponses ? Root + "/v1" : Root;
        var session = Create("dimcode", provider, token, url: url);
        var home = session.Environment["DIMCODE_HOME"];
        Assert.Equal("v2", Path.GetFileName(home));
        Assert.NotEqual(home, Create("dimcode", provider, ProviderGateway.NewToken(), url: url).Environment["DIMCODE_HOME"]);
        var selection = JsonNode.Parse(File.ReadAllText(Path.Combine(home, "config.json")));
        var text = File.ReadAllText(Path.Combine(home, "providers.json"));
        Assert.DoesNotContain("upstream.invalid", text);
        Assert.DoesNotContain("private-header", text);
        var imported = Assert.IsType<JsonObject>(JsonNode.Parse(text)?["providers"]?[0]);
        Assert.Equal("octopus", selection?["defaultProvider"]?.GetValue<string>());
        Assert.Equal(Chosen, selection?["defaultModel"]?.GetValue<string>());
        Assert.Equal("octopus", imported["providerId"]?.GetValue<string>());
        Assert.Equal(url, imported["baseUrl"]?.GetValue<string>());
        Assert.Equal(token, imported["credential"]?["apiKey"]?.GetValue<string>());
        Assert.Equal(Chosen, imported["metadata"]?["activeModelId"]?.GetValue<string>());
        Assert.Equal(adapter, imported["metadata"]?["adapter"]?.GetValue<string>());
        Assert.Equal(128000, imported["metadata"]?["models"]?[0]?["limit"]?["context"]?.GetValue<int>());
        Assert.False(Directory.Exists(Path.Combine(_temp.Path, ".dimcode")));
    }

    [Fact]
    public void Dim_refuses_upstream_secrets_nonlocal_targets_and_legacy_grants()
    {
        var provider = Provider();
        var alias = new string('a', 64);
        var key = "oct-tunnel-" + alias;
        var path = Root + "/t/" + alias + "/v1";
        Assert.Throws<InvalidOperationException>(() => Create("dimcode", provider, "upstream-secret"));
        Assert.Throws<InvalidOperationException>(() => Create("dimcode", provider, ProviderGateway.NewToken(), url: provider.BaseUrl));
        Assert.Throws<InvalidOperationException>(() => Create("dimcode", provider, key, url: path));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_temp.Path));
        provider.Id = "octopus-gateway-device";
        Assert.Throws<InvalidOperationException>(() => Create("dimcode", provider, key, url: Root + "/v1"));
        var session = Create("dimcode", provider, key, url: path);
        Assert.True(File.Exists(Path.Combine(session.Environment["DIMCODE_HOME"], "providers.json")));
    }
}
