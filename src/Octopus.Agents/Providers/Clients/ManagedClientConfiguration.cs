using System.Collections.ObjectModel;
using Octopus.Core.Agents;

namespace Octopus.Agents.Providers;

/// <summary>Only this overlay is authoritative over shell, agent profile and launch environment settings.</summary>
public sealed class ManagedClientEnvironment(IReadOnlyDictionary<string, string> values, string? defaultModel = null)
    : ReadOnlyDictionary<string, string>(new Dictionary<string, string>(values, StringComparer.Ordinal))
{
    public string? DefaultModel { get; } = defaultModel;

    // Edition-specific providers must launch the same executable that accepted the model configuration.
    public string? ValidatedExecutable { get; internal set; }

    public void Apply(Dictionary<string, string> target, IReadOnlyList<string>? unset)
    {
        foreach (var name in unset ?? []) target.Remove(name);
        foreach (var (name, value) in this)
        {
            target[name] = name is ProviderMaterializer.OpenCodeConfigContentEnv or ProviderMaterializer.MiMoConfigContentEnv
                or ProviderMaterializer.KiloConfigContentEnv && target.TryGetValue(name, out var previous)
                ? ProviderMaterializer.MergeOpenCodeConfigJson(previous, value) : value;
        }
    }
}

public static class ManagedClientConfiguration
{
    public static bool Supports(AgentDefinition definition, ModelProviderRecord provider) =>
        TryResolveProtocol(definition, provider, out _);

    public static bool TryResolveProtocol(AgentDefinition definition, ModelProviderRecord provider, out ProviderProtocol protocol)
    {
        if (definition.ProviderSupport is { Protocols.Count: > 0 } cap)
        {
            foreach (var raw in cap.Protocols)
            {
                if (ProviderProtocolNames.TryParseConfigName(raw, out var candidate)
                    && provider.SupportsProtocol(candidate)
                    && Supports(definition, candidate))
                {
                    protocol = candidate;
                    return true;
                }
            }
        }

        protocol = provider.Protocol;
        return false;
    }

    public static bool Supports(AgentDefinition definition, ProviderProtocol protocol)
    {
        if (definition.ProviderSupport is not { } cap || !cap.SupportsProtocol(protocol)) return false;
        if (cap.Strategy == ProviderMaterializeStrategies.CodexHomeOverlay) return protocol == ProviderProtocol.OpenAIResponses;
        if (cap.Strategy is ProviderMaterializeStrategies.OpenCodeConfigOverlay or ProviderMaterializeStrategies.PiAgentDirOverlay
            or ProviderMaterializeStrategies.KimiHomeOverlay or ProviderMaterializeStrategies.VibeHomeOverlay
            or ProviderMaterializeStrategies.CrushConfigOverlay or ProviderMaterializeStrategies.GrokHomeOverlay
            or ProviderMaterializeStrategies.NanocoderEnvOverlay or ProviderMaterializeStrategies.ContinueConfigOverlay
            or ProviderMaterializeStrategies.VtCodeConfigOverlay or ProviderMaterializeStrategies.MinimaxDataDirOverlay
            or ProviderMaterializeStrategies.DeepSeekHarnessHomeOverlay
            or ProviderMaterializeStrategies.MiMoConfigOverlay or ProviderMaterializeStrategies.MuseConfigOverlay
            or ProviderMaterializeStrategies.DroidConfigOverlay or ProviderMaterializeStrategies.KiloConfigOverlay
            or ProviderMaterializeStrategies.JunieHomeOverlay or ProviderMaterializeStrategies.KimchiAgentDirOverlay
            or ProviderMaterializeStrategies.StakpakConfigOverlay or ProviderMaterializeStrategies.HarnConfigOverlay
            or ProviderMaterializeStrategies.CrowConfigOverlay or ProviderMaterializeStrategies.MinionConfigOverlay
            or ProviderMaterializeStrategies.DimConfigOverlay or ProviderMaterializeStrategies.FastAgentConfigOverlay
            or ProviderMaterializeStrategies.DevinModelsOverlay)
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
        string clientUrl, string token, string? model, bool forceIsolation, ProviderProtocol? resolvedProtocol = null)
    {
        var protocol = resolvedProtocol ?? (TryResolveProtocol(agent, provider, out var matched) ? matched : provider.Protocol);
        if (!Supports(agent, protocol)) throw new InvalidOperationException("This agent cannot use the selected model API.");
        var projected = provider.WithProtocolView(protocol);
        // Only model metadata enters the client adapter. Upstream auth headers must never reach a config file.
        var client = new ModelProviderRecord
        {
            Id = projected.Id,
            Name = projected.Name,
            Protocol = protocol,
            BaseUrl = clientUrl,
            AuthEnvPreference = projected.AuthEnvPreference,
            // Claude watches native settings.json and can replace a running session's process credentials
            // when a takeover starts later. Letta's local runtime also reads persisted provider settings.
            IsolateConfigDir = forceIsolation || agent.Id is "claude" or "letta" || projected.IsolateConfigDir,
            EnableAutoModeServer = projected.EnableAutoModeServer,
            Models = projected.Models,
        };
        if (protocol is ProviderProtocol.Gemini or ProviderProtocol.GeminiOfficialKey
            && agent.ProviderSupport?.Strategy is ProviderMaterializeStrategies.OpenCodeConfigOverlay or ProviderMaterializeStrategies.PiAgentDirOverlay
                or ProviderMaterializeStrategies.MinimaxDataDirOverlay or ProviderMaterializeStrategies.DeepSeekHarnessHomeOverlay
                or ProviderMaterializeStrategies.MiMoConfigOverlay or ProviderMaterializeStrategies.KiloConfigOverlay
                or ProviderMaterializeStrategies.KimchiAgentDirOverlay
            && !clientUrl.EndsWith("/v1beta", StringComparison.OrdinalIgnoreCase))
        {
            client.BaseUrl = clientUrl.TrimEnd('/') + "/v1beta";
        }
        var result = materializer.MaterializeClient(agent, client, token, model, null, null,
            officialOpenAi: ProviderMaterializer.IsOfficialOpenAiEndpoint(ProviderRoute.BaseUrl(projected)));
        return result with { Environment = new ManagedClientEnvironment(result.Environment, model) };
    }
}
