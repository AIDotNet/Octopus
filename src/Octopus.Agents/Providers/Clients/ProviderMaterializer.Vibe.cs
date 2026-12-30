using System.Text;
using Octopus.Core.Agents;

namespace Octopus.Agents.Providers;

public sealed partial class ProviderMaterializer
{
    private ProviderMaterialization MaterializeVibeHome(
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

        var models = ResolveEffectiveModels(provider, selectedModelId);
        var activeModel = !string.IsNullOrWhiteSpace(selectedModelId)
            ? selectedModelId.Trim()
            : models.FirstOrDefault()?.Id;

        var sb = new StringBuilder();
        sb.AppendLine("# Managed by Octopus (provider overlay — native ~/.vibe/config.toml is untouched)");
        if (!string.IsNullOrWhiteSpace(activeModel))
        {
            sb.AppendLine($"active_model = \"{EscapeToml(activeModel)}\"");
        }
        sb.AppendLine();
        sb.AppendLine("[[providers]]");
        sb.AppendLine($"name = \"{OpenCodeProviderId}\"");
        if (!string.IsNullOrWhiteSpace(effectiveBaseUrl))
        {
            sb.AppendLine($"api_base = \"{EscapeToml(effectiveBaseUrl)}\"");
        }
        sb.AppendLine($"api_key_env_var = \"{ProviderKeyEnvName}\"");
        sb.AppendLine("backend = \"GENERIC\"");

        foreach (var model in models)
        {
            sb.AppendLine();
            sb.AppendLine("[[models]]");
            sb.AppendLine($"name = \"{EscapeToml(model.Id)}\"");
            sb.AppendLine($"provider = \"{OpenCodeProviderId}\"");
            sb.AppendLine($"alias = \"{EscapeToml(model.Id)}\"");
        }

        File.WriteAllText(Path.Combine(isolatedDir, "config.toml"), sb.ToString(), Utf8NoBom);

        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["VIBE_HOME"] = isolatedDir,
        };
        if (!string.IsNullOrEmpty(apiKey))
        {
            env[ProviderKeyEnvName] = apiKey;
        }
        var unsets = cap.UnsetEnv.Where(k => !env.ContainsKey(k)).ToList();
        return new ProviderMaterialization(env, unsets, cap.ModelPrefix, isolatedDir);
    }
}
