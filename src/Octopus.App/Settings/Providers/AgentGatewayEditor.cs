using AwA.Arc;
using Octopus.Agents.Providers;
using Octopus.App.Localization;
using Octopus.App.Remote;
using Octopus.Core.Agents;

namespace Octopus.App.Settings.Providers;

internal static class AgentGatewayEditor
{
    internal static AppLangResourceKind SessionLabel(AgentDefinition agent) => agent.ProviderSupport switch
    {
        { TerminalOnly: true } => AppLangResourceKind.GatewayTerminalSession,
        { Strategy: ProviderMaterializeStrategies.DevinModelsOverlay } => AppLangResourceKind.GatewayDevinSession,
        _ => AppLangResourceKind.GatewaySession,
    };

    internal static List<ProviderProtocol> Protocols(AgentDefinition agent)
    {
        var protocols = new List<ProviderProtocol>();
        var declared = (agent.ProviderSupport?.Protocols ?? []).Concat(agent.ProviderTakeover?.Protocols ?? []);
        foreach (var name in declared)
        {
            if (ProviderProtocolNames.TryParseConfigName(name, out var protocol) && !protocols.Contains(protocol)
                && (ManagedClientConfiguration.Supports(agent, protocol) || CanWriteNative(agent, protocol)))
            {
                protocols.Add(protocol);
            }
        }
        return protocols;
    }

    internal static bool CanWriteNative(AgentDefinition agent, ProviderProtocol protocol) =>
        !agent.IsCustom && agent.Origin is null && agent.ProviderTakeover?.Supports(protocol) == true;

    internal static bool Compatible(ModelProviderRecord provider, ProviderProtocol protocol) =>
        provider.Enabled && !TeamProviderIds.IsTeamProvider(provider.Id) && provider.SupportsProtocol(protocol)
        && provider.Models.Any(m => m.Enabled && !string.IsNullOrWhiteSpace(m.Id) && m.SupportsProtocol(protocol));

    internal static AgentGatewayPolicy Create(AgentDefinition agent, IReadOnlyList<ModelProviderRecord> providers)
    {
        var protocols = Protocols(agent);
        var selected = protocols.FirstOrDefault(proto => providers.Any(p => Compatible(p, proto)), protocols.Count > 0 ? protocols[0] : default);
        return new(agent.Id, false, selected, []);
    }

    internal static AgentGatewayPolicy Move(AgentGatewayPolicy policy, int index, int delta)
    {
        var ids = policy.ProviderIds.ToList();
        var to = index + delta;
        if (index < 0 || index >= ids.Count || to < 0 || to >= ids.Count) return policy;
        var moved = ids[index];
        ids.RemoveAt(index);
        ids.Insert(to, moved);
        return policy with { ProviderIds = ids };
    }

    internal static AgentGatewayPolicy AllowDevice(AgentGatewayPolicy policy, string id, bool allow)
    {
        var selected = new HashSet<string>(policy.AllowedDeviceIds ?? [], StringComparer.Ordinal);
        if (allow) selected.Add(id);
        else selected.Remove(id);
        return policy with { AllowedDeviceIds = [.. selected] };
    }

    internal static List<SelectOption> Sources(string preference, IReadOnlyList<RemoteGatewayDevice> devices)
    {
        var options = new List<SelectOption>
        {
            new("auto", AppLangResources.Get(AppLangResourceKind.GatewayAuto)),
            new("local", AppLangResources.Get(AppLangResourceKind.GatewayLocal)),
            new("native", AppLangResources.Get(AppLangResourceKind.GatewayNative)),
        };
        foreach (var device in devices.Where(d => (d.Online && d.AgentIds.Count > 0) || d.Id == preference))
        {
            options.Add(new(device.Id, device.Online ? device.Name : AppLangResources.Format(AppLangResourceKind.GatewayOffline, device.Name)));
        }
        if (preference is not ("auto" or "local" or "native") && !devices.Any(d => d.Id == preference))
        {
            options.Add(new(preference, AppLangResources.Get(AppLangResourceKind.GatewayUnavailable)));
        }

        return options;
    }

    internal static string Summary(AgentGatewayService? gateway, string agentId, IReadOnlyList<RemoteGatewayDevice> devices)
    {
        var preference = gateway?.Preference ?? "auto";
        var local = gateway?.Models(agentId).Count > 0;
        var selectedUnavailable = preference switch
        {
            "auto" => !local && gateway?.Find(agentId)?.Enabled == true,
            "native" => false,
            "local" => !local,
            _ => !devices.Any(d => d.Id == preference && d.Online && d.AgentIds.Contains(agentId)),
        };
        var names = new List<string>();
        if (local) names.Add(AppLangResources.Get(AppLangResourceKind.GatewayLocal));
        names.AddRange(devices.Where(d => d.Online && d.AgentIds.Contains(agentId)).Select(d => d.Name));
        if (names.Count == 0)
        {
            return AppLangResources.Get(selectedUnavailable ? AppLangResourceKind.GatewayUnavailable : AppLangResourceKind.GatewayNoRoute);
        }

        var sources = AppLangResources.Format(AppLangResourceKind.GatewaySources, string.Join(" · ", names));
        return selectedUnavailable ? $"{AppLangResources.Get(AppLangResourceKind.GatewayUnavailable)} · {sources}" : sources;
    }
}
