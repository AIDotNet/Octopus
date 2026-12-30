using System.Text;
using Octopus.Core.Agents;
using Octopus.Storage;

namespace Octopus.Agents.Providers;

public sealed partial class ProviderMaterializer
{
    private ProviderMaterialization MaterializeKimiHome(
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

        var protocol = provider.Protocol switch
        {
            ProviderProtocol.Anthropic => "anthropic",
            ProviderProtocol.OpenAIResponses => "openai_responses",
            _ => null,
        };
        var models = ResolveEffectiveModels(provider, selectedModelId);
        var defaultModel = !string.IsNullOrWhiteSpace(selectedModelId)
            ? selectedModelId.Trim()
            : models.FirstOrDefault()?.Id;

        var sb = new StringBuilder();
        sb.AppendLine("# Managed by Octopus (provider overlay — native ~/.kimi-code/config.toml is untouched)");
        if (!string.IsNullOrWhiteSpace(defaultModel))
        {
            sb.AppendLine($"default_model = \"{EscapeToml(defaultModel)}\"");
        }
        sb.AppendLine();
        sb.AppendLine($"[providers.{OpenCodeProviderId}]");
        sb.AppendLine("type = \"openai\"");
        if (!string.IsNullOrWhiteSpace(effectiveBaseUrl))
        {
            sb.AppendLine($"base_url = \"{EscapeToml(effectiveBaseUrl)}\"");
        }
        sb.AppendLine($"api_key_env = \"{ProviderKeyEnvName}\"");

        foreach (var model in models)
        {
            sb.AppendLine();
            sb.AppendLine($"[models.\"{EscapeToml(model.Id)}\"]");
            sb.AppendLine($"provider = \"{OpenCodeProviderId}\"");
            sb.AppendLine($"model = \"{EscapeToml(model.Id)}\"");
            sb.AppendLine($"max_context_size = {(model.ContextWindow is > 0 ? model.ContextWindow.Value : 131072)}");
            sb.AppendLine("capabilities = [\"tool_use\"]");
            if (protocol is not null) sb.AppendLine($"protocol = \"{protocol}\"");
        }

        AtomicFile.WriteAllText(Path.Combine(isolatedDir, "config.toml"), sb.ToString());

        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["KIMI_CODE_HOME"] = isolatedDir,
        };
        if (!string.IsNullOrEmpty(apiKey))
        {
            env[ProviderKeyEnvName] = apiKey;
        }
        var unsets = cap.UnsetEnv.Where(k => !env.ContainsKey(k)).ToList();
        return new ProviderMaterialization(env, unsets, cap.ModelPrefix, isolatedDir);
    }
}
