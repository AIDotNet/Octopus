using System.Text.Json.Nodes;
using Octopus.Core.Agents;
using Octopus.Storage;

namespace Octopus.Agents.Providers;

public sealed partial class ProviderMaterializer
{
    public const string KiloConfigContentEnv = "KILO_CONFIG_CONTENT";

    private ProviderMaterialization MaterializeCommunity(
        AgentDefinition definition, AgentProviderCapability cap, ModelProviderRecord provider,
        string? apiKey, string? selectedModelId, string effectiveBaseUrl, string dirKey)
    {
        var models = ResolveEffectiveModels(provider, selectedModelId);
        if (models.Count == 0) throw new InvalidOperationException($"Select a model for {definition.Name}.");
        var model = models[0];
        if (cap.Strategy == ProviderMaterializeStrategies.KiloConfigOverlay)
        {
            var overlay = MaterializeOpenCodeOverlay(cap, provider, apiKey, model.Id, effectiveBaseUrl);
            var config = JsonNode.Parse(overlay.Environment[OpenCodeConfigContentEnv])?.AsObject()
                ?? throw new InvalidOperationException("Missing Kilo configuration.");
            config["enabled_providers"] = new JsonArray(OpenCodeProviderId);
            var kiloEnv = new Dictionary<string, string>(overlay.Environment, StringComparer.Ordinal)
            {
                [KiloConfigContentEnv] = config.ToJsonString(),
            };
            kiloEnv.Remove(OpenCodeConfigContentEnv);
            return overlay with { Environment = kiloEnv };
        }

        var directory = Path.Combine(_paths.DataDirectory, "provider-homes", definition.Id, dirKey);
        EnsurePrivateDirectory(directory);
        return cap.Strategy switch
        {
            ProviderMaterializeStrategies.JunieHomeOverlay =>
                MaterializeJunie(cap, provider.Protocol, apiKey, model, effectiveBaseUrl, directory),
            ProviderMaterializeStrategies.KimchiAgentDirOverlay =>
                MaterializeKimchi(definition, cap, provider, apiKey, model, effectiveBaseUrl, dirKey, directory),
            ProviderMaterializeStrategies.StakpakConfigOverlay =>
                MaterializeStakpak(cap, provider.Protocol, apiKey, model, effectiveBaseUrl, directory),
            ProviderMaterializeStrategies.HarnConfigOverlay =>
                MaterializeHarn(cap, provider.Protocol, apiKey, model, effectiveBaseUrl, directory),
            ProviderMaterializeStrategies.FastAgentConfigOverlay =>
                MaterializeFastAgent(cap, provider.Protocol, apiKey, model, effectiveBaseUrl, directory),
            _ => throw new InvalidOperationException($"Unsupported provider configuration for {definition.Name}."),
        };
    }

