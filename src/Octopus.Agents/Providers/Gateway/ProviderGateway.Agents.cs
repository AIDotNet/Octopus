using System.Net;
using System.Text.Json;
using Octopus.Core.Agents;

namespace Octopus.Agents.Providers;

public sealed partial class ProviderGateway
{
    internal void UpdateAgentPolicy(AgentGatewayPolicy policy)
    {
        lock (_gate)
        {
            foreach (var (id, entry) in _routes)
            {
                var route = entry.Route;
                if (route.AgentId != policy.AgentId) continue;
                if (!policy.Enabled || policy.ProviderIds.Count == 0 || route.Protocol != policy.Protocol
                    || (route.RemoteDeviceId is { } device && !policy.Allows(device)))
                {
                    _routes.Remove(id);
                    RemoveSharedTokenLocked(entry, id);
                    entry.Dispose();
                    continue;
                }

                entry.Retarget(route with { ProviderId = policy.ProviderIds[0], AllowedProviderIds = policy.ProviderIds }, null);
            }
        }
    }

    private IEnumerable<ModelProviderRecord> AgentProviders(ProviderProtocol protocol, IReadOnlyList<string>? ids, bool remote)
    {
        // An empty agent selection must never inherit the unrestricted legacy model pool.
        foreach (var id in ids ?? [])
        {
            if (_providers.Find(id) is { Enabled: true } provider && !TeamProviderIds.IsTeamProvider(provider.Id)
                && (!remote || provider.AllowRemoteTunnel) && provider.SupportsProtocol(protocol)
                && (!provider.IsOAuthSubscription || (provider.IsCodexSubscription && protocol == ProviderProtocol.OpenAIResponses
                    && provider.HasUsableSubscriptionAccount(_clock.GetUtcNow()))))
            {
                yield return provider;
            }
        }
    }

    internal List<ManagedModelSpec> BuildAgentModels(AgentGatewayPolicy policy, bool remote) =>
        BuildAgentModels(policy.Protocol, policy.ProviderIds, remote);

    private List<ManagedModelSpec> BuildAgentModels(ProviderProtocol protocol, IReadOnlyList<string>? ids, bool remote)
    {
        var models = new List<ManagedModelSpec>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var provider in AgentProviders(protocol, ids, remote))
        {
            foreach (var model in provider.Models)
            {
                if (!model.Enabled || !model.SupportsProtocol(protocol) || string.IsNullOrWhiteSpace(model.Id) || !seen.Add(model.Id)) continue;
                models.Add(new ManagedModelSpec
                {
                    Id = model.Id,
                    DisplayName = model.DisplayName,
                    Tier = model.Tier,
                    SupportedEfforts = model.SupportedEfforts?.ToList(),
                    ContextWindow = model.ContextWindow,
                });
            }
        }
        return models;
    }

    private List<ModelProviderRecord> AgentTargets(ProviderRoute route, string path, byte[]? body)
    {
        var model = RequestedModel(path, body);
        if (string.IsNullOrWhiteSpace(model)) return [];

        return AgentProviders(route.Protocol, route.AllowedProviderIds, route.RemoteDeviceId is not null)
            .Where(p => p.Models.Any(m => m.Id == model && m.Enabled && m.SupportsProtocol(route.Protocol))).ToList();
    }

    private static string? RequestedModel(string path, byte[]? body)
    {
        const string marker = "/models/";
        var index = path.IndexOf(marker, StringComparison.Ordinal);
        if (index >= 0) return path[(index + marker.Length)..].Split(':')[0];
        if (body is null) return null;
        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { AllowDuplicateProperties = false });
            if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("model", out var model)
                && model.ValueKind == JsonValueKind.String)
            {
                return model.GetString();
            }
        }
        catch (JsonException)
        {
            // An unreadable body cannot prove the request belongs to an exposed model.
        }
        return null;
    }

    private static bool Retryable(HttpStatusCode status) =>
        status is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable;
}
