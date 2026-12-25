using System.Text;
using Octopus.Core.Agents;

namespace Octopus.Agents.Providers;

public sealed partial class ProviderMaterializer
{
    private ProviderMaterialization MaterializeMinimaxDataDir(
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
        SyncMinimaxNonSecretDirs(isolatedDir);

        var apiFormat = provider.Protocol switch
        {
            ProviderProtocol.Anthropic => "anthropic-messages",
            ProviderProtocol.OpenAIResponses => "openai-responses",
            ProviderProtocol.Gemini or ProviderProtocol.GeminiOfficialKey => "google-generative-ai",
            _ => "openai-completions",
        };

        var normalizedSelected = NormalizeMinimaxSelectedModelId(selectedModelId, OpenCodeProviderId);
        var models = ResolveEffectiveModels(provider, normalizedSelected);
        var activeModel = !string.IsNullOrWhiteSpace(normalizedSelected)
            ? normalizedSelected
            : models.FirstOrDefault()?.Id;

        var sb = new StringBuilder();
        sb.AppendLine("# Managed by Octopus (provider overlay — native ~/.minimax/config.yaml is untouched)");
        if (!string.IsNullOrWhiteSpace(activeModel))
        {
            sb.AppendLine($"defaultModel: \"{EscapeYamlDoubleQuoted($"{OpenCodeProviderId}/{activeModel}")}\"");
        }
        sb.AppendLine("custom_provider:");
        sb.AppendLine($"  {OpenCodeProviderId}:");
        sb.AppendLine("    kind: \"custom\"");
        sb.AppendLine("    enabled: true");
        sb.AppendLine($"    name: \"{EscapeYamlDoubleQuoted(string.IsNullOrWhiteSpace(provider.Name) ? OpenCodeProviderId : provider.Name)}\"");
        sb.AppendLine($"    api: \"{apiFormat}\"");
        sb.AppendLine("    options:");
        if (!string.IsNullOrEmpty(apiKey))
        {
            sb.AppendLine($"      apiKey: \"${{{ProviderKeyEnvName}}}\"");
        }
        if (!string.IsNullOrWhiteSpace(effectiveBaseUrl))
        {
            sb.AppendLine($"      baseURL: \"{EscapeYamlDoubleQuoted(effectiveBaseUrl)}\"");
        }
        if (provider.Headers.Count > 0)
        {
            sb.AppendLine("      headers:");
            foreach (var (k, v) in provider.Headers)
            {
                if (string.IsNullOrWhiteSpace(k)) continue;
                sb.AppendLine($"        \"{EscapeYamlDoubleQuoted(k)}\": \"{EscapeYamlDoubleQuoted(v)}\"");
            }
        }
        sb.AppendLine("    models:");
        foreach (var model in models)
        {
            sb.AppendLine($"      \"{EscapeYamlDoubleQuoted(model.Id)}\":");
            sb.AppendLine($"        name: \"{EscapeYamlDoubleQuoted(model.EffectiveLabel)}\"");
            sb.AppendLine("        enabled: true");
            if (model.ContextWindow is > 0)
            {
                sb.AppendLine("        limit:");
                sb.AppendLine($"          context: {model.ContextWindow.Value}");
            }
            var efforts = ModelEffortInference.ResolveEffectiveEfforts(model.Id, model.SupportedEfforts, provider.Protocol);
            if (efforts.Count > 0)
            {
                sb.AppendLine("        thinking:");
                sb.AppendLine("          effortOptions:");
                foreach (var effort in efforts)
                {
                    sb.AppendLine($"            - \"{EscapeYamlDoubleQuoted(effort)}\"");
                }
            }
        }

        var configPath = Path.Combine(isolatedDir, "config.yaml");
        File.WriteAllText(configPath, sb.ToString(), Utf8NoBom);
        EnsurePrivateFile(configPath);

        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["MINIMAX_DATA_DIR"] = isolatedDir,
            ["MAVIS_DATA_DIR"] = isolatedDir,
        };
        if (!string.IsNullOrEmpty(apiKey))
        {
            env[ProviderKeyEnvName] = apiKey;
        }
        var unsets = cap.UnsetEnv.Where(k => !env.ContainsKey(k)).ToList();
        var prefix = string.IsNullOrWhiteSpace(cap.ModelPrefix) ? $"{OpenCodeProviderId}/" : cap.ModelPrefix;
        return new ProviderMaterialization(env, unsets, prefix, isolatedDir);
    }

    private static string? NormalizeMinimaxSelectedModelId(string? raw, string providerKey)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();

        // Decode MiniMax ACP encoded model values ("m:<provider>:<model>:u" or "m:<provider>:<model>:v:<variant>").
        var parts = trimmed.Split(':');
        if ((parts.Length == 4 && parts[0] == "m" && parts[3] == "u")
            || (parts.Length == 5 && parts[0] == "m" && parts[3] == "v"))
        {
            try
            {
                var decodedModel = Uri.UnescapeDataString(parts[2]);
                if (!string.IsNullOrWhiteSpace(decodedModel))
                {
                    return decodedModel;
                }
            }
            catch (UriFormatException)
            {
            }
        }

        var prefix = providerKey + "/";
        if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[prefix.Length..].Trim();
        }
        return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
    }

    private void SyncMinimaxNonSecretDirs(string targetDir)
    {
        var nativeDir = Path.Combine(_home, ".minimax");
        if (!Directory.Exists(nativeDir)) return;

        try
        {
            var srcSkills = Path.Combine(nativeDir, "skills");
            var dstSkills = Path.Combine(targetDir, "skills");
            if (Directory.Exists(srcSkills) && !Directory.Exists(dstSkills) && !File.Exists(dstSkills))
            {
                try
                {
                    Directory.CreateSymbolicLink(dstSkills, srcSkills);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
