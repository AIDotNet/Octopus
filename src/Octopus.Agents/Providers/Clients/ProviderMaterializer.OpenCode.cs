using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Core.Agents;

namespace Octopus.Agents.Providers;

public sealed partial class ProviderMaterializer
{
    private static ProviderMaterialization MaterializeOpenCodeOverlay(
        AgentProviderCapability cap,
        ModelProviderRecord provider,
        string? apiKey,
        string? selectedModelId,
        string effectiveBaseUrl)
    {
        var npmPackage = OpenCodePackage(provider.Protocol);
        var models = ResolveEffectiveModels(provider, selectedModelId);
        ValidateClientMetadata(provider, models);

        var optionsObj = new JsonObject
        {
            ["apiKey"] = $"{{env:{ProviderKeyEnvName}}}",
        };
        if (!string.IsNullOrWhiteSpace(effectiveBaseUrl))
        {
            // @ai-sdk/anthropic appends /messages directly to baseURL instead of /v1/messages.
            optionsObj["baseURL"] = NormalizeOpenCodeBaseUrl(provider.Protocol, effectiveBaseUrl);
        }
        if (provider.Headers.Count > 0)
        {
            var headersObj = new JsonObject();
            foreach (var (k, v) in provider.Headers) headersObj[k] = v;
            optionsObj["headers"] = headersObj;
        }

        var root = new JsonObject
        {
            ["provider"] = new JsonObject
            {
                [OpenCodeProviderId] = new JsonObject
                {
                    ["name"] = provider.Name,
                    ["npm"] = npmPackage,
                    ["options"] = optionsObj,
                    ["models"] = OpenCodeModels(models),
                },
            },
        };

        if (models.Count > 0)
        {
            root["model"] = $"{OpenCodeProviderId}/{models[0].Id}";
            root["small_model"] = OpenCodeSmallModel(models, models[0].Id);
        }

        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [OpenCodeConfigContentEnv] = root.ToJsonString(),
        };
        if (!string.IsNullOrEmpty(apiKey))
        {
            env[ProviderKeyEnvName] = apiKey;
        }

        var unsets = cap.UnsetEnv.Where(k => !env.ContainsKey(k)).ToList();
        var prefix = string.IsNullOrWhiteSpace(cap.ModelPrefix) ? $"{OpenCodeProviderId}/" : cap.ModelPrefix;
        return new ProviderMaterialization(env, unsets, prefix, null);
    }

    // OpenCode and its derivatives expand directives even inside labels and model IDs from remote catalogs.
    private static void ValidateClientMetadata(ModelProviderRecord provider, List<ManagedModelSpec> models)
    {
        static bool HasDirective(string text) =>
            text.Contains("{env:", StringComparison.OrdinalIgnoreCase) || text.Contains("{file:", StringComparison.OrdinalIgnoreCase);
        if (HasDirective(provider.Name) || models.Exists(m => HasDirective(m.Id) || HasDirective(m.EffectiveLabel)))
        {
            throw new InvalidOperationException("Model metadata cannot contain configuration directives.");
        }
    }

    // OpenCode can use a separate provider for title and summary requests, including parts of the prompt.
    internal static string OpenCodeSmallModel(List<ManagedModelSpec> models, string selected) =>
        $"{OpenCodeProviderId}/{models.Find(m => m.Tier == ModelSlotTier.Fast)?.Id ?? selected}";

    internal static JsonObject OpenCodeModels(IEnumerable<ManagedModelSpec> models)
    {
        var catalog = new JsonObject();
        foreach (var model in models)
        {
            var entry = new JsonObject { ["name"] = model.EffectiveLabel };
            // OpenCode rejects a partial limit. Zero keeps its built-in output cap when only context is known.
            if (model.ContextWindow is int context and > 0) entry["limit"] = new JsonObject { ["context"] = context, ["output"] = 0 };
            catalog[model.Id] = entry;
        }
        return catalog;
    }

    internal static string OpenCodePackage(ProviderProtocol protocol) => protocol switch
    {
        ProviderProtocol.Anthropic => "@ai-sdk/anthropic",
        ProviderProtocol.OpenAIResponses => "@ai-sdk/openai",
        ProviderProtocol.Gemini or ProviderProtocol.GeminiOfficialKey => "@ai-sdk/google",
        _ => "@ai-sdk/openai-compatible",
    };

    private static string NormalizeOpenCodeBaseUrl(ProviderProtocol protocol, string baseUrl)
    {
        var trimmed = baseUrl.Trim().TrimEnd('/');
        if (protocol != ProviderProtocol.Anthropic || string.IsNullOrWhiteSpace(trimmed))
        {
            return trimmed;
        }

        return trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith("/messages", StringComparison.OrdinalIgnoreCase)
                ? trimmed
                : trimmed + "/v1";
    }

    /// <summary>
    /// Recursively merges two JSON objects (used to combine OpenCode's <c>OPENCODE_CONFIG_CONTENT</c> from
    /// managed providers and Octopus signal plugins without either overwriting the other).
    /// </summary>
    public static string MergeOpenCodeConfigJson(string? baseJson, string? overlayJson)
    {
        if (string.IsNullOrWhiteSpace(baseJson)) return overlayJson ?? "{}";
        if (string.IsNullOrWhiteSpace(overlayJson)) return baseJson;

        try
        {
            var baseNode = JsonNode.Parse(baseJson);
            var overlayNode = JsonNode.Parse(overlayJson);
            if (baseNode is JsonObject bObj && overlayNode is JsonObject oObj)
            {
                // A gateway allowlist must replace earlier routing settings, including user-provided headers and model overrides.
                if (oObj["enabled_providers"] is JsonArray && oObj["provider"]?[OpenCodeProviderId] is JsonObject)
                {
                    bObj.Remove("enabled_providers");
                    bObj.Remove("disabled_providers");
                    bObj.Remove("provider");
                    bObj.Remove("model_groups");
                }
                DeepMerge(bObj, oObj);
                return bObj.ToJsonString();
            }
        }
        catch (JsonException)
        {
        }
        return overlayJson;
    }

    private static void DeepMerge(JsonObject target, JsonObject source)
    {
        foreach (var (key, val) in source)
        {
            if (val is null)
            {
                target[key] = null;
                continue;
            }
            if (val is JsonObject srcObj && target[key] is JsonObject dstObj)
            {
                DeepMerge(dstObj, srcObj);
            }
            else if (val is JsonArray srcArr && target[key] is JsonArray dstArr)
            {
                var existing = new HashSet<string>(dstArr.Select(x => x?.ToJsonString() ?? ""), StringComparer.Ordinal);
                foreach (var item in srcArr)
                {
                    var serialized = item?.ToJsonString() ?? "";
                    if (existing.Add(serialized))
                    {
                        dstArr.Add(item?.DeepClone());
                    }
                }
            }
            else
            {
                target[key] = val.DeepClone();
            }
        }
    }
}
