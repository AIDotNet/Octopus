using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Core.Agents;

namespace Octopus.Agents.Providers;

public sealed partial class ProviderMaterializer
{
    private ProviderMaterialization MaterializeCrushConfig(
        AgentDefinition definition,
        AgentProviderCapability cap,
        ModelProviderRecord provider,
        string? apiKey,
        string effectiveBaseUrl,
        string dirKey)
    {
        var isolatedXdg = Path.Combine(_paths.DataDirectory, "provider-homes", definition.Id, dirKey);
        var crushDir = Path.Combine(isolatedXdg, "crush");
        EnsurePrivateDirectory(isolatedXdg);
        EnsurePrivateDirectory(crushDir);

        var providerType = provider.Protocol switch
        {
            ProviderProtocol.Anthropic => "anthropic",
            ProviderProtocol.Gemini or ProviderProtocol.GeminiOfficialKey => "gemini",
            _ => "openai-compat",
        };

        var modelsArr = new JsonArray();
        foreach (var model in provider.Models.Where(m => m.Enabled && !string.IsNullOrWhiteSpace(m.Id)))
        {
            var mObj = new JsonObject
            {
                ["id"] = model.Id,
                ["name"] = model.EffectiveLabel,
            };
            if (model.ContextWindow is > 0)
            {
                mObj["context_window"] = model.ContextWindow.Value;
            }
            modelsArr.Add((JsonNode)mObj);
        }

        var providerObj = new JsonObject
        {
            ["name"] = provider.Name,
            ["type"] = providerType,
            ["api_key"] = $"${ProviderKeyEnvName}",
            ["models"] = modelsArr,
        };
        if (!string.IsNullOrWhiteSpace(effectiveBaseUrl))
        {
            providerObj["base_url"] = effectiveBaseUrl;
        }
        if (provider.Headers.Count > 0)
        {
            var headersObj = new JsonObject();
            foreach (var (k, v) in provider.Headers) headersObj[k] = v;
            providerObj["extra_headers"] = headersObj;
        }

        var root = new JsonObject
        {
            ["$schema"] = "https://charm.land/crush.json",
            ["providers"] = new JsonObject
            {
                [OpenCodeProviderId] = providerObj,
            },
        };
        File.WriteAllText(
            Path.Combine(crushDir, "crush.json"),
            root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
            Utf8NoBom);

        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["XDG_CONFIG_HOME"] = isolatedXdg,
        };
        if (!string.IsNullOrEmpty(apiKey))
        {
            env[ProviderKeyEnvName] = apiKey;
        }
        var unsets = cap.UnsetEnv.Where(k => !env.ContainsKey(k)).ToList();
        return new ProviderMaterialization(env, unsets, cap.ModelPrefix, isolatedXdg);
    }
}
