using System.Security.Cryptography;
using System.Text.Json;
using Octopus.Core.Agents;
using Octopus.Platform;

namespace Octopus.Agents.Providers;

public enum TakeoverResult { Applied, Restored, RestoredWithConflicts, Conflict, Unsupported, NoModel, MissingKey, Unavailable, EndpointConflict }

/// <summary>Machine-local opt-in. Session launches, model imports and profile edits never write native settings.</summary>
public sealed class AgentTakeoverService(
    IModelProviderService providers, ProviderGateway gateway, IAppPaths paths, ISecretStore secrets,
    ILoginEnvironment environment, string? homeOverride = null, TimeProvider? clock = null) : IDisposable
{
    private readonly TakeoverStore _store = new(paths, secrets);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile TakeoverDocument? _current;
    private volatile bool _started;
    internal ProviderGateway Gateway => gateway;
    public bool Unavailable { get; private set; }
    public bool HasTakeovers => _current?.Entries.Count > 0 || _store.Exists;
    public IReadOnlyList<AgentTakeover> Bindings => _current?.Entries.Select(e => e.Binding).ToArray() ?? [];
    internal TakeoverEntry? FindEntry(string agentId) => _current?.Entries.Find(e => e.Binding.AgentId == agentId);
    public AgentTakeover? Find(string agentId) => FindEntry(agentId)?.Binding;
    public event EventHandler? Changed;

    public static bool TryResolveProtocol(AgentDefinition agent, ModelProviderRecord provider, out ProviderProtocol protocol)
    {
        if (!agent.IsCustom && agent.Origin is null && agent.ProviderTakeover is { Protocols.Count: > 0 } cap
            && !TeamProviderIds.IsTeamProvider(provider.Id))
        {
            foreach (var raw in cap.Protocols)
            {
                if (ProviderProtocolNames.TryParseConfigName(raw, out var candidate)
                    && provider.SupportsProtocol(candidate))
                {
                    protocol = candidate;
                    return true;
                }
            }
        }

        protocol = provider.Protocol;
        return false;
    }

    public static bool CanTakeOver(AgentDefinition agent, ModelProviderRecord provider) =>
        TryResolveProtocol(agent, provider, out _);

    public static bool TryResolveUnifiedProtocol(
        AgentDefinition agent,
        IReadOnlyList<ModelProviderRecord> allProviders,
        out ProviderProtocol protocol)
    {
        if (!agent.IsCustom && agent.Origin is null && agent.ProviderTakeover is { Protocols.Count: > 0 } cap)
        {
            foreach (var raw in cap.Protocols)
            {
                if (ProviderProtocolNames.TryParseConfigName(raw, out var candidate)
                    && allProviders.Any(p => p.Enabled && !TeamProviderIds.IsTeamProvider(p.Id) && p.SupportsProtocol(candidate)))
                {
                    protocol = candidate;
                    return true;
                }
            }
        }

        protocol = ProviderProtocol.Anthropic;
        return false;
    }

    public async Task<bool> StartAsync(CancellationToken cancellationToken = default)
    {
        if (_started) return true;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_started) return true;
            var state = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
            await _store.RecoverAsync(state, cancellationToken).ConfigureAwait(false);
            _current = state with { Pending = null };
            if (state.Entries.Count > 0)
            {
                gateway.Start(state.Port);
                foreach (var entry in state.Entries) Register(entry);
            }
            Unavailable = false;
            // The document remains accessible on a port conflict for recovery, but concurrent launches
            // must not use a partially registered set of routes.
            _started = true;
            return true;
        }
        catch (Exception e) when (Recoverable(e))
        {
            Unavailable = true;
            return false;
        }
        finally
        {
            _gate.Release();
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public Task<TakeoverResult> ApplyAsync(
        string agentId,
        string providerId,
        string? modelId = null,
        CancellationToken cancellationToken = default) =>
        UpdateAsync(agentId, providerId, modelId, TakeoverMode.SingleProvider, protocolOverride: null, slotModels: null, exposedProviderIds: null, cancellationToken);

    public Task<TakeoverResult> ApplyAsync(
        string agentId,
        string providerId,
        string? modelId,
        ProviderProtocol? protocolOverride,
        Dictionary<string, string>? slotModels = null,
        CancellationToken cancellationToken = default) =>
        UpdateAsync(agentId, providerId, modelId, TakeoverMode.SingleProvider, protocolOverride, slotModels, exposedProviderIds: null, cancellationToken);

    /// <summary>
    /// Takes over <paramref name="agentId"/> using the unified Octopus local gateway provider, exposing enabled
    /// models across all compatible providers and routing dynamically by model ID.
    /// </summary>
    public Task<TakeoverResult> ApplyUnifiedAsync(
        string agentId,
        ProviderProtocol protocol,
        string? modelId = null,
        string? defaultProviderId = null,
        Dictionary<string, string>? slotModels = null,
        List<string>? exposedProviderIds = null,
        CancellationToken cancellationToken = default) =>
        UpdateAsync(agentId, defaultProviderId ?? "", modelId, TakeoverMode.UnifiedGateway, protocol, slotModels, exposedProviderIds, cancellationToken);

    public Task<TakeoverResult> RestoreAsync(string agentId, CancellationToken cancellationToken = default) =>
        UpdateAsync(agentId, null, null, TakeoverMode.SingleProvider, null, null, null, cancellationToken);

    /// <summary>For uninstall or offline rollback. No UI, login shell, provider connection or HTTP listener is needed.</summary>
    public static async Task<bool> RestoreOfflineAsync(IAppPaths paths, ISecretStore secrets, CancellationToken cancellationToken = default)
    {
        var store = new TakeoverStore(paths, secrets);
        if (!store.Exists) return true;
        try
        {
            var state = await store.LoadAsync(cancellationToken).ConfigureAwait(false);
            await store.RecoverAsync(state, cancellationToken).ConfigureAwait(false);
            if (state.Entries.Count == 0) return true;
            var plan = new ClientConfigPlan();
            foreach (var entry in state.Entries) plan.Restore(entry.Configs);
            if (plan.RestoreResult == TakeoverResult.EndpointConflict) return false;
            await store.CommitAsync(state with { Pending = null }, new TakeoverDocument(0, []), plan.Changes, cancellationToken).ConfigureAwait(false);
            return plan.RestoreResult == TakeoverResult.Restored;
        }
        catch (Exception e) when (Recoverable(e))
        {
            return false;
        }
    }

    public async Task<TakeoverResult> RestoreAllAsync(CancellationToken cancellationToken = default)
    {
        if (!await StartAsync(cancellationToken).ConfigureAwait(false) && _current is null) return TakeoverResult.Unavailable;
        var result = TakeoverResult.Restored;
        foreach (var binding in Bindings)
        {
            var status = await RestoreAsync(binding.AgentId, cancellationToken).ConfigureAwait(false);
            if (status == TakeoverResult.RestoredWithConflicts) result = status;
            else if (status != TakeoverResult.Restored) return status;
        }
        return result;
    }

    private async Task<TakeoverResult> UpdateAsync(
        string agentId,
        string? providerId,
        string? modelId,
        TakeoverMode mode,
        ProviderProtocol? protocolOverride,
        Dictionary<string, string>? slotModels,
        List<string>? exposedProviderIds,
        CancellationToken cancellationToken)
    {
        var isApplying = providerId is not null;
        if (!await StartAsync(cancellationToken).ConfigureAwait(false) && (isApplying || _current is null))
        {
            return TakeoverResult.Unavailable;
        }
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_current is not { } state) return TakeoverResult.Unavailable;
            var previous = state.Entries.Find(e => e.Binding.AgentId == agentId);
            var entries = state.Entries.Where(e => e.Binding.AgentId != agentId).ToList();
            var plan = new ClientConfigPlan();
            if (previous is not null) plan.Restore(previous.Configs);
            if (plan.RestoreResult == TakeoverResult.EndpointConflict) return plan.RestoreResult;
            TakeoverEntry? next = null;
            if (isApplying)
            {
                if (plan.RestoreResult != TakeoverResult.Restored) return TakeoverResult.Conflict;
                if (AgentCatalog.FindBuiltInDefinition(agentId) is not { } agent || agent.IsCustom || agent.Origin is not null || agent.ProviderTakeover is null)
                {
                    return TakeoverResult.Unsupported;
                }

                ProviderProtocol resolvedProtocol;
                List<ManagedModelSpec> models;
                string selectedModelId;
                string resolvedProviderId;

                if (mode == TakeoverMode.UnifiedGateway)
                {
                    var allProviders = providers.ListProviders();
                    if (protocolOverride is { } explicitProto)
                    {
                        if (!agent.ProviderTakeover.Supports(explicitProto)) return TakeoverResult.Unsupported;
                        resolvedProtocol = explicitProto;
                    }
                    else if (!TryResolveUnifiedProtocol(agent, allProviders, out resolvedProtocol))
                    {
                        return TakeoverResult.Unsupported;
                    }

                    models = gateway.BuildPoolModels(resolvedProtocol, exposedProviderIds);
                    if (models.Count == 0) return TakeoverResult.NoModel;

                    var picked = (!string.IsNullOrWhiteSpace(modelId) ? models.Find(m => string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase)) : null)
                        ?? (!string.IsNullOrWhiteSpace(previous?.Binding.ModelId) ? models.Find(m => string.Equals(m.Id, previous.Binding.ModelId, StringComparison.OrdinalIgnoreCase)) : null)
                        ?? models.Find(m => m.Tier == ModelSlotTier.Flagship)
                        ?? models[0];
                    selectedModelId = !string.IsNullOrWhiteSpace(modelId) && AgentBackendRefs.TrySplitRoutedModel(modelId, out _, out _)
                        ? modelId.Trim()
                        : picked.Id;
                    if (!string.IsNullOrWhiteSpace(providerId))
                    {
                        resolvedProviderId = providerId.Trim();
                    }
                    else if (AgentBackendRefs.TrySplitRoutedModel(selectedModelId, out var ownerId, out _))
                    {
                        resolvedProviderId = ownerId;
                    }
                    else
                    {
                        resolvedProviderId = allProviders.FirstOrDefault(p => p.Enabled && !TeamProviderIds.IsTeamProvider(p.Id) && p.SupportsProtocol(resolvedProtocol))?.Id ?? "";
                    }
                }
                else
                {
                    if (providers.Find(providerId!) is not { Enabled: true } provider)
                    {
                        return TakeoverResult.Unsupported;
                    }
                    if (protocolOverride is { } explicitProto)
                    {
                        if (!agent.ProviderTakeover.Supports(explicitProto) || !provider.SupportsProtocol(explicitProto)
                            || TeamProviderIds.IsTeamProvider(provider.Id))
                        {
                            return TakeoverResult.Unsupported;
                        }
                        resolvedProtocol = explicitProto;
                    }
                    else if (!TryResolveProtocol(agent, provider, out resolvedProtocol))
                    {
                        return TakeoverResult.Unsupported;
                    }

                    var projected = provider.WithProtocolView(resolvedProtocol);
                    var isCoWork = CoWorkProviderIds.IsCoWorkProvider(projected.Id);
                    Uri? origin = null;
                    if (!isCoWork)
                    {
                        if (!ProviderRoute.TryGetOrigin(projected, out origin) || origin is null)
                        {
                            return TakeoverResult.Unsupported;
                        }
                    }

                    models = projected.Models.Where(m => m.Enabled && !string.IsNullOrWhiteSpace(m.Id)).ToList();
                    var selected = models.Find(m => m.Id == modelId) ?? models.Find(m => m.Id == previous?.Binding.ModelId)
                        ?? models.Find(m => m.Tier == ModelSlotTier.Flagship) ?? models.FirstOrDefault();
                    if (selected is null) return TakeoverResult.NoModel;
                    if (!isCoWork && !origin!.IsLoopback && !await providers.HasSecretAsync(provider.Id, cancellationToken).ConfigureAwait(false))
                    {
                        return TakeoverResult.MissingKey;
                    }

                    resolvedProviderId = provider.Id;
                    selectedModelId = selected.Id;
                }

                var env = await environment.GetAsync(cancellationToken).ConfigureAwait(false);
                var home = homeOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (paths is FixedAppPaths)
                {
                    // An isolated dev instance must never write the login shell's actual CLI directories.
                    home = Path.Combine(paths.DataDirectory, "client-home");
                    env = new Dictionary<string, string>(StringComparer.Ordinal);
                }
                if (!Path.IsPathFullyQualified(home)) return TakeoverResult.Unavailable;
                gateway.Start(state.Port);

                if (mode == TakeoverMode.SingleProvider
                    && !CoWorkProviderIds.IsCoWorkProvider(resolvedProviderId)
                    && providers.Find(resolvedProviderId) is { } singleProv
                    && ProviderRoute.TryGetOrigin(singleProv, resolvedProtocol, out var singleOrigin)
                    && singleOrigin is { IsLoopback: true } && singleOrigin.Port == gateway.Port)
                {
                    return TakeoverResult.Unsupported;
                }

                // A process configured for another wire protocol cannot safely reuse the old credential.
                var token = previous?.Binding.Protocol == resolvedProtocol ? previous.Token : ProviderGateway.NewToken();
                new NativeClientAdapters(
                        plan, env, home, gateway.RootUrl, token, resolvedProtocol, models, selectedModelId, clock ?? TimeProvider.System, slotModels)
                    .Apply(agentId);
                var managed = plan.Managed;
                // A changed CLI home must never silently transfer ownership to a different profile.
                if (previous is not null && !previous.Configs.Select(c => c.File).ToHashSet().SetEquals(managed.Select(c => c.File)))
                {
                    return TakeoverResult.Conflict;
                }
                var normalizedSlots = slotModels is { Count: > 0 } ? new Dictionary<string, string>(slotModels, StringComparer.OrdinalIgnoreCase) : null;
                List<string>? normalizedExposed = exposedProviderIds is { Count: > 0 } ? [.. exposedProviderIds] : null;
                next = new TakeoverEntry(
                    new AgentTakeover(agentId, resolvedProviderId, resolvedProtocol, selectedModelId, mode, normalizedSlots, normalizedExposed),
                    token,
                    managed);
                entries.Add(next);
            }
            else if (previous is null)
            {
                return TakeoverResult.Restored;
            }

            var updated = new TakeoverDocument(entries.Count == 0 ? 0 : state.Port == 0 ? gateway.Port : state.Port, entries);
            await _store.CommitAsync(state, updated, plan.Changes, cancellationToken).ConfigureAwait(false);
            if (previous is not null && previous.Token != next?.Token)
            {
                gateway.Revoke(ProviderGateway.Fingerprint(previous.Token), includeFollowers: true);
            }
            if (next is not null) Register(next);
            _current = updated;
            return next is not null ? TakeoverResult.Applied : plan.RestoreResult;
        }
        catch (Exception e) when (Recoverable(e))
        {
            return TakeoverResult.Unavailable;
        }
        finally
        {
            _gate.Release();
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private void Register(TakeoverEntry entry) => gateway.Bind(
        ProviderGateway.Fingerprint(entry.Token),
        new ProviderRoute(
            entry.Binding.ProviderId,
            entry.Binding.Protocol,
            IsUnifiedPool: entry.Binding.Mode == TakeoverMode.UnifiedGateway,
            AllowedProviderIds: entry.Binding.ExposedProviderIds));

    private static bool Recoverable(Exception e) => e is IOException or UnauthorizedAccessException or CryptographicException
        or JsonException or InvalidDataException or FormatException or NotSupportedException or InvalidOperationException or ArgumentException
        or System.Net.Sockets.SocketException or System.ComponentModel.Win32Exception;

    public void Dispose() => _gate.Dispose();
}
