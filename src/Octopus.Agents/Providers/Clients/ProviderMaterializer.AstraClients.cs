using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Octopus.Core.Agents;
using Octopus.Storage;

namespace Octopus.Agents.Providers;

public sealed partial class ProviderMaterializer
{
    public const string MiMoConfigContentEnv = "MIMOCODE_CONFIG_CONTENT";

    private static ProviderMaterialization MaterializeMiMoConfig(
        AgentProviderCapability cap, ModelProviderRecord provider, string? apiKey, string? selectedModelId, string effectiveBaseUrl)
    {
        var models = ResolveEffectiveModels(provider, selectedModelId);
        if (models.Count == 0) throw new InvalidOperationException("MiMo Code requires a model.");
        ValidateClientMetadata(provider, models);
        var lite = OpenCodeSmallModel(models, models[0].Id);
        var root = new JsonObject
        {
            ["model"] = $"{OpenCodeProviderId}/{models[0].Id}",
            ["small_model"] = lite,
            // MiMo gives an existing model_groups.lite precedence over the OpenCode small_model alias.
            ["model_groups"] = new JsonObject { ["lite"] = lite },
            ["enabled_providers"] = new JsonArray(OpenCodeProviderId),
            ["provider"] = new JsonObject
            {
                [OpenCodeProviderId] = new JsonObject
                {
                    ["name"] = provider.Name,
                    ["npm"] = OpenCodePackage(provider.Protocol),
                    ["only_configured_models"] = true,
                    ["options"] = new JsonObject
                    {
                        ["baseURL"] = NormalizeOpenCodeBaseUrl(provider.Protocol, effectiveBaseUrl),
                        ["apiKey"] = $"{{env:{ProviderKeyEnvName}}}",
                    },
                    ["models"] = OpenCodeModels(models),
                },
            },
        };
        var env = new Dictionary<string, string>(StringComparer.Ordinal) { [MiMoConfigContentEnv] = root.ToJsonString() };
        if (!string.IsNullOrEmpty(apiKey)) env[ProviderKeyEnvName] = apiKey;
        return new ProviderMaterialization(env, cap.UnsetEnv, cap.ModelPrefix);
    }

    private static ProviderMaterialization MaterializeMuseConfig(
        AgentProviderCapability cap, ModelProviderRecord provider, string? apiKey, string? selectedModelId, string effectiveBaseUrl)
    {
        // Muse accepts --base-url in its TUI and exec, but rejects it under acp. Avoid its default-model discovery path.
        var models = ResolveEffectiveModels(provider, selectedModelId);
        if (models.Count == 0) throw new InvalidOperationException("Muse Code requires a model.");
        var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["MUSE_MODEL"] = models[0].Id };
        if (!string.IsNullOrEmpty(apiKey)) env["META_API_KEY"] = apiKey;
        return new ProviderMaterialization(env, cap.UnsetEnv, ExtraArgs: ["--provider", "meta", "--base-url", effectiveBaseUrl]);
    }

    private ProviderMaterialization MaterializeDroidConfig(
        AgentDefinition definition, AgentProviderCapability cap, ModelProviderRecord provider,
        string? apiKey, string? selectedModelId, string effectiveBaseUrl, string dirKey)
    {
        var models = ResolveEffectiveModels(provider, selectedModelId);
        if (models.Count == 0) throw new InvalidOperationException("Droid requires a model.");
        var protocol = provider.Protocol switch
        {
            ProviderProtocol.Anthropic => "anthropic",
            ProviderProtocol.OpenAIResponses => "openai",
            ProviderProtocol.OpenAIChat => "generic-chat-completion-api",
            _ => throw new InvalidOperationException("Unsupported Droid provider protocol."),
        };
        var entries = new JsonArray();
        foreach (var model in models)
        {
            var entry = new JsonObject
            {
                ["id"] = cap.ModelPrefix + model.Id,
                ["displayName"] = $"Octopus · {model.EffectiveLabel}",
                ["model"] = model.Id,
                ["provider"] = protocol,
                ["baseUrl"] = effectiveBaseUrl,
                ["apiKey"] = "${" + ProviderKeyEnvName + "}",
            };
            if (model.ContextWindow is int context and > 0) entry["maxContextLimit"] = context;
            entries.Add((JsonNode)entry);
        }

        var selected = cap.ModelPrefix + models[0].Id;
        var settings = new JsonObject { ["model"] = selected, ["customModels"] = entries };
        // --settings is process scoped. Distinct selections can start concurrently without replacing one another's defaults.
        var content = settings.ToJsonString();
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        var isolatedDir = Path.Combine(_paths.DataDirectory, "provider-homes", definition.Id, dirKey);
        var path = Path.Combine(isolatedDir, $"settings-{Convert.ToHexStringLower(digest.AsSpan(0, 12))}.json");
        EnsurePrivateDirectory(isolatedDir);
        AtomicFile.WriteAllText(path, content);
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(apiKey)) env[ProviderKeyEnvName] = apiKey;
        return new ProviderMaterialization(env, cap.UnsetEnv, cap.ModelPrefix, isolatedDir, ["--settings", path, "--model", selected]);
    }
}
