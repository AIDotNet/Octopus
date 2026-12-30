using System.Text.Json.Nodes;
using Octopus.Agents.Providers;
using Octopus.Core.Agents;

namespace Octopus.Agents.Tests;

public sealed class CommunityProviderTests : IDisposable
{
    private const string LocalUrl = "http://127.0.0.1:30543";
    private const string Token = "temporary-session-token";
    private const string Selected = "team/model-2";
    private readonly TempDir _temp = new();

    public void Dispose() => _temp.Dispose();

    private ProviderMaterialization Create(string id, ProviderProtocol protocol, string model = Selected)
    {
        var provider = new ModelProviderRecord
        {
            Id = "pool",
            Name = "Octopus",
            Protocol = protocol,
            IsolateConfigDir = false,
            BaseUrl = "https://upstream.invalid",
            Headers = { ["X-Upstream"] = "upstream-only" },
            Models = [new() { Id = "first" }, new() { Id = Selected, ContextWindow = 64000 }, new() { Id = "disabled", Enabled = false }],
        };
        var url = protocol is ProviderProtocol.OpenAIChat or ProviderProtocol.OpenAIResponses ? LocalUrl + "/v1" : LocalUrl;
        var result = ManagedClientConfiguration.Create(
            new ProviderMaterializer(new TestPaths(_temp.Path), _temp.Path), Builtins.Get(id), provider, url, Token, model, forceIsolation: false);
        Assert.Contains(Token, result.Environment.Values);
        Assert.DoesNotContain(result.Environment.Values, value => value.Contains("upstream", StringComparison.Ordinal));
        Assert.DoesNotContain(result.UnsetEnvironment, result.Environment.ContainsKey);
        if (result.IsolatedConfigDir is { } directory)
        {
            Assert.StartsWith(Path.Combine(_temp.Path, "data", "provider-homes", id), directory);
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                var content = File.ReadAllText(file);
                Assert.DoesNotContain(Token, content);
                Assert.DoesNotContain("upstream", content);
            }
        }
        return result;
    }

    [Theory]
    [InlineData(ProviderProtocol.OpenAIResponses, "@ai-sdk/openai", "/v1")]
    [InlineData(ProviderProtocol.OpenAIChat, "@ai-sdk/openai-compatible", "/v1")]
    [InlineData(ProviderProtocol.Anthropic, "@ai-sdk/anthropic", "/v1")]
    [InlineData(ProviderProtocol.Gemini, "@ai-sdk/google", "/v1beta")]
    public void Kilo_limits_inline_config_to_the_gateway(ProviderProtocol protocol, string package, string endpoint)
    {
        var result = Create("kilo", protocol);
        Assert.False(result.Environment.ContainsKey(ProviderMaterializer.OpenCodeConfigContentEnv));
        var root = JsonNode.Parse(result.Environment["KILO_CONFIG_CONTENT"]);
        var provider = root?["provider"]?["octopus"];
        Assert.Equal("octopus", root?["enabled_providers"]?[0]?.GetValue<string>());
        Assert.Equal("octopus/" + Selected, root?["model"]?.GetValue<string>());
        Assert.Equal("octopus/" + Selected, root?["small_model"]?.GetValue<string>());
        Assert.Equal(package, provider?["npm"]?.GetValue<string>());
        Assert.Equal(LocalUrl + endpoint, provider?["options"]?["baseURL"]?.GetValue<string>());
        Assert.Equal("{env:OCTOPUS_PROVIDER_KEY}", provider?["options"]?["apiKey"]?.GetValue<string>());
        Assert.Null(provider?["models"]?["disabled"]);
    }

    [Theory]
    [InlineData(ProviderProtocol.OpenAIChat, "OpenAICompletion", "/v1/chat/completions")]
    [InlineData(ProviderProtocol.OpenAIResponses, "OpenAIResponses", "/v1/responses")]
    [InlineData(ProviderProtocol.Anthropic, "Anthropic", "/v1/messages")]
    public void Junie_selects_a_safe_profile_name_and_full_endpoint(ProviderProtocol protocol, string api, string endpoint)
    {
        var result = Create("junie", protocol);
        Assert.Equal("custom:octopus", result.Environment["JUNIE_MODEL"]);
        var home = result.Environment["JUNIE_HOME"];
        var other = Create("junie", protocol, "first");
        Assert.NotEqual(home, other.Environment["JUNIE_HOME"]);
        var profile = JsonNode.Parse(File.ReadAllText(Path.Combine(home, "models", "octopus.json")));
        Assert.Equal(Selected, profile?["id"]?.GetValue<string>());
        Assert.Equal(api, profile?["apiType"]?.GetValue<string>());
        Assert.Equal(LocalUrl + endpoint, profile?["baseUrl"]?.GetValue<string>());
        Assert.Equal("${OCTOPUS_PROVIDER_KEY}", profile?["apiKey"]?.GetValue<string>());
        Assert.Equal(64000, profile?["maxContextLength"]?.GetValue<int>());
    }

    [Theory]
    [InlineData(ProviderProtocol.OpenAIChat, "openai-completions", "/v1")]
    [InlineData(ProviderProtocol.OpenAIResponses, "openai-responses", "/v1")]
    [InlineData(ProviderProtocol.Anthropic, "anthropic-messages", "")]
    [InlineData(ProviderProtocol.GeminiOfficialKey, "google-generative-ai", "/v1beta")]
    public void Kimchi_pins_the_same_model_for_cli_and_acp(ProviderProtocol protocol, string api, string endpoint)
    {
        var result = Create("kimchi", protocol);
        var home = result.Environment["KIMCHI_CODING_AGENT_DIR"];
        var models = JsonNode.Parse(File.ReadAllText(Path.Combine(home, "models.json")))?["providers"]?["octopus"];
        var settings = JsonNode.Parse(File.ReadAllText(Path.Combine(home, "settings.json")));
        Assert.Equal("octopus/" + Selected, result.Environment["KIMCHI_START_MODEL"]);
        Assert.Equal("octopus", settings?["defaultProvider"]?.GetValue<string>());
        Assert.Equal(Selected, settings?["defaultModel"]?.GetValue<string>());
        Assert.Equal(api, models?["api"]?.GetValue<string>());
        Assert.Equal("$OCTOPUS_PROVIDER_KEY", models?["apiKey"]?.GetValue<string>());
        Assert.Equal(LocalUrl + endpoint, models?["baseUrl"]?.GetValue<string>());
    }

    [Fact]
    public void Letta_uses_the_local_runtime_and_prefixed_model_without_inheriting_saved_provider_records()
    {
        var result = Create("letta", ProviderProtocol.OpenAIChat);
        var command = new AgentCommandCompiler(new TestShellBuilder()).Compile(new AgentCompileRequest(
            Builtins.Get("letta"), new AgentProfile(), null, PermissionModes.Default, null,
            AccountEnvironment: result.Environment, ModelPrefix: result.ModelPrefix));
        Assert.Contains("openai-compatible/" + Selected, command.Arguments);
        Assert.Equal(result.IsolatedConfigDir, command.Environment["LETTA_CONFIG_DIR"]);
        Assert.Equal("1", command.Environment["LETTA_LOCAL_BACKEND_EXPERIMENTAL"]);
        Assert.Equal(Token, command.Environment["OPENAI_COMPATIBLE_API_KEY"]);
        Assert.Equal(LocalUrl + "/v1", command.Environment["OPENAI_COMPATIBLE_BASE_URL"]);
        Assert.Contains("LETTA_LOCAL_BACKEND_DIR", result.UnsetEnvironment);
    }

    [Fact]
    public void Sigit_takes_the_model_from_the_environment_alongside_the_url_and_key()
    {
        var result = Create("sigit", ProviderProtocol.OpenAIChat);
        Assert.Equal(LocalUrl + "/v1", result.Environment["OPENAI_BASE_URL"]);
        Assert.Equal(Token, result.Environment["OPENAI_API_KEY"]);
        Assert.Equal(Selected, result.Environment["SIGIT_MODEL"]);
    }

    [Theory]
    [InlineData(ProviderProtocol.OpenAIChat, "openai", "openai", "OPENAI_API_KEY", "/v1")]
    [InlineData(ProviderProtocol.Anthropic, "anthropic", "anthropic", "ANTHROPIC_API_KEY", "/v1/")]
    [InlineData(ProviderProtocol.Gemini, "gemini", "google", "GEMINI_API_KEY", "/v1beta/")]
    public void Stakpak_passes_a_private_terminal_profile(
        ProviderProtocol protocol, string provider, string selector, string key, string endpoint)
    {
        var result = Create("stakpak", protocol);
        Assert.True(Builtins.Get("stakpak").ProviderSupport?.TerminalOnly);
        Assert.Equal("octopus", result.Environment["STAKPAK_PROFILE"]);
        Assert.Equal(Token, result.Environment[key]);
        Assert.NotNull(result.ExtraArgs);
        Assert.Equal("--config", result.ExtraArgs[0]);
        var config = File.ReadAllText(result.ExtraArgs[1]);
        Assert.Contains($"model = \"{selector}/{Selected}\"", config);
        Assert.Contains($"[profiles.octopus.providers.{provider}]", config);
        Assert.Contains($"api_endpoint = \"{LocalUrl}{endpoint}\"", config);
    }

    [Theory]
    [InlineData(ProviderProtocol.OpenAIChat, "openai")]
    [InlineData(ProviderProtocol.Anthropic, "anthropic")]
    public void Harn_uses_a_credentialed_adapter_and_a_private_provider_overlay(ProviderProtocol protocol, string provider)
    {
        var env = Create("harn", protocol).Environment;
        Assert.Equal(provider, env["HARN_LLM_PROVIDER"]);
        Assert.Equal(Selected, env["HARN_LLM_MODEL"]);
        var config = File.ReadAllText(env["HARN_PROVIDERS_CONFIG"]);
        Assert.Contains($"[providers.{provider}]", config);
        Assert.Contains($"base_url = \"{LocalUrl}/v1\"", config);
        Assert.Contains("auth_env = \"OCTOPUS_PROVIDER_KEY\"", config);
    }

    [Theory]
    [InlineData(ProviderProtocol.OpenAIChat, "openai", "OPENAI_API_KEY", "/v1")]
    [InlineData(ProviderProtocol.OpenAIResponses, "responses", "OPENAI_API_KEY", "/v1")]
    [InlineData(ProviderProtocol.Anthropic, "anthropic", "ANTHROPIC_API_KEY", "")]
    public void Fast_agent_home_takes_precedence_over_project_defaults(ProviderProtocol protocol, string provider, string key, string endpoint)
    {
        var env = Create("fast-agent", protocol).Environment;
        var config = JsonNode.Parse(File.ReadAllText(Path.Combine(env["FAST_AGENT_HOME"], "fast-agent.yaml")));
        Assert.Equal(Token, env[key]);
        Assert.Equal(provider + "." + Selected, env["FAST_AGENT_MODEL"]);
        Assert.Equal(env["FAST_AGENT_MODEL"], config?["default_model"]?.GetValue<string>());
        Assert.Equal(LocalUrl + endpoint, config?[provider]?["base_url"]?.GetValue<string>());
    }
}
