using System.Text.Json.Nodes;
using Octopus.Core.Agents;
using Octopus.Storage;

namespace Octopus.Agents.Providers;

public sealed partial class ProviderMaterializer
{
    private ProviderMaterialization MaterializeCrowConfig(
        AgentDefinition definition, AgentProviderCapability cap, ModelProviderRecord provider,
        string? apiKey, string? selectedModelId, string effectiveBaseUrl, string dirKey)
    {
        var models = new JsonObject();
        foreach (var model in ResolveEffectiveModels(provider, selectedModelId))
        {
            // Crow expands environment references in all YAML values, including the upstream model ID.
            if (model.Id.Contains("${", StringComparison.Ordinal)) throw new InvalidOperationException("Invalid Crow model ID.");
            models[model.Id] = new JsonObject { ["provider"] = OpenCodeProviderId, ["model"] = model.Id };
        }
        if (models.Count == 0) throw new InvalidOperationException("Crow requires a model.");

        var home = Path.Combine(_paths.DataDirectory, "provider-homes", definition.Id, dirKey);
        var config = new JsonObject
        {
            ["providers"] = new JsonObject
            {
                [OpenCodeProviderId] = new JsonObject
                {
                    ["base_url"] = "${OCTOPUS_CROW_URL}",
                    ["api_key"] = "${" + ProviderKeyEnvName + "}",
                },
            },
            ["models"] = models,
            // Crow ships its own tools as a separate MCP subcommand. Its agent has no built-in tool supply.
            ["mcpServers"] = new JsonObject
            {
                ["crow-mcp"] = new JsonObject
                {
                    ["transport"] = "stdio",
                    ["command"] = "crow-cli",
                    ["args"] = new JsonArray("mcp"),
                    ["env"] = new JsonObject { ["CROW_MEMORY_DB"] = "${CROW_MEMORY_DB}" },
                },
            },
        };
        WriteYamlOverlay(home, config);
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["CROW_CONFIG_DIR"] = home,
            ["CROW_MEMORY_DB"] = Path.Combine(home, "crow.db"),
            ["OCTOPUS_CROW_URL"] = effectiveBaseUrl,
            [ProviderKeyEnvName] = apiKey ?? "",
        };
        return new ProviderMaterialization(env, cap.UnsetEnv, cap.ModelPrefix, home, ["--config-dir", home]);
    }

    private ProviderMaterialization MaterializeMinionConfig(
        AgentDefinition definition, AgentProviderCapability cap, ModelProviderRecord provider,
        string? apiKey, string? selectedModelId, string effectiveBaseUrl, string dirKey)
    {
        var models = ResolveEffectiveModels(provider, selectedModelId);
        if (models.Count == 0) throw new InvalidOperationException("Minion Code requires a model.");
        var entries = new JsonObject();
        foreach (var model in models)
        {
            if (model.Id.Contains("${", StringComparison.Ordinal)) throw new InvalidOperationException("Invalid Minion model ID.");
            entries[model.Id] = new JsonObject
            {
                ["api_type"] = "openai",
                ["api_key"] = "${OPENAI_API_KEY}",
                ["base_url"] = "${OPENAI_BASE_URL}",
                ["model"] = model.Id,
            };
        }
        // Both the terminal and ACP resolve the default entry to its model string and then look up that string.
        entries["default"] = entries[models[0].Id]?.DeepClone();
        var home = Path.Combine(_paths.DataDirectory, "provider-homes", definition.Id, dirKey);
        EnsurePrivateDirectory(home);
        WriteYamlOverlay(Path.Combine(home, "config"), new JsonObject { ["models"] = entries });
        // ACP gives ~/.minion/credentials.json priority over the configured model. Scope Path.home() to this process.
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["MINION_ROOT"] = home,
            ["HOME"] = home,
            ["USERPROFILE"] = home,
            ["OPENAI_API_KEY"] = apiKey ?? "",
            ["OPENAI_BASE_URL"] = effectiveBaseUrl,
        };
        return new ProviderMaterialization(env, cap.UnsetEnv, cap.ModelPrefix, home);
    }

    private static void WriteYamlOverlay(string directory, JsonObject config)
    {
        // Both clients call yaml.safe_load. JSON is its quoted flow style and preserves arbitrary punctuation in model names.
        EnsurePrivateDirectory(directory);
        var path = Path.Combine(directory, "config.yaml");
        AtomicFile.WriteAllText(path, config.ToJsonString());
        EnsurePrivateFile(path);
    }

    private ProviderMaterialization MaterializeDimConfig(
        AgentDefinition definition, AgentProviderCapability cap, ModelProviderRecord provider,
        string? apiKey, string? selectedModelId, string effectiveBaseUrl, string dirKey)
    {
        // The stable DimCode CLI imports providers.json into SQLite once and does not expand credential variables.
        // Only an Octopus loopback session key or a gateway proxy's local alias may enter that isolated database.
        if (!IsDimGateway(effectiveBaseUrl, apiKey, provider.Id))
        {
            throw new InvalidOperationException("DimCode requires an Octopus loopback gateway.");
        }
        var adapter = provider.Protocol switch
        {
            ProviderProtocol.OpenAIChat => "openai-compatible",
            ProviderProtocol.OpenAIResponses => "openai-responses",
            ProviderProtocol.Anthropic => "anthropic",
            ProviderProtocol.Gemini or ProviderProtocol.GeminiOfficialKey => "gemini",
            _ => throw new InvalidOperationException("Unsupported DimCode protocol."),
        };
        var models = ResolveEffectiveModels(provider, selectedModelId);
        if (models.Count == 0) throw new InvalidOperationException("DimCode requires a model.");
        var entries = new JsonArray();
        foreach (var model in models.DistinctBy(static model => model.Id))
        {
            var entry = new JsonObject { ["id"] = model.Id, ["name"] = model.EffectiveLabel };
            if (model.ContextWindow is int context and > 0) entry["limit"] = new JsonObject { ["context"] = context };
            entries.Add((JsonNode)entry);
        }

        var config = new JsonObject { ["defaultProvider"] = OpenCodeProviderId, ["defaultModel"] = models[0].Id };
        var gateway = new JsonObject
        {
            ["providerId"] = OpenCodeProviderId,
            ["enabled"] = true,
            ["baseUrl"] = effectiveBaseUrl,
            ["credential"] = new JsonObject { ["type"] = "api_key", ["apiKey"] = apiKey },
            ["metadata"] = new JsonObject
            {
                ["adapter"] = adapter,
                ["name"] = "Octopus",
                ["activeModelId"] = models[0].Id,
                ["models"] = entries,
            },
        };
        var providers = new JsonObject { ["providers"] = new JsonArray(gateway) };
        var content = providers.ToJsonString();
        // A changed token, model, URL or protocol must never reuse an already-imported, stale SQLite snapshot.
        var digest = ProviderGateway.Fingerprint(content)[..24];
        var home = Path.Combine(_paths.CacheDirectory, "provider-homes", definition.Id, dirKey, digest, "v2");
        EnsurePrivateDirectory(home);
        var path = Path.Combine(home, "providers.json");
        AtomicFile.WriteAllText(path, content);
        EnsurePrivateFile(path);
        AtomicFile.WriteAllText(Path.Combine(home, "config.json"), config.ToJsonString());
        var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["DIMCODE_HOME"] = home };
        return new ProviderMaterialization(env, cap.UnsetEnv, cap.ModelPrefix, home);
    }

    private static bool IsDimGateway(string url, string? key, string providerId)
    {
        if (key is null || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttp
            || uri.Host != "127.0.0.1" || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
        {
            return false;
        }
        if (key.StartsWith("oct-local-", StringComparison.Ordinal))
        {
            return IsOpaqueId(key["oct-local-".Length..]) && uri.AbsolutePath is "/" or "/v1";
        }
        if (!key.StartsWith("oct-tunnel-", StringComparison.Ordinal) || !providerId.StartsWith("octopus-gateway-", StringComparison.Ordinal))
        {
            return false;
        }
        var handle = key["oct-tunnel-".Length..];
        return IsOpaqueId(handle) && (uri.AbsolutePath == "/t/" + handle || uri.AbsolutePath == "/t/" + handle + "/v1");

        static bool IsOpaqueId(string id) => id.Length == 64 && id.All(char.IsAsciiHexDigit);
    }
}
