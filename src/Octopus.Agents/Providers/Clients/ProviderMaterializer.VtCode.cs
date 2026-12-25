using System.Text;
using Octopus.Core.Agents;

namespace Octopus.Agents.Providers;

public sealed partial class ProviderMaterializer
{
    private ProviderMaterialization MaterializeVtCodeConfig(
        AgentDefinition definition,
        AgentProviderCapability cap,
        ModelProviderRecord provider,
        string? apiKey,
        string? selectedModelId,
        string effectiveBaseUrl,
        string dirKey)
    {
        var isolatedDir = Path.Combine(_paths.DataDirectory, "provider-homes", definition.Id, dirKey);
        EnsurePrivateDirectory(isolatedDir);

        var apiFormat = provider.Protocol switch
        {
            ProviderProtocol.Anthropic => "anthropic-messages",
            ProviderProtocol.OpenAIResponses => "openai-responses",
            _ => "openai-chat",
        };
        var models = ResolveEffectiveModels(provider, selectedModelId);
        var defaultModel = !string.IsNullOrWhiteSpace(selectedModelId)
            ? selectedModelId.Trim()
            : models.FirstOrDefault()?.Id ?? "";

        var sb = new StringBuilder();
        sb.AppendLine("# Managed by Octopus (provider overlay — native ~/.config/vtcode/vtcode.toml is untouched)");
        sb.AppendLine("[agent]");
        sb.AppendLine($"provider = \"{OpenCodeProviderId}\"");
        if (!string.IsNullOrWhiteSpace(defaultModel))
        {
            sb.AppendLine($"default_model = \"{EscapeToml(defaultModel)}\"");
        }
        sb.AppendLine($"api_key_env = \"{ProviderKeyEnvName}\"");
        sb.AppendLine();
        sb.AppendLine("[[custom_providers]]");
        sb.AppendLine($"name = \"{OpenCodeProviderId}\"");
        sb.AppendLine($"display_name = \"{EscapeToml(provider.Name)}\"");
        if (!string.IsNullOrWhiteSpace(effectiveBaseUrl))
        {
            sb.AppendLine($"base_url = \"{EscapeToml(effectiveBaseUrl)}\"");
        }
        sb.AppendLine($"api_key_env = \"{ProviderKeyEnvName}\"");
        if (!string.IsNullOrWhiteSpace(defaultModel))
        {
            sb.AppendLine($"model = \"{EscapeToml(defaultModel)}\"");
        }
        var ctx = models.FirstOrDefault(m => string.Equals(m.Id, defaultModel, StringComparison.Ordinal))?.ContextWindow
            ?? models.FirstOrDefault()?.ContextWindow;
        if (ctx is > 0)
        {
            sb.AppendLine($"context_window = {ctx.Value}");
        }
        sb.AppendLine($"api_format = \"{apiFormat}\"");

        var configPath = Path.Combine(isolatedDir, "vtcode.toml");
        File.WriteAllText(configPath, sb.ToString(), Utf8NoBom);

        Dictionary<string, string> env = [with(StringComparer.Ordinal)];
        if (!string.IsNullOrEmpty(apiKey))
        {
            env[ProviderKeyEnvName] = apiKey;
        }
        var unsets = cap.UnsetEnv.Where(k => !env.ContainsKey(k)).ToList();
        return new ProviderMaterialization(env, unsets, cap.ModelPrefix, isolatedDir, ["--config", configPath]);
    }
}
