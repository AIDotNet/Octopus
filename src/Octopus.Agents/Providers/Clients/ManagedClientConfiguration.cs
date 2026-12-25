using System.Collections.ObjectModel;
using Octopus.Core.Agents;

namespace Octopus.Agents.Providers;

/// <summary>Only this overlay is authoritative over shell, agent profile and launch environment settings.</summary>
public sealed class ManagedClientEnvironment(IReadOnlyDictionary<string, string> values, string? defaultModel = null)
    : ReadOnlyDictionary<string, string>(new Dictionary<string, string>(values, StringComparer.Ordinal))
{
    public string? DefaultModel { get; } = defaultModel;

    public void Apply(Dictionary<string, string> target, IReadOnlyList<string>? unset)
    {
        foreach (var name in unset ?? []) target.Remove(name);
        foreach (var (name, value) in this)
        {
            target[name] = name == ProviderMaterializer.OpenCodeConfigContentEnv && target.TryGetValue(name, out var previous)
                ? ProviderMaterializer.MergeOpenCodeConfigJson(previous, value) : value;
        }
    }
}

public static class ManagedClientConfiguration
{
    public static bool Supports(AgentDefinition definition, ProviderProtocol protocol)
    {
        if (definition.ProviderSupport is not { } cap || !cap.SupportsProtocol(protocol)) return false;
        if (cap.Strategy == ProviderMaterializeStrategies.CodexHomeOverlay) return protocol == ProviderProtocol.OpenAIResponses;
        if (cap.Strategy is ProviderMaterializeStrategies.OpenCodeConfigOverlay or ProviderMaterializeStrategies.PiAgentDirOverlay
            or ProviderMaterializeStrategies.KimiHomeOverlay or ProviderMaterializeStrategies.VibeHomeOverlay
            or ProviderMaterializeStrategies.CrushConfigOverlay or ProviderMaterializeStrategies.GrokHomeOverlay
            or ProviderMaterializeStrategies.NanocoderEnvOverlay or ProviderMaterializeStrategies.ContinueConfigOverlay
            or ProviderMaterializeStrategies.VtCodeConfigOverlay or ProviderMaterializeStrategies.MinimaxDataDirOverlay
            or ProviderMaterializeStrategies.DeepSeekHarnessHomeOverlay)
        {
            return true;
        }
        if (cap.Strategy != ProviderMaterializeStrategies.Env) return false;
        var name = ProviderProtocolNames.ToConfigName(protocol);
        return (!string.IsNullOrWhiteSpace(cap.BaseUrlEnv) || Has(cap.ProtocolBaseUrlEnvs, name))
            && (!string.IsNullOrWhiteSpace(cap.ApiKeyEnv) || Has(cap.ProtocolApiKeyEnvs, name));

        static bool Has(Dictionary<string, string>? map, string name) => map?.Any(pair =>
            string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(pair.Value)) == true;
    }

    internal static ProviderMaterialization Create(
        ProviderMaterializer materializer, AgentDefinition agent, ModelProviderRecord provider,
        string clientUrl, string token, string? model, bool forceIsolation)
    {
        if (!Supports(agent, provider.Protocol)) throw new InvalidOperationException("This agent cannot use the selected model API.");
        // Only model metadata enters the client adapter. Upstream auth headers must never reach a config file.
        var client = new ModelProviderRecord
        {
            Id = provider.Id,
            Name = provider.Name,
            Protocol = provider.Protocol,
            BaseUrl = clientUrl,
            AuthEnvPreference = provider.AuthEnvPreference,
            // Claude watches native settings.json and can replace a running session's process credentials
            // when a takeover starts later. Isolate managed launches even before the first takeover.
            IsolateConfigDir = forceIsolation || agent.Id == "claude" || provider.IsolateConfigDir,
            EnableAutoModeServer = provider.EnableAutoModeServer,
            Models = provider.Models,
        };
        if (provider.Protocol is ProviderProtocol.Gemini or ProviderProtocol.GeminiOfficialKey
            && agent.ProviderSupport?.Strategy is ProviderMaterializeStrategies.OpenCodeConfigOverlay or ProviderMaterializeStrategies.PiAgentDirOverlay
                or ProviderMaterializeStrategies.MinimaxDataDirOverlay or ProviderMaterializeStrategies.DeepSeekHarnessHomeOverlay
            && !clientUrl.EndsWith("/v1beta", StringComparison.OrdinalIgnoreCase))
        {
            client.BaseUrl = clientUrl.TrimEnd('/') + "/v1beta";
        }
        var result = materializer.MaterializeClient(agent, client, token, model, null, null,
            officialOpenAi: ProviderMaterializer.IsOfficialOpenAiEndpoint(ProviderRoute.BaseUrl(provider)));
        return result with { Environment = new ManagedClientEnvironment(result.Environment, model) };
    }
}
