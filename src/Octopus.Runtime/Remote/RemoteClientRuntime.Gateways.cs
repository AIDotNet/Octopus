using System.Collections.Concurrent;
using Octopus.Agents.Providers;
using Octopus.Core.Agents;
using Octopus.Remote.Protocol;

namespace Octopus.App.Remote;

public sealed record RemoteGatewayDevice(
    string Id, string Name, bool Online, string? Preference, IReadOnlyList<string> AgentIds, bool UsesThisComputer);

public sealed partial class RemoteClientRuntime
{
    private readonly ConcurrentDictionary<string, LlmGatewayListMessage> _gatewayCatalogs = new(StringComparer.Ordinal);

    public event Action? GatewaysChanged;

    private void OnLocalGatewayChanged(object? sender, EventArgs args) => LlmProxy?.NotifyGatewayChanged();

    private void OnGatewayCatalogChanged()
    {
        // An inbound gateway is usable without granting the other device reverse control of this computer.
        _gatewayCatalogs.Clear();
        GatewaysChanged?.Invoke();
        _ = GetGatewayDevicesAsync(CancellationToken.None);
    }

    public IReadOnlyList<ManagedModelSpec> GatewayModels(string deviceId, string agentId) =>
        _gatewayCatalogs.TryGetValue(deviceId, out var catalog)
            && catalog.Gateways.Find(g => g.GatewayAgentId == agentId) is { } offer
                ? ToGatewayModels(offer) : [];

    // The host still resolves the final binding against its project and team policies at creation time.
    public IReadOnlyList<ManagedModelSpec> DispatchModels(string deviceId, AgentMessage agent)
    {
        if (!string.IsNullOrWhiteSpace(agent.DefaultBackend) || LlmProxy is null
            || ClientOf(deviceId)?.SupportsLlmGateway != true)
        {
            return [];
        }
        var preference = _gatewayCatalogs.GetValueOrDefault(deviceId)?.Preference;
        if (preference != "auto" && preference != LocalDeviceId) return [];
        var offer = LlmProxy.GatewayCatalog?.Invoke(deviceId).FirstOrDefault(g => g.GatewayAgentId == agent.Id);
        return offer is null ? [] : ToGatewayModels(offer);
    }

    private void OnGatewayPeerChanged(string id)
    {
        if (!IsRefreshingAgents(id)) _ = ReadGatewayDeviceAsync(id, CancellationToken.None);
    }

    // This is a capability projection. Never send provider configuration, upstream addresses or account details.
    internal static IReadOnlyList<LlmTunnelProviderMessage> SharedRoutes(AgentGatewayService gateways, string deviceId)
    {
        var result = new List<LlmTunnelProviderMessage>();
        foreach (var route in gateways.Policies)
        {
            if (!route.Enabled || !gateways.CanShareWith(route.AgentId, deviceId)) continue;
            var models = gateways.Models(route.AgentId, remote: true, deviceId: deviceId);
            // An authorized but temporarily empty route must block inheritance instead of silently using a local account.
            result.Add(new LlmTunnelProviderMessage
            {
                GatewayAgentId = route.AgentId,
                DisplayName = "Octopus Gateway",
                Protocol = ProviderProtocolNames.ToConfigName(route.Protocol),
                AuthEnvPreference = route.Protocol == ProviderProtocol.Anthropic ? "ANTHROPIC_AUTH_TOKEN" : null,
                Models = [.. models.Select(static m => new LlmTunnelModelMessage
                {
                    Id = m.Id,
                    DisplayName = m.DisplayName,
                    Tier = m.Tier.ToString(),
                    SupportedEfforts = m.SupportedEfforts is { Count: > 0 } ? [.. m.SupportedEfforts] : null,
                })],
            });
        }
        return result;
    }

    public async Task<IReadOnlyList<RemoteGatewayDevice>> GetGatewayDevicesAsync(CancellationToken cancellationToken)
    {
        var devices = Hosts.Peers.Select(static p => p.Id)
            .Concat(LlmProxy?.InboundGateways.Select(static p => p.Id) ?? [])
            .Distinct(StringComparer.Ordinal);
        return await Task.WhenAll(devices.Select(id => ReadGatewayDeviceAsync(id, cancellationToken))).ConfigureAwait(false);
    }

