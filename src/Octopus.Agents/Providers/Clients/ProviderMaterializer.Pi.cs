using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Agents.Providers.Takeover.Editing;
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
        var usesDollarPrefixedApiKeyEnv = isRpi || definition.Id == "kimchi" || string.Equals(definition.Id, "pi", StringComparison.OrdinalIgnoreCase);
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
            ["apiKey"] = isRpi && definition.Acp?.UsesSharedHost == true && !string.IsNullOrEmpty(apiKey)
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
        if (string.Equals(definition.Id, "omp", StringComparison.OrdinalIgnoreCase))
        {
            // omp reads only models.yml once it exists: it migrates a missing models.yml from models.json
            // on first launch, then keeps using that snapshot (including its baseUrl) until the file changes.
            // Leaving only models.json pins omp to the gateway port it saw on its first launch.
            var modelsYamlPath = Path.Combine(isolatedDir, "models.yml");
            var modelsYaml = File.Exists(modelsYamlPath) ? File.ReadAllText(modelsYamlPath) : "";
            var updated = new YamlEditor(modelsYaml).SetRaw("providers." + OpenCodeProviderId, providerObj.ToJsonString()).Text;
            AtomicFile.WriteAllText(modelsYamlPath, updated);
        }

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
        if (!string.IsNullOrEmpty(apiKey))
        {
            env[ProviderKeyEnvName] = apiKey;
        }

        var unsets = cap.UnsetEnv.Where(k => !env.ContainsKey(k)).ToList();
        var prefix = string.IsNullOrWhiteSpace(cap.ModelPrefix) ? $"{OpenCodeProviderId}/" : cap.ModelPrefix;
        return new ProviderMaterialization(env, unsets, prefix, isolatedDir);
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
