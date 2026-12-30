using System.Text;
using Octopus.Core.Agents;

namespace Octopus.Agents.Providers;

public sealed partial class ProviderMaterializer
{
    private ProviderMaterialization MaterializeContinueConfig(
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

        var providerName = provider.Protocol switch
        {
            ProviderProtocol.Anthropic => "anthropic",
            ProviderProtocol.Gemini or ProviderProtocol.GeminiOfficialKey => "gemini",
            _ => "openai",
        };
        var models = ResolveEffectiveModels(provider, selectedModelId);

        var sb = new StringBuilder();
        sb.AppendLine("# Managed by Octopus (provider overlay — native ~/.continue/config.yaml is untouched)");
        sb.AppendLine($"name: \"{EscapeToml(provider.Name)}\"");
        sb.AppendLine("version: 1.0.0");
        sb.AppendLine("schema: v1");
        sb.AppendLine("models:");
        foreach (var model in models)
        {
            sb.AppendLine($"  - name: \"{EscapeToml(model.EffectiveLabel)}\"");
            sb.AppendLine($"    provider: \"{providerName}\"");
            sb.AppendLine($"    model: \"{EscapeToml(model.Id)}\"");
            if (!string.IsNullOrWhiteSpace(effectiveBaseUrl))
            {
                sb.AppendLine($"    apiBase: \"{EscapeToml(effectiveBaseUrl)}\"");
            }
            sb.AppendLine($"    apiKey: ${{{{ secrets.{ProviderKeyEnvName} }}}}");
        }

        var configPath = Path.Combine(isolatedDir, "config.yaml");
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
