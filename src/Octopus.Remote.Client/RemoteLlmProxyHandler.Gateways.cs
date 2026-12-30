using System.Collections.Concurrent;
using System.Security.Cryptography;
using Octopus.Remote.Protocol;

namespace Octopus.Remote.Client;

public sealed partial class RemoteLlmProxyHandler
{
    private readonly ConcurrentDictionary<RemoteConnection, Action<LlmTunnelProviderMessage, RemoteConnection>> _inboundGateways = new();
    private readonly ConcurrentDictionary<RemoteConnection, byte> _outboundGateways = new();

    public Func<string, IReadOnlyList<LlmTunnelProviderMessage>>? GatewayCatalog { get; set; }
    public Func<string?>? GatewayPreference { get; set; }

    private IReadOnlyList<LlmTunnelProviderMessage> AvailableGateways(string deviceId) =>
        GatewayCatalog?.Invoke(deviceId) ?? [];

    private static LlmTunnelProviderMessage DescribeGateway(LlmTunnelProviderMessage source, string grantToken = "") => new()
    {
        GatewayAgentId = source.GatewayAgentId,
        DisplayName = source.DisplayName,
        Protocol = source.Protocol,
        Models = source.Models,
        AuthEnvPreference = source.AuthEnvPreference,
        EnableAutoModeServer = source.EnableAutoModeServer,
        GrantToken = grantToken,
    };

    LlmGatewayListMessage ILlmGatewayPublisher.ListGateways(string deviceId) => new()
    {
        Preference = GatewayPreference?.Invoke(),
        Gateways = [.. AvailableGateways(deviceId)
            .Where(static g => !string.IsNullOrWhiteSpace(g.GatewayAgentId))
            .Select(static g => DescribeGateway(g))],
    };

    LlmTunnelProviderMessage? ILlmGatewayPublisher.OpenGateway(string deviceId, string agentId)
    {
        if (string.IsNullOrWhiteSpace(agentId)) return null;
        var gateway = AvailableGateways(deviceId).FirstOrDefault(g => g.GatewayAgentId == agentId);
        if (gateway is null) return null;
        var providerId = GatewayPrefix + deviceId + ":" + agentId;
        lock (_storeGate)
        {
            var existing = _grants.Values.FirstOrDefault(g =>
                g.HostId == deviceId && g.ProviderId == providerId && g.GatewayProtocol == gateway.Protocol);
            if (existing is not null) return DescribeGateway(gateway, existing.Token);

            // Unlike legacy provider grants, gateway grants are scoped to this process and never written to disk.
            var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            _grants[token] = new GrantRecord(token, deviceId, providerId, gateway.Protocol);
            return DescribeGateway(gateway, token);
        }
    }

