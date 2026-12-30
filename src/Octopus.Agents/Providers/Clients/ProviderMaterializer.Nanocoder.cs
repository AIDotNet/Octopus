using System.Text.Json.Nodes;
using Octopus.Core.Agents;

namespace Octopus.Agents.Providers;

public sealed partial class ProviderMaterializer
{
    private static ProviderMaterialization MaterializeNanocoderEnv(
        AgentProviderCapability cap,
        ModelProviderRecord provider,
        string? apiKey,
        string effectiveBaseUrl)
    {
        var providerObj = new JsonObject();
        if (!string.IsNullOrWhiteSpace(effectiveBaseUrl))
        {
            providerObj["apiBase"] = effectiveBaseUrl;
        }
        if (!string.IsNullOrEmpty(apiKey))
        {
            providerObj["apiKey"] = apiKey;
        }
        var modelsArr = new JsonArray();
        foreach (var model in provider.Models.Where(m => m.Enabled && !string.IsNullOrWhiteSpace(m.Id)))
        {
            modelsArr.Add((JsonNode)JsonValue.Create(model.Id)!);
        }
        if (modelsArr.Count > 0)
        {
            providerObj["models"] = modelsArr;
        }

        var root = new JsonObject
        {
            [OpenCodeProviderId] = providerObj,
        };

        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["NANOCODER_PROVIDERS"] = root.ToJsonString(),
        };
        var unsets = cap.UnsetEnv.Where(k => !env.ContainsKey(k)).ToList();
        return new ProviderMaterialization(env, unsets, cap.ModelPrefix, null);
    }
}