    private async Task<RemoteGatewayDevice> ReadGatewayDeviceAsync(string id, CancellationToken cancellationToken)
    {
        var name = HostName(id);
        var client = ClientOf(id);
        var inbound = LlmProxy?.InboundGateways.FirstOrDefault(p => p.Id == id).Name;
        if (client is { SupportsLlmGateway: true } || inbound is not null)
        {
            try
            {
                var outbound = client is { SupportsLlmGateway: true };
                var catalog = client is { SupportsLlmGateway: true }
                    ? await client.ReadGatewayCatalogAsync(cancellationToken).ConfigureAwait(false)
                    : await (LlmProxy ?? throw new InvalidOperationException()).ReadInboundGatewayCatalogAsync(id, cancellationToken).ConfigureAwait(false);
                if (client == ClientOf(id))
                {
                    _gatewayCatalogs[id] = catalog;
                    var preference = outbound && client?.SupportsHostSettings == true ? catalog.Preference : null;
                    return new RemoteGatewayDevice(id, inbound ?? name, true, preference,
                        [.. catalog.Gateways.Where(static o => o.Models.Count > 0).Select(static o => o.GatewayAgentId).OfType<string>()],
                        preference is not null && preference == LocalDeviceId);
                }
            }
            catch (Exception e) when (e is IOException or RemoteException or TimeoutException or ObjectDisposedException
                || (e is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                // A disconnected peer must not hide the gateway choices on the other devices.
            }
        }
        _gatewayCatalogs.TryRemove(id, out _);
        return new RemoteGatewayDevice(id, name, false, null, [], false);
    }

    public async Task SetGatewayDefaultAsync(string hostId, bool useThisComputer, CancellationToken cancellationToken)
    {
        if (ClientOf(hostId) is not { SupportsLlmGateway: true, SupportsHostSettings: true } client)
        {
            throw new InvalidOperationException("The selected host does not support gateway preferences or is offline.");
        }

        var preference = useThisComputer ? (await _localIdentity.GetAsync().ConfigureAwait(false)).Id : "auto";
        var saved = await client.UpdateHostSettingsAsync(
            new UpdateHostSettingsMessage { GatewayPreference = preference }, cancellationToken).ConfigureAwait(false);
        if (saved.GatewayPreference != preference) throw new InvalidOperationException("The gateway preference was not applied.");
    }

    public async Task<AgentGatewayEndpoint?> OpenAsync(string deviceId, string agentId, CancellationToken cancellationToken)
    {
        if (deviceId == "auto") return null;
        LlmTunnelProviderMessage offer;
        if (ClientOf(deviceId) is not { SupportsLlmGateway: true }
            && LlmProxy is { } proxy && proxy.InboundGateways.Any(peer => peer.Id == deviceId))
        {
            offer = await proxy.OpenInboundGatewayAsync(deviceId, agentId, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            if (Hosts.Find(deviceId) is null) throw new InvalidOperationException("The configured gateway is not paired.");
            var client = ClientOf(deviceId) ?? await ConnectAsync(deviceId).WaitAsync(cancellationToken).ConfigureAwait(false);
            if (!client.SupportsLlmGateway) throw new InvalidOperationException("The selected host does not support shared gateways.");
            offer = await client.OpenLlmGatewayAsync(agentId, cancellationToken).ConfigureAwait(false);
        }
        if (!string.Equals(offer.GatewayAgentId, agentId, StringComparison.Ordinal)
            || offer.GatewayDeviceId != deviceId || offer.Models.Count == 0 || string.IsNullOrWhiteSpace(offer.GrantToken)
            || string.IsNullOrWhiteSpace(offer.LoopbackBaseUrl)
            || !ProviderProtocolNames.TryParseConfigName(offer.Protocol, out var protocol))
        {
            throw new InvalidOperationException("The selected gateway did not provide a compatible route.");
        }

        var url = offer.LoopbackBaseUrl;
        if (protocol is ProviderProtocol.OpenAIChat or ProviderProtocol.OpenAIResponses) url += "/v1";
        return new AgentGatewayEndpoint(url, "oct-tunnel-" + offer.GrantToken, protocol, ToGatewayModels(offer), ConnectionLease.Instance);
    }

    internal static List<ManagedModelSpec> ToGatewayModels(LlmTunnelProviderMessage tunnel) =>
    [
        .. tunnel.Models.Select(static m => new ManagedModelSpec
        {
            Id = m.Id,
            DisplayName = m.DisplayName,
            Enabled = true,
            Tier = Enum.TryParse<ModelSlotTier>(m.Tier, ignoreCase: true, out var tier) ? tier : ModelSlotTier.None,
            SupportedEfforts = m.SupportedEfforts is { Count: > 0 } ? [.. m.SupportedEfforts] : null,
        }),
    ];

    // The loopback proxy belongs to the authenticated connection and is shared by simultaneous sessions.
    private sealed class ConnectionLease : IDisposable
    {
        public static readonly ConnectionLease Instance = new();
        public void Dispose() { }
    }
}
