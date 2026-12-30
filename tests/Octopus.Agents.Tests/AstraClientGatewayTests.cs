using System.Text.Json;
using Octopus.Agents.Providers;
using Octopus.Core.Agents;

namespace Octopus.Agents.Tests;

public sealed class AstraClientGatewayTests
{
    private const string Root = "http://127.0.0.1:43121";
    private const string LocalToken = "oct-tunnel-test-only";

    private static RemoteTunnelProviderSpec Gateway(ProviderProtocol protocol) => new()
    {
        GrantToken = "test-only",
        Protocol = protocol,
        DisplayName = "Octopus",
        Models =
        [
            new() { Id = "fast", Tier = ModelSlotTier.Fast },
            new() { Id = "custom/model", ContextWindow = 64000 },
            new() { Id = "disabled", Enabled = false },
        ],
    };

    [Theory]
    [InlineData(ProviderProtocol.OpenAIChat, "@ai-sdk/openai-compatible", "/v1")]
    [InlineData(ProviderProtocol.OpenAIResponses, "@ai-sdk/openai", "/v1")]
    [InlineData(ProviderProtocol.Anthropic, "@ai-sdk/anthropic", "/v1")]
    [InlineData(ProviderProtocol.Gemini, "@ai-sdk/google", "/v1beta")]
    [InlineData(ProviderProtocol.GeminiOfficialKey, "@ai-sdk/google", "/v1beta")]
    public void MiMo_sets_primary_and_lite_models_in_a_process_only_config(ProviderProtocol protocol, string package, string expectedPath)
    {
        using var temp = new TempDir();
        var materializer = new ProviderMaterializer(new TestPaths(temp.Path), temp.Path);
        var url = protocol is ProviderProtocol.OpenAIChat or ProviderProtocol.OpenAIResponses ? Root + "/v1" : Root;
        var result = materializer.MaterializeTunnel(Builtins.Get("mimo"), Gateway(protocol), url, "custom/model");
        Assert.Equal("octopus/", result.ModelPrefix);
        Assert.Equal(LocalToken, result.Environment[ProviderMaterializer.ProviderKeyEnvName]);
        Assert.DoesNotContain(ProviderMaterializer.OpenCodeConfigContentEnv, result.Environment.Keys);
        var raw = result.Environment["MIMOCODE_CONFIG_CONTENT"];
        Assert.DoesNotContain(LocalToken, raw, StringComparison.Ordinal);
        using var config = JsonDocument.Parse(raw);
        var root = config.RootElement;
        Assert.Equal("octopus/custom/model", root.GetProperty("model").GetString());
        Assert.Equal("octopus/fast", root.GetProperty("model_groups").GetProperty("lite").GetString());
        var provider = root.GetProperty("provider").GetProperty("octopus");
        Assert.Equal(package, provider.GetProperty("npm").GetString());
        Assert.True(provider.GetProperty("only_configured_models").GetBoolean());
        Assert.False(provider.GetProperty("models").TryGetProperty("disabled", out _));
        Assert.Equal(Root + expectedPath, provider.GetProperty("options").GetProperty("baseURL").GetString());
        Assert.Equal("{env:OCTOPUS_PROVIDER_KEY}", provider.GetProperty("options").GetProperty("apiKey").GetString());
        Assert.Empty(Directory.EnumerateFileSystemEntries(temp.Path));
    }

    [Fact]
    public void MiMo_rejects_configuration_directives_in_remote_model_names()
    {
        using var temp = new TempDir();
        var materializer = new ProviderMaterializer(new TestPaths(temp.Path), temp.Path);
        var spec = Gateway(ProviderProtocol.OpenAIChat);
        spec.Models[0].DisplayName = "{env:EXAMPLE}";
        Assert.Throws<InvalidOperationException>(() => materializer.MaterializeTunnel(Builtins.Get("mimo"), spec, Root + "/v1"));
    }

    [Fact]
    public void Muse_passes_the_url_before_the_prompt_and_keeps_the_session_token_out_of_arguments()
    {
        using var temp = new TempDir();
        var agent = Builtins.Get("muse");
        Assert.True(agent.ProviderSupport?.TerminalOnly);
        Assert.False(ManagedClientConfiguration.Supports(agent, ProviderProtocol.OpenAIChat));
        var materializer = new ProviderMaterializer(new TestPaths(temp.Path), temp.Path);
        var result = materializer.MaterializeTunnel(agent, Gateway(ProviderProtocol.OpenAIResponses), Root + "/v1", "custom/model");
        var command = new AgentCommandCompiler(new TestShellBuilder()).Compile(new AgentCompileRequest(
            agent, new AgentProfile(), new AgentLaunchOptions { Prompt = "test prompt" }, "default", null,
            AccountEnvironment: result.Environment, UnsetEnvironment: result.UnsetEnvironment, BackendArgs: result.ExtraArgs));
        Assert.Equal(["--provider", "meta", "--base-url", Root + "/v1", "--model", "custom/model", "test prompt"], command.Arguments);
        Assert.Equal("custom/model", command.Environment["MUSE_MODEL"]);
        Assert.Equal(LocalToken, command.Environment["META_API_KEY"]);
        Assert.Empty(Directory.EnumerateFileSystemEntries(temp.Path));
    }

    [Theory]
    [InlineData(ProviderProtocol.OpenAIChat, "generic-chat-completion-api")]
    [InlineData(ProviderProtocol.OpenAIResponses, "openai")]
    [InlineData(ProviderProtocol.Anthropic, "anthropic")]
    public void Droid_scopes_custom_models_to_one_invocation_without_writing_credentials(ProviderProtocol protocol, string kind)
    {
        using var temp = new TempDir();
        var materializer = new ProviderMaterializer(new TestPaths(temp.Path), temp.Path);
        var agent = Builtins.Get("droid");
        var url = protocol == ProviderProtocol.Anthropic ? Root : Root + "/v1";
        var first = materializer.MaterializeTunnel(agent, Gateway(protocol), url, "custom/model");
        var second = materializer.MaterializeTunnel(agent, Gateway(protocol), url, "fast");
        Assert.Equal(LocalToken, first.Environment[ProviderMaterializer.ProviderKeyEnvName]);
        Assert.DoesNotContain("FACTORY_API_KEY", first.Environment.Keys);
        Assert.NotNull(first.ExtraArgs);
        var path = first.ExtraArgs[1];
        Assert.Equal(["--settings", path, "--model", "custom:octopus-custom/model"], first.ExtraArgs);
        Assert.NotEqual(path, second.ExtraArgs?[1]);
        Assert.False(Directory.Exists(Path.Combine(temp.Path, ".factory")));
        var raw = File.ReadAllText(path);
        Assert.DoesNotContain(LocalToken, raw, StringComparison.Ordinal);
        using var config = JsonDocument.Parse(raw);
        var root = config.RootElement;
        Assert.Equal("custom:octopus-custom/model", root.GetProperty("model").GetString());
        var models = root.GetProperty("customModels");
        Assert.Equal(2, models.GetArrayLength());
        Assert.Equal(first.ModelPrefix + "custom/model", models[0].GetProperty("id").GetString());
        Assert.Equal("custom/model", models[0].GetProperty("model").GetString());
        Assert.Equal(64000, models[0].GetProperty("maxContextLimit").GetInt32());
        Assert.Equal(kind, models[0].GetProperty("provider").GetString());
        Assert.Equal(url, models[0].GetProperty("baseUrl").GetString());
        Assert.Equal("${OCTOPUS_PROVIDER_KEY}", models[0].GetProperty("apiKey").GetString());
    }
}