    async Task<LlmProxyOpenResultMessage> ILlmGatewayPublisher.ForwardAsync(
        RemoteConnection connection, LlmProxyOpenMessage request, CancellationToken cancellationToken)
    {
        // Register before the first await so the receive loop can reject unsolicited body frames.
        var key = (connection, request.Channel);
        if (request.HasBodyStream && !_incomingBodies.TryAdd(key, new IncomingBodyBuffer()))
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "This gateway stream is already in use.");
        }
        try
        {
            return await HandleOpenAsync(connection.Peer.DeviceId, connection, request, cancellationToken, gatewayOnly: true).ConfigureAwait(false);
        }
        finally
        {
            if (request.HasBodyStream) _incomingBodies.TryRemove(key, out _);
        }
    }

    void ILlmGatewayPublisher.Receive(RemoteConnection connection, FrameHeader header, ReadOnlyMemory<byte> payload)
    {
        var key = (connection, header.Channel);
        if (_incomingBodies.ContainsKey(key) || _rejectedChannels.ContainsKey(key)) OnFrame(connection, header, payload);
    }

    void ILlmGatewayPublisher.Cancel(RemoteConnection connection, uint channel) => CancelCall(connection, channel);

    void ILlmGatewayPublisher.Disconnect(RemoteConnection connection) => CleanupConnection(connection);

    public event Action? GatewaysChanged;

    // An inbound connection grants access only to the peer's advertised inference routes.
    // Never add this peer to the outbound host store or infer permission to control its workspace.
    public IReadOnlyList<(string Id, string Name)> InboundGateways =>
        [.. _inboundGateways.Keys.Where(static c => !c.Completion.IsCompleted)
            .DistinctBy(static c => c.Peer.DeviceId)
            .Select(static c => (c.Peer.DeviceId, c.PeerDescription.Name))];

    void ILlmGatewayPublisher.RegisterInbound(RemoteConnection connection, Action<LlmTunnelProviderMessage, RemoteConnection> bind)
    {
        if (connection.Completion.IsCompleted || Volatile.Read(ref _disposed) != 0) return;
        _inboundGateways[connection] = bind;
        GatewaysChanged?.Invoke();
    }

    void ILlmGatewayPublisher.RemoteGatewayChanged() => GatewaysChanged?.Invoke();

    private KeyValuePair<RemoteConnection, Action<LlmTunnelProviderMessage, RemoteConnection>> Inbound(string deviceId)
    {
        foreach (var entry in _inboundGateways)
        {
            if (!entry.Key.Completion.IsCompleted && entry.Key.Peer.DeviceId == deviceId) return entry;
        }
        throw new IOException("The device providing this gateway is disconnected.");
    }

    public async Task<LlmGatewayListMessage> ReadInboundGatewayCatalogAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        var result = await RemoteHostClient.ReadGatewayCatalogAsync(Inbound(deviceId).Key, cancellationToken).ConfigureAwait(false);
        result.Preference = null;
        return result;
    }

    public Task<LlmTunnelProviderMessage> OpenInboundGatewayAsync(string deviceId, string agentId, CancellationToken cancellationToken = default)
    {
        var (connection, bind) = Inbound(deviceId);
        return RemoteHostClient.OpenLlmGatewayAsync(connection, bind, agentId, cancellationToken);
    }

    private void AttachGateway(RemoteConnection connection)
    {
        var publisher = (ILlmGatewayPublisher)this;
        var json = RemoteJsonContext.Default;
        connection.Handle(RemoteMethods.LlmGatewayList, json.Nothing, json.LlmGatewayListMessage, (_, _) =>
        {
            var catalog = publisher.ListGateways(connection.Peer.DeviceId);
            catalog.Preference = null;
            return Task.FromResult(catalog);
        });
        connection.Handle(RemoteMethods.LlmGatewayOpen, json.LlmGatewayOpenMessage, json.LlmTunnelProviderMessage,
            (request, _) => Task.FromResult(publisher.OpenGateway(connection.Peer.DeviceId, request.AgentId)
                ?? throw new RemoteException(RemoteMethods.NotAllowed, "The agent gateway is unavailable.")));
        connection.On(RemoteMethods.LlmGatewayChanged, json.Nothing, _ => publisher.RemoteGatewayChanged());
        _outboundGateways.TryAdd(connection, 0);
        _ = NotifyGatewayChangedAsync(connection);
    }

    // Only local policy changes trigger a broadcast. A remote notification invalidates UI caches without echoing it.
    public void NotifyGatewayChanged()
    {
        foreach (var connection in _outboundGateways.Keys) _ = NotifyGatewayChangedAsync(connection);
        foreach (var connection in _inboundGateways.Keys) _ = NotifyGatewayChangedAsync(connection);
    }

    private static async Task NotifyGatewayChangedAsync(RemoteConnection connection)
    {
        try
        {
            await connection.NotifyAsync(RemoteMethods.LlmGatewayChanged, new Nothing(), RemoteJsonContext.Default.Nothing).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // Reconnecting peers exchange the current catalog again.
        }
    }
}
