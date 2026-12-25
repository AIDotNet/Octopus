using System.Text;
using Octopus.Core.Agents;
using Octopus.Storage;

namespace Octopus.Agents.Providers;

public sealed partial class ProviderMaterializer
{
    private static List<ManagedModelSpec> EnabledHarnessModels(ModelProviderRecord provider) =>
        provider.Models.Where(m => m.Enabled && !string.IsNullOrWhiteSpace(m.Id)).ToList();

    private static string DefaultHarnessModel(List<ManagedModelSpec> models) =>
        models.Find(m => string.Equals(m.Id, "deepseek-v4.1-flash", StringComparison.OrdinalIgnoreCase))?.Id
        ?? models.Find(m => m.Id.Contains("deepseek", StringComparison.OrdinalIgnoreCase))?.Id
        ?? models.FirstOrDefault()?.Id ?? "deepseek-v4.1-flash";

    private ProviderMaterialization MaterializeDeepSeekHarnessHome(
        AgentDefinition definition,
        AgentProviderCapability cap,
        ModelProviderRecord provider,
        string? apiKey,
        string? selectedModelId,
        string effectiveBaseUrl,
        string dirKey)
    {
        // DSH_HOME isolates DeepSeek Harness's config, profiles, credentials, and sessions from ~/.dsh.
        var isolatedDir = Path.Combine(_paths.DataDirectory, "provider-homes", definition.Id, dirKey);
        var acpProfileDir = Path.Combine(isolatedDir, "profiles", "acp");
        EnsurePrivateDirectory(isolatedDir);
        EnsurePrivateDirectory(acpProfileDir);

        var api = provider.Protocol switch
        {
            ProviderProtocol.Anthropic => "anthropic-messages",
            ProviderProtocol.OpenAIResponses => "openai-responses",
            ProviderProtocol.Gemini or ProviderProtocol.GeminiOfficialKey => "google-generative-ai",
            _ => "openai-completions",
        };

        var enabledModels = EnabledHarnessModels(provider);
        var chosenModel = !string.IsNullOrWhiteSpace(selectedModelId) ? selectedModelId.Trim() : DefaultHarnessModel(enabledModels);

        // Build $DSH_HOME/cordis.patch.yml (home-level patch stacked over every dsh profile: ACP, CLI, Web).
        var homeYaml = new StringBuilder();
        homeYaml.AppendLine("# Managed by Octopus — do not edit manually.");
        homeYaml.AppendLine("- id: llm-pi-ai");
        homeYaml.AppendLine("  config:");
        homeYaml.AppendLine("    providers:");
        homeYaml.AppendLine($"      {OpenCodeProviderId}:");
        homeYaml.AppendLine($"        displayName: \"{EscapeYamlDoubleQuoted(string.IsNullOrWhiteSpace(provider.Name) ? "Octopus" : provider.Name)}\"");
        homeYaml.AppendLine($"        apiKeyEnv: \"{ProviderKeyEnvName}\"");
        homeYaml.AppendLine($"        api: \"{api}\"");
        if (!string.IsNullOrWhiteSpace(effectiveBaseUrl)
            && (provider.Protocol != ProviderProtocol.GeminiOfficialKey
                || effectiveBaseUrl.StartsWith("http://127.0.0.1", StringComparison.OrdinalIgnoreCase)))
        {
            homeYaml.AppendLine($"        baseURL: \"{EscapeYamlDoubleQuoted(effectiveBaseUrl)}\"");
        }

        if (provider.Headers.Count > 0)
        {
            homeYaml.AppendLine("        headers:");
            foreach (var (hk, hv) in provider.Headers)
            {
                if (!string.IsNullOrWhiteSpace(hk))
                {
                    homeYaml.AppendLine($"          \"{EscapeYamlDoubleQuoted(hk)}\": \"{EscapeYamlDoubleQuoted(hv)}\"");
                }
            }
        }

        homeYaml.AppendLine("        models:");
        var writtenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void WriteModelEntry(string id, string label, int? contextWindow)
        {
            if (!writtenIds.Add(id)) return;
            homeYaml.AppendLine($"          - id: \"{EscapeYamlDoubleQuoted(id)}\"");
            homeYaml.AppendLine($"            name: \"{EscapeYamlDoubleQuoted(label)}\"");
            homeYaml.AppendLine($"            contextWindow: {(contextWindow is > 0 ? contextWindow.Value : 131072)}");
            homeYaml.AppendLine("            maxTokens: 32768");
        }

        foreach (var model in enabledModels)
        {
            WriteModelEntry(model.Id, model.EffectiveLabel, model.ContextWindow);
        }
        WriteModelEntry(chosenModel, chosenModel, null);

        homeYaml.AppendLine();
        homeYaml.AppendLine("- id: agent-default-model");
        homeYaml.AppendLine("  config:");
        homeYaml.AppendLine($"    provider: \"{OpenCodeProviderId}\"");
        homeYaml.AppendLine($"    model: \"{EscapeYamlDoubleQuoted(chosenModel)}\"");

        var homePatchPath = Path.Combine(isolatedDir, "cordis.patch.yml");
        AtomicFile.WriteAllText(homePatchPath, homeYaml.ToString());

        // Build $DSH_HOME/profiles/acp/cordis.patch.yml so `dsh --profile acp` routes ACP sessions through `octopus`.
        var acpYaml = new StringBuilder();
        acpYaml.AppendLine("# Managed by Octopus — ACP profile model route override.");
        acpYaml.AppendLine("- id: acp");
        acpYaml.AppendLine("  config:");
        acpYaml.AppendLine($"    provider: \"{OpenCodeProviderId}\"");
        acpYaml.AppendLine($"    model: \"{EscapeYamlDoubleQuoted(chosenModel)}\"");

        var acpPatchPath = Path.Combine(acpProfileDir, "cordis.patch.yml");
        AtomicFile.WriteAllText(acpPatchPath, acpYaml.ToString());

        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["DSH_HOME"] = isolatedDir,
        };
        if (!string.IsNullOrEmpty(apiKey))
        {
            env[ProviderKeyEnvName] = apiKey;
            env["DEEPSEEK_API_KEY"] = apiKey;
        }
        if (provider.Protocol == ProviderProtocol.Anthropic && !string.IsNullOrWhiteSpace(effectiveBaseUrl))
        {
            env["DEEPSEEK_BASE_URL"] = effectiveBaseUrl;
        }

        var unsets = cap.UnsetEnv.Where(k => !env.ContainsKey(k)).ToList();
        return new ProviderMaterialization(env, unsets, cap.ModelPrefix, isolatedDir);
    }
}