    private static ProviderMaterialization MaterializeJunie(
        AgentProviderCapability cap, ProviderProtocol protocol, string? apiKey, ManagedModelSpec model, string baseUrl, string directory)
    {
        // Junie expects the complete request URL and selects a profile by filename, independently of the upstream model id.
        var (format, path) = protocol switch
        {
            ProviderProtocol.OpenAIChat => ("OpenAICompletion", "/chat/completions"),
            ProviderProtocol.OpenAIResponses => ("OpenAIResponses", "/responses"),
            ProviderProtocol.Anthropic => ("Anthropic", "/v1/messages"),
            _ => throw new InvalidOperationException("Unsupported Junie model API."),
        };
        var profile = new JsonObject
        {
            ["id"] = model.Id,
            ["displayName"] = model.EffectiveLabel,
            ["providerName"] = "Octopus",
            ["apiType"] = format,
            ["baseUrl"] = baseUrl + path,
        };
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["JUNIE_HOME"] = directory,
            ["JUNIE_MODEL"] = "custom:octopus",
        };
        if (!string.IsNullOrEmpty(apiKey))
        {
            profile["apiKey"] = "${" + ProviderKeyEnvName + "}";
            env[ProviderKeyEnvName] = apiKey;
        }
        if (model.ContextWindow is int context and > 0) profile["maxContextLength"] = context;
        AtomicFile.WriteAllText(Path.Combine(directory, "models", "octopus.json"), profile.ToJsonString());
        return new ProviderMaterialization(env, cap.UnsetEnv, IsolatedConfigDir: directory);
    }

    private ProviderMaterialization MaterializeKimchi(
        AgentDefinition definition, AgentProviderCapability cap, ModelProviderRecord provider, string? apiKey,
        ManagedModelSpec model, string baseUrl, string dirKey, string directory)
    {
        var overlay = MaterializePiAgentDir(definition, cap, provider, apiKey, baseUrl, dirKey);
        var settings = new JsonObject { ["defaultProvider"] = OpenCodeProviderId, ["defaultModel"] = model.Id };
        AtomicFile.WriteAllText(Path.Combine(directory, "settings.json"), settings.ToJsonString());
        // The startup selector pins the first CLI session. The ACP session factory reads the Pi defaults.
        var env = new Dictionary<string, string>(overlay.Environment, StringComparer.Ordinal)
        {
            ["KIMCHI_START_MODEL"] = OpenCodeProviderId + "/" + model.Id,
        };
        return overlay with { Environment = env };
    }

    private static ProviderMaterialization MaterializeStakpak(
        AgentProviderCapability cap, ProviderProtocol protocol, string? apiKey, ManagedModelSpec model, string baseUrl, string directory)
    {
        // Stakpak uses the Gemini credential name for a provider registered as "google".
        var (provider, selector, key, endpoint) = protocol switch
        {
            ProviderProtocol.OpenAIChat => ("openai", "openai", "OPENAI_API_KEY", baseUrl),
            ProviderProtocol.Anthropic => ("anthropic", "anthropic", "ANTHROPIC_API_KEY", baseUrl + "/v1/"),
            ProviderProtocol.Gemini or ProviderProtocol.GeminiOfficialKey => ("gemini", "google", "GEMINI_API_KEY", baseUrl + "/v1beta/"),
            _ => throw new InvalidOperationException("Unsupported Stakpak model API."),
        };
        var configPath = Path.Combine(directory, "config.toml");
        AtomicFile.WriteAllText(configPath, $"""
            [profiles.octopus]
            provider = "local"
            model = "{selector}/{EscapeToml(model.Id)}"

            [profiles.octopus.providers.{provider}]
            type = "{provider}"
            api_endpoint = "{EscapeToml(endpoint)}"

            [settings]
            """);
        var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["STAKPAK_PROFILE"] = "octopus" };
        if (!string.IsNullOrEmpty(apiKey)) env[key] = apiKey;
        var unset = cap.UnsetEnv.Where(k => !env.ContainsKey(k)).ToList();
        return new ProviderMaterialization(env, unset, IsolatedConfigDir: directory, ExtraArgs: ["--config", configPath]);
    }

    private static ProviderMaterialization MaterializeHarn(
        AgentProviderCapability cap, ProviderProtocol protocol, string? apiKey, ManagedModelSpec model, string baseUrl, string directory)
    {
        // Keep Harn's embedded adapter and authentication format. Its built-in "local" provider does not send credentials.
        var (provider, endpoint) = protocol switch
        {
            ProviderProtocol.OpenAIChat => ("openai", baseUrl),
            ProviderProtocol.Anthropic => ("anthropic", baseUrl + "/v1"),
            _ => throw new InvalidOperationException("Unsupported Harn model API."),
        };
        var path = Path.Combine(directory, "providers.toml");
        AtomicFile.WriteAllText(path, $"""
            default_provider = "{provider}"
            [providers.{provider}]
            base_url = "{EscapeToml(endpoint)}"
            auth_env = "{ProviderKeyEnvName}"
            """);
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["HARN_PROVIDERS_CONFIG"] = path,
            ["HARN_LLM_PROVIDER"] = provider,
            ["HARN_LLM_MODEL"] = model.Id,
        };
        if (!string.IsNullOrEmpty(apiKey)) env[ProviderKeyEnvName] = apiKey;
        return new ProviderMaterialization(env, cap.UnsetEnv, IsolatedConfigDir: directory);
    }

    private static ProviderMaterialization MaterializeFastAgent(
        AgentProviderCapability cap, ProviderProtocol protocol, string? apiKey, ManagedModelSpec model, string baseUrl, string directory)
    {
        var provider = protocol switch
        {
            ProviderProtocol.OpenAIChat => "openai",
            ProviderProtocol.OpenAIResponses => "responses",
            ProviderProtocol.Anthropic => "anthropic",
            _ => throw new InvalidOperationException("Unsupported fast-agent model API."),
        };
        var key = protocol == ProviderProtocol.Anthropic ? "ANTHROPIC_API_KEY" : "OPENAI_API_KEY";
        var url = protocol == ProviderProtocol.Anthropic ? "ANTHROPIC_BASE_URL" : "OPENAI_BASE_URL";
        var modelName = provider + "." + model.Id;
        // A project YAML file normally wins over FAST_AGENT_MODEL. An explicit home is searched first.
        var config = new JsonObject
        {
            ["default_model"] = modelName,
            [provider] = new JsonObject { ["base_url"] = baseUrl },
        };
        AtomicFile.WriteAllText(Path.Combine(directory, "fast-agent.yaml"), config.ToJsonString());
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["FAST_AGENT_HOME"] = directory,
            ["FAST_AGENT_MODEL"] = modelName,
            [url] = baseUrl,
        };
        if (!string.IsNullOrEmpty(apiKey)) env[key] = apiKey;
        var unset = cap.UnsetEnv.Where(k => !env.ContainsKey(k)).ToList();
        return new ProviderMaterialization(env, unset, provider + ".", directory);
    }
}
