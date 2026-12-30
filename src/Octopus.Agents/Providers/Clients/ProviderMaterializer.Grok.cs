using System.Text;
using Octopus.Core.Agents;

namespace Octopus.Agents.Providers;

public sealed partial class ProviderMaterializer
{
    private ProviderMaterialization MaterializeGrokHome(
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

        var apiBackend = provider.Protocol switch
        {
            ProviderProtocol.Anthropic => "messages",
            ProviderProtocol.OpenAIResponses => "responses",
            _ => "chat_completions",
        };
        var models = ResolveEffectiveModels(provider, selectedModelId);
        var defaultModel = !string.IsNullOrWhiteSpace(selectedModelId)
            ? selectedModelId.Trim()
            : models.FirstOrDefault()?.Id;

        var sb = new StringBuilder();
        sb.AppendLine("# Managed by Octopus (provider overlay — native ~/.grok/config.toml is untouched)");
        if (!string.IsNullOrWhiteSpace(defaultModel))
        {
            sb.AppendLine("[models]");
            sb.AppendLine($"default = \"{EscapeToml(defaultModel)}\"");
        }

        foreach (var model in models)
        {
            sb.AppendLine();
            sb.AppendLine($"[model.\"{EscapeToml(model.Id)}\"]");
            sb.AppendLine($"model = \"{EscapeToml(model.Id)}\"");
            sb.AppendLine($"name = \"{EscapeToml(model.EffectiveLabel)}\"");
            if (!string.IsNullOrWhiteSpace(effectiveBaseUrl))
            {
                sb.AppendLine($"base_url = \"{EscapeToml(effectiveBaseUrl)}\"");
            }
            sb.AppendLine($"env_key = \"{ProviderKeyEnvName}\"");
            sb.AppendLine($"api_backend = \"{apiBackend}\"");
        }

        File.WriteAllText(Path.Combine(isolatedDir, "config.toml"), sb.ToString(), Utf8NoBom);

        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GROK_HOME"] = isolatedDir,
        };
        if (!string.IsNullOrEmpty(apiKey))
        {
            env[ProviderKeyEnvName] = apiKey;
        }
        var unsets = cap.UnsetEnv.Where(k => !env.ContainsKey(k)).ToList();
        return new ProviderMaterialization(env, unsets, cap.ModelPrefix, isolatedDir);
    }
}
