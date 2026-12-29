using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Core.Agents;
using Octopus.Storage;

namespace Octopus.Agents.Providers;

public sealed partial class ProviderMaterializer
{
    private ProviderMaterialization MaterializePiAgentDir(
        AgentDefinition definition,
        AgentProviderCapability cap,
        ModelProviderRecord provider,
        string? apiKey,
        string effectiveBaseUrl,
        string dirKey)
    {
        var isRpi = string.Equals(definition.Id, "rpi", StringComparison.OrdinalIgnoreCase);
        var usesDollarPrefixedApiKeyEnv = isRpi || string.Equals(definition.Id, "pi", StringComparison.OrdinalIgnoreCase);
        // rpi's shared Host daemon keeps the environment of the first session that started it. Never hand it a
        // credential through the environment in Host mode: the literal models.json apiKey below is re-read per
        // session, so a rotated token takes effect without restarting the daemon.
        var rpiHostMode = isRpi && definition.Acp?.UsesSharedHost == true;
        // The config-directory env var points directly to the leaf agent directory (contains models.json directly).
        var isolatedDir = Path.Combine(_paths.DataDirectory, "provider-homes", definition.Id, dirKey);
        EnsurePrivateDirectory(isolatedDir);

        var api = provider.Protocol switch
        {
            ProviderProtocol.Anthropic => "anthropic-messages",
            ProviderProtocol.OpenAIResponses => "openai-responses",
            ProviderProtocol.Gemini or ProviderProtocol.GeminiOfficialKey => "google-generative-ai",
            _ => "openai-completions",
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
                mObj["contextWindow"] = model.ContextWindow.Value;
            }
            if (isRpi)
            {
                AddRpiThinkingMetadata(mObj, model, provider.Protocol);
            }
            modelsArr.Add((JsonNode)mObj);
        }

        var providerObj = new JsonObject
        {
            ["api"] = api,
            // Pi (>= 1.x) and rpi expand $ENV_VAR references in models.json (bare values are sent as literal keys);
            // omp still looks up the bare environment variable name directly.
            // rpi's shared Host daemon keeps the environment of the first session that started it, so a `$VAR`
            // reference would pin every later session to a revoked credential. In Host mode write the
            // current credential into the private models.json, which rpi re-reads for each new session.
            ["apiKey"] = rpiHostMode && !string.IsNullOrEmpty(apiKey)
                ? apiKey
                : usesDollarPrefixedApiKeyEnv ? $"${ProviderKeyEnvName}" : ProviderKeyEnvName,
            ["models"] = modelsArr,
        };
        if (!string.IsNullOrWhiteSpace(effectiveBaseUrl))
        {
            providerObj["baseUrl"] = effectiveBaseUrl;
        }
        if (provider.Headers.Count > 0)
        {
            var headersObj = new JsonObject();
            foreach (var (k, v) in provider.Headers) headersObj[k] = v;
            providerObj["headers"] = headersObj;
        }

        var root = new JsonObject
        {
            ["providers"] = new JsonObject
            {
                [OpenCodeProviderId] = providerObj,
            },
        };
        AtomicFile.WriteAllText(
            Path.Combine(isolatedDir, "models.json"),
            root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        var configDirEnv = "PI_CODING_AGENT_DIR";
        if (!string.IsNullOrWhiteSpace(cap.IsolateConfigDirEnv))
        {
            configDirEnv = cap.IsolateConfigDirEnv;
        }
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [configDirEnv] = isolatedDir,
        };
        if (isRpi)
        {
            // Overriding the agent home would otherwise hide the user's global rpi-acp and other installed extensions.
            env[RpiExtensionsDirEnv] = Path.Combine(_home, ".rpi", "agent", "extensions");
        }
        if (!string.IsNullOrEmpty(apiKey) && !rpiHostMode)
        {
            env[ProviderKeyEnvName] = apiKey;
        }
        if (rpiHostMode)
        {
            EnsureRpiHostConfig(isolatedDir);
        }

        var unsets = cap.UnsetEnv.Where(k => !env.ContainsKey(k)).ToList();
        if (rpiHostMode && !env.ContainsKey(ProviderKeyEnvName) && !unsets.Contains(ProviderKeyEnvName))
        {
            unsets.Add(ProviderKeyEnvName);
        }
        var prefix = string.IsNullOrWhiteSpace(cap.ModelPrefix) ? $"{OpenCodeProviderId}/" : cap.ModelPrefix;
        return new ProviderMaterialization(env, unsets, prefix, isolatedDir);
    }

    // rpi's local Host area defaults to maxAgents 32 (its explicit `host serve --config` max_connections default 8
    // does not apply here). Raise Octopus's area so concurrent sessions are not rejected with "Host area is full".
    private const int RpiHostMaxAgents = 64;

    private static void EnsureRpiHostConfig(string isolatedDir)
    {
        var path = Path.Combine(isolatedDir, "host.json");
        JsonObject root;
        try
        {
            root = File.Exists(path)
                ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject()
                : new JsonObject();
        }
        catch (JsonException)
        {
            // Keep a malformed user file untouched rather than replacing it with defaults.
            return;
        }
        if (root["areas"] is not JsonObject areas)
        {
            if (root.ContainsKey("areas")) return;
            areas = new JsonObject();
            root["areas"] = areas;
        }
        if (areas["octopus"] is not JsonObject area)
        {
            if (areas.ContainsKey("octopus")) return;
            area = new JsonObject();
            areas["octopus"] = area;
        }
        var current = area["maxAgents"] is JsonValue value && value.TryGetValue<int>(out var configured)
            ? configured
            : 0;
        if (current >= RpiHostMaxAgents)
        {
            return;
        }
        area["maxAgents"] = RpiHostMaxAgents;
        AtomicFile.WriteAllText(path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    internal static void AddRpiThinkingMetadata(JsonObject modelObj, ManagedModelSpec model, ProviderProtocol protocol)
    {
        var efforts = ModelEffortInference.ResolveEffectiveEfforts(model.Id, model.SupportedEfforts, protocol);
        if (efforts.Count == 0) return;

        modelObj["reasoning"] = true;
        var levels = new JsonArray();
        HashSet<string> seen = [with(StringComparer.OrdinalIgnoreCase)];
        if (seen.Add("off"))
        {
            levels.Add((JsonNode)"off");
        }
        foreach (var effort in efforts)
        {
            var mapped = string.Equals(effort, "none", StringComparison.OrdinalIgnoreCase) ? "off" : effort;
            if (seen.Add(mapped))
            {
                levels.Add((JsonNode)mapped);
            }
        }
        modelObj["supportedThinkingLevels"] = levels;
    }
}
