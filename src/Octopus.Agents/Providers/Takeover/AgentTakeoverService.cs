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

    public static bool CanTakeOver(AgentDefinition agent, ModelProviderRecord provider) =>
        !agent.IsCustom && agent.Origin is null && agent.ProviderTakeover?.Supports(provider.Protocol) == true
        && !CoWorkProviderIds.IsCoWorkProvider(provider.Id) && !TeamProviderIds.IsTeamProvider(provider.Id);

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

    public Task<TakeoverResult> ApplyAsync(string agentId, string providerId, string? modelId = null, CancellationToken cancellationToken = default) =>
        UpdateAsync(agentId, providerId, modelId, cancellationToken);

    public Task<TakeoverResult> RestoreAsync(string agentId, CancellationToken cancellationToken = default) =>
        UpdateAsync(agentId, null, null, cancellationToken);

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

    private async Task<TakeoverResult> UpdateAsync(string agentId, string? providerId, string? modelId, CancellationToken cancellationToken)
    {
        if (!await StartAsync(cancellationToken).ConfigureAwait(false) && (providerId is not null || _current is null))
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
            if (providerId is not null)
            {
                if (plan.RestoreResult != TakeoverResult.Restored) return TakeoverResult.Conflict;
                if (AgentCatalog.FindBuiltInDefinition(agentId) is not { } agent || providers.Find(providerId) is not { Enabled: true } provider
                    || !CanTakeOver(agent, provider) || !ProviderRoute.TryGetOrigin(provider, out var origin) || origin is null)
                {
                    return TakeoverResult.Unsupported;
                }
                var models = provider.Models.Where(m => m.Enabled && !string.IsNullOrWhiteSpace(m.Id)).ToList();
                var selected = models.Find(m => m.Id == modelId) ?? models.Find(m => m.Id == previous?.Binding.ModelId)
                    ?? models.Find(m => m.Tier == ModelSlotTier.Flagship) ?? models.FirstOrDefault();
                if (selected is null) return TakeoverResult.NoModel;
                if (!origin.IsLoopback && !await providers.HasSecretAsync(provider.Id, cancellationToken).ConfigureAwait(false))
                {
                    return TakeoverResult.MissingKey;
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
                if (origin.IsLoopback && origin.Port == gateway.Port) return TakeoverResult.Unsupported;
                // A process configured for another wire protocol cannot safely reuse the old credential.
                var token = previous?.Binding.Protocol == provider.Protocol ? previous.Token : ProviderGateway.NewToken();
                new NativeClientAdapters(plan, env, home, gateway.RootUrl, token, provider.Protocol, models, selected.Id, clock ?? TimeProvider.System)
                    .Apply(agentId);
                var managed = plan.Managed;
                // A changed CLI home must never silently transfer ownership to a different profile.
                if (previous is not null && !previous.Configs.Select(c => c.File).ToHashSet().SetEquals(managed.Select(c => c.File)))
                {
                    return TakeoverResult.Conflict;
                }
                next = new TakeoverEntry(new AgentTakeover(agentId, provider.Id, provider.Protocol, selected.Id), token, managed);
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

    private void Register(TakeoverEntry entry) => gateway.Bind(ProviderGateway.Fingerprint(entry.Token),
        new ProviderRoute(entry.Binding.ProviderId, entry.Binding.Protocol));

    private static bool Recoverable(Exception e) => e is IOException or UnauthorizedAccessException or CryptographicException
        or JsonException or InvalidDataException or FormatException or NotSupportedException or InvalidOperationException or ArgumentException
        or System.Net.Sockets.SocketException or System.ComponentModel.Win32Exception;

    public void Dispose() => _gate.Dispose();
}
