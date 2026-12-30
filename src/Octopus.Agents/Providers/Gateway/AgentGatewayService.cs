using System.Text.Json;
using System.Text.Json.Serialization;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Storage;

namespace Octopus.Agents.Providers;

public sealed record AgentGatewayPolicy(
    string AgentId, bool Enabled, ProviderProtocol Protocol, IReadOnlyList<string> ProviderIds,
    bool AllowRemote = false, string[]? AllowedDeviceIds = null)
{
    internal bool Allows(string? deviceId) => Enabled && AllowRemote
        && (AllowedDeviceIds is null || (!string.IsNullOrWhiteSpace(deviceId) && AllowedDeviceIds.Contains(deviceId, StringComparer.Ordinal)));
}

public sealed record AgentGatewayEndpoint(
    string BaseUrl, string LocalToken, ProviderProtocol Protocol, List<ManagedModelSpec> Models, IDisposable Lease)
{
    public override string ToString() => $"Octopus Gateway ({Protocol})";
}

public interface IRemoteAgentGateway
{
    Task<AgentGatewayEndpoint?> OpenAsync(string deviceId, string agentId, CancellationToken cancellationToken);
}

internal sealed record AgentGatewayDocument(string Preference, IReadOnlyList<AgentGatewayPolicy> Policies);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true, WriteIndented = true)]
[JsonSerializable(typeof(AgentGatewayDocument))]
internal sealed partial class AgentGatewayJsonContext : JsonSerializerContext;

/// <summary>Machine-local routing defaults. Neither sessions nor policy edits modify an agent's own settings.</summary>
public sealed class AgentGatewayService : IDisposable
{
    private readonly Lock _gate = new();
    private readonly IModelProviderService _providers;
    private readonly IAgentCatalog? _catalog;
    private readonly string _file;
    private readonly ProviderGateway _gateway;
    private volatile AgentGatewayDocument _current = new("auto", []);

    public AgentGatewayService(IModelProviderService providers, ProviderGateway gateway, IAppPaths paths, IAgentCatalog? catalog = null)
    {
        _providers = providers;
        _catalog = catalog;
        _gateway = gateway;
        _file = Path.Combine(paths.DataDirectory, "provider-gateway", "agents.json");
        if (AtomicFile.TryReadAllText(_file, out var text))
        {
            try
            {
                if (JsonSerializer.Deserialize(text, AgentGatewayJsonContext.Default.AgentGatewayDocument) is { Policies: not null } document)
                {
                    _current = new AgentGatewayDocument(
                        string.IsNullOrWhiteSpace(document.Preference) ? "auto" : document.Preference,
                        [.. document.Policies.Where(p => p?.ProviderIds is not null && !string.IsNullOrWhiteSpace(p.AgentId))
                            .Select(Normalize).DistinctBy(p => p.AgentId)]);
                }
            }
            catch (JsonException)
            {
                AtomicFile.Quarantine(_file);
            }
        }
        providers.Changed += OnProvidersChanged;
    }

    public void Dispose() => _providers.Changed -= OnProvidersChanged;

    private void OnProvidersChanged(object? sender, EventArgs args) => Changed?.Invoke(this, EventArgs.Empty);

    public event EventHandler? Changed;
    public string Preference => _current.Preference;
    public IReadOnlyList<AgentGatewayPolicy> Policies => [.. _current.Policies.Select(Copy)];
    public AgentGatewayPolicy? Find(string agentId) => Lookup(agentId) is { } policy ? Copy(policy) : null;
    private AgentGatewayPolicy? Lookup(string agentId) => _current.Policies.FirstOrDefault(p => p.AgentId == agentId);

    private static AgentGatewayPolicy Copy(AgentGatewayPolicy policy) =>
        policy with { AllowedDeviceIds = policy.AllowedDeviceIds?.ToArray() };

    private static AgentGatewayPolicy Normalize(AgentGatewayPolicy policy) => policy with
    {
        AgentId = policy.AgentId.Trim(),
        ProviderIds = Array.AsReadOnly(policy.ProviderIds.Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim()).Distinct(StringComparer.Ordinal).ToArray()),
        AllowedDeviceIds = policy.AllowedDeviceIds?.Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim()).Distinct(StringComparer.Ordinal).ToArray(),
    };

    public void SetPreference(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        lock (_gate)
        {
            Write(_current with { Preference = value.Trim() });
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Save(AgentGatewayPolicy policy)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(policy.AgentId);
        var next = Normalize(policy);
        lock (_gate)
        {
            Write(_current with { Policies = [.. _current.Policies.Where(p => p.AgentId != next.AgentId), next] });
            _gateway.UpdateAgentPolicy(next);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Write(AgentGatewayDocument document)
    {
        AtomicFile.WriteJson(_file, document, AgentGatewayJsonContext.Default.AgentGatewayDocument);
        _current = document;
    }

    private bool Supported(AgentGatewayPolicy policy) =>
        (_catalog?.Find(policy.AgentId) ?? AgentCatalog.FindBuiltInDefinition(policy.AgentId)) is { } agent
        && ManagedClientConfiguration.Supports(agent, policy.Protocol);

    public bool CanShareWith(string agentId, string deviceId) =>
        !string.IsNullOrWhiteSpace(deviceId) && Lookup(agentId) is { } policy && Supported(policy) && policy.Allows(deviceId);

    public List<ManagedModelSpec> Models(string agentId, bool remote = false, string? deviceId = null) =>
        Lookup(agentId) is { Enabled: true } policy && Supported(policy) && (!remote || policy.Allows(deviceId))
            ? _gateway.BuildAgentModels(policy, remote)
            : [];

    public AgentGatewayEndpoint? OpenRemote(string agentId, string? deviceId = null) => Open(agentId, true, deviceId, false);

    internal AgentGatewayEndpoint? OpenLocal(AgentDefinition agent) =>
        Open(agent.Id, false, null, agent.Acp?.UsesSharedHost == true);

    private AgentGatewayEndpoint? Open(string agentId, bool remote, string? deviceId, bool shared)
    {
        lock (_gate)
        {
            if (Lookup(agentId) is not { Enabled: true } policy || !Supported(policy) || (remote && !policy.Allows(deviceId))) return null;
            var models = _gateway.BuildAgentModels(policy, remote);
            if (models.Count == 0) return null;
            var lease = _gateway.OpenPool(policy.Protocol, policy.ProviderIds[0], policy.ProviderIds,
                sharedKey: shared ? $"host:{agentId}:gateway:{policy.Protocol}" : null,
                agentId: agentId, remoteDeviceId: remote ? deviceId ?? "" : null);
            return new AgentGatewayEndpoint(_gateway.ClientUrl(policy.Protocol), lease.Token, policy.Protocol, models, lease);
        }
    }

    public static bool HasExplicitBackend(
        AgentDefinition definition, AgentProfile profile, Project? project = null, AgentLaunchOptions? launch = null) =>
        launch is { BackendPinned: true } or { BackendRef: not null } or { TunnelProvider: not null }
        || !string.IsNullOrWhiteSpace(launch?.AccountId) || !string.IsNullOrWhiteSpace(launch?.GatewayDeviceId)
        || !string.IsNullOrWhiteSpace(profile.DefaultBackend) || !string.IsNullOrWhiteSpace(profile.DefaultAccountId)
        || !string.IsNullOrWhiteSpace(project?.AgentBackends.GetValueOrDefault(definition.Id))
        || !string.IsNullOrWhiteSpace(project?.AgentAccounts.GetValueOrDefault(definition.Id));
}
