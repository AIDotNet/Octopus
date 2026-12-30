using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Octopus.Agents.Providers.Subscription;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Storage;

namespace Octopus.Agents.Providers;

/// <summary>
/// Persists managed model providers in <see cref="IProviderStore"/> (<c>providers.json</c>) and stores API keys
/// exclusively in <see cref="ISecretStore"/> under <c>Octopus/providers</c>.
/// </summary>
public sealed class ModelProviderService : IModelProviderService, IDisposable
{
    public const string SecretServiceName = "Octopus/providers";
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);

    private static readonly Lazy<HttpClient> SharedRemoteHttp = new(() => new HttpClient(new HttpClientHandler
    {
        UseProxy = true,
        AllowAutoRedirect = false,
        UseCookies = false,
    })
    { Timeout = RequestTimeout });

    private static readonly Lazy<HttpClient> SharedLoopbackHttp = new(() => new HttpClient(new HttpClientHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        UseCookies = false,
    })
    { Timeout = RequestTimeout });

    private readonly IProviderStore _store;
    private readonly ISecretStore _secrets;
    private readonly HttpClient? _httpClient;
    private readonly Func<ICoWorkProviderBridge?>? _coworkAccessor;
    private readonly Func<ITeamProviderBridge?>? _teamBridgeAccessor;
    private readonly Func<IProviderSubscriptionService?>? _subscriptionAccessor;
    private int _migrating;
    private readonly SemaphoreSlim _credentialGate = new(1, 1);

    public ModelProviderService(
        IProviderStore store,
        ISecretStore secrets,
        HttpClient? httpClient = null,
        ICoWorkProviderBridge? cowork = null,
        Func<ICoWorkProviderBridge?>? coworkFactory = null,
        ITeamProviderBridge? teamBridge = null,
        Func<ITeamProviderBridge?>? teamBridgeFactory = null,
        Func<IProviderSubscriptionService?>? subscriptionFactory = null)
    {
        _store = store;
        _secrets = secrets;
        _httpClient = httpClient;
        _coworkAccessor = coworkFactory ?? (cowork is null ? null : () => cowork);
        _teamBridgeAccessor = teamBridgeFactory ?? (teamBridge is null ? null : () => teamBridge);
        _subscriptionAccessor = subscriptionFactory;
        _store.Changed += OnStoreChanged;
        EnsureMigrationsApplied();
    }

    public void Dispose()
    {
        _store.Changed -= OnStoreChanged;
        _credentialGate.Dispose();
    }

    private void OnStoreChanged(object? sender, EventArgs e)
    {
        if (Volatile.Read(ref _migrating) == 0)
        {
            EnsureMigrationsApplied();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void EnsureMigrationsApplied()
    {
        var current = _store.Current;
        if (current.Version >= ProvidersDocument.CurrentVersion || current.Providers.Count == 0)
        {
            return;
        }
        if (Interlocked.CompareExchange(ref _migrating, 1, 0) != 0)
        {
            return;
        }
        try
        {
            _store.Update(doc =>
            {
                if (doc.Version >= ProvidersDocument.CurrentVersion)
                {
                    return;
                }
                if (doc.Version < 2)
                {
                    ModelEffortInference.MigrateLegacyModelEfforts(doc);
                }
                if (doc.Version < 3)
                {
                    MigrateToMultiProtocolV3(doc);
                }
                doc.Version = ProvidersDocument.CurrentVersion;
            });
        }
        finally
        {
            Volatile.Write(ref _migrating, 0);
        }
    }

    /// <summary>
    /// Upgrades v1/v2 single-protocol records to multi-protocol <see cref="ModelProviderRecord.Endpoints"/>
    /// and merges legacy split CoWork records into a single unified <c>cowork</c> provider without losing user edits.
    /// </summary>
    internal static void MigrateToMultiProtocolV3(ProvidersDocument doc)
    {
        foreach (var provider in doc.Providers)
        {
            if (provider.Endpoints.Count == 0)
            {
                provider.Endpoints.Add(new ProviderProtocolEndpoint
                {
                    Protocol = provider.Protocol,
                    BaseUrl = provider.BaseUrl,
                    Enabled = true,
                    AuthEnvPreference = provider.AuthEnvPreference,
                });
            }
            provider.SyncLegacyFieldsFromEndpoints();
        }

        var splitCoWork = doc.Providers.Where(static p => CoWorkProviderIds.IsLegacySplitId(p.Id)).ToList();
        if (splitCoWork.Count > 0)
        {
            var existingUnified = doc.Providers.FirstOrDefault(static p =>
                string.Equals(p.Id, CoWorkProviderIds.Unified, StringComparison.OrdinalIgnoreCase));
            var merged = MergeCoWorkGroup(existingUnified, splitCoWork);
            var insertAt = doc.Providers.FindIndex(static p => CoWorkProviderIds.IsCoWorkProvider(p.Id));
            doc.Providers.RemoveAll(static p => CoWorkProviderIds.IsCoWorkProvider(p.Id));
            if (insertAt >= 0 && insertAt <= doc.Providers.Count)
            {
                doc.Providers.Insert(insertAt, merged);
            }
            else
            {
                doc.Providers.Add(merged);
            }

            foreach (var preset in doc.PinnedPresets)
            {
                if (AgentBackendRefs.TryParseProvider(preset.BackendRef, out var pid) && CoWorkProviderIds.IsLegacySplitId(pid))
                {
                    preset.BackendRef = AgentBackendRefs.Provider(CoWorkProviderIds.Unified);
                }
                else if (AgentBackendRefs.TryParseTunnel(preset.BackendRef, out var tid) && CoWorkProviderIds.IsLegacySplitId(tid))
                {
                    preset.BackendRef = AgentBackendRefs.Tunnel(CoWorkProviderIds.Unified);
                }
            }
        }
    }

    private static ModelProviderRecord MergeCoWorkGroup(
        ModelProviderRecord? existingUnified,
        IReadOnlyList<ModelProviderRecord> splitRecords)
    {
        var all = new List<ModelProviderRecord>();
        if (existingUnified is not null) all.Add(existingUnified);
        all.AddRange(splitRecords);

        var endpoints = new List<ProviderProtocolEndpoint>();
        var seenProtocols = new HashSet<ProviderProtocol>();
        foreach (var src in all)
        {
            foreach (var ep in src.GetEffectiveEndpoints())
            {
                if (seenProtocols.Add(ep.Protocol))
                {
                    endpoints.Add(new ProviderProtocolEndpoint
                    {
                        Protocol = ep.Protocol,
                        BaseUrl = ep.BaseUrl,
                        Enabled = src.Enabled && ep.Enabled,
                        AuthEnvPreference = ep.AuthEnvPreference,
                        Headers = new Dictionary<string, string>(ep.Headers, StringComparer.Ordinal),
                    });
                }
            }
        }

        if (endpoints.Count > 0 && endpoints.All(static e => !e.Enabled))
        {
            endpoints[0].Enabled = true;
        }

        var mergedModels = new List<ManagedModelSpec>();
        var modelIndex = new Dictionary<string, ManagedModelSpec>(StringComparer.OrdinalIgnoreCase);
        var modelProtocols = new Dictionary<string, HashSet<ProviderProtocol>>(StringComparer.OrdinalIgnoreCase);

        foreach (var src in all)
        {
            var srcProtocols = src.GetEffectiveEndpoints().Select(static e => e.Protocol).ToList();
            foreach (var m in src.Models)
            {
                var id = m.Id?.Trim();
                if (string.IsNullOrEmpty(id)) continue;

                if (!modelProtocols.TryGetValue(id, out var protoSet))
                {
                    protoSet = [];
                    modelProtocols[id] = protoSet;
                }

                if (m.Protocols is { Count: > 0 })
                {
                    foreach (var p in m.Protocols) protoSet.Add(p);
                }
                else
                {
                    foreach (var p in srcProtocols) protoSet.Add(p);
                }

                if (modelIndex.TryGetValue(id, out var prev))
                {
                    if (string.IsNullOrWhiteSpace(prev.DisplayName) && !string.IsNullOrWhiteSpace(m.DisplayName))
                    {
                        prev.DisplayName = m.DisplayName;
                    }
                    prev.Enabled = prev.Enabled || m.Enabled;
                    if (prev.Tier == ModelSlotTier.None && m.Tier != ModelSlotTier.None)
                    {
                        prev.Tier = m.Tier;
                    }
                    if (prev.SupportedEfforts is not { Count: > 0 } && m.SupportedEfforts is { Count: > 0 })
                    {
                        prev.SupportedEfforts = [.. m.SupportedEfforts];
                    }
                    if (prev.ContextWindow is null && m.ContextWindow is > 0)
                    {
                        prev.ContextWindow = m.ContextWindow;
                    }
                }
                else
                {
                    var clone = CloneModel(m);
                    mergedModels.Add(clone);
                    modelIndex[id] = clone;
                }
            }
        }

        var allEndpointProtocols = endpoints.Select(static e => e.Protocol).ToHashSet();
        foreach (var model in mergedModels)
        {
            if (modelProtocols.TryGetValue(model.Id, out var set)
                && set.Count > 0
                && set.Count < allEndpointProtocols.Count)
            {
                model.Protocols = [.. set];
            }
            else
            {
                model.Protocols = null;
            }
        }

        var first = existingUnified ?? splitRecords[0];
        var unified = new ModelProviderRecord
        {
            Id = CoWorkProviderIds.Unified,
            Name = "CoWork",
            ModelVendor = first.ModelVendor,
            Endpoints = endpoints,
            AuthEnvPreference = all.Select(static r => r.AuthEnvPreference).FirstOrDefault(static v => !string.IsNullOrWhiteSpace(v)) ?? "ANTHROPIC_AUTH_TOKEN",
            Headers = new Dictionary<string, string>(first.Headers, StringComparer.Ordinal),
            Enabled = all.Any(static r => r.Enabled),
            IsolateConfigDir = first.IsolateConfigDir,
            AllowRemoteTunnel = all.Any(static r => r.AllowRemoteTunnel),
            EnableAutoModeServer = all.Any(static r => r.EnableAutoModeServer),
            ExternalId = first.ExternalId,
            Source = first.Source,
            Models = mergedModels,
            CreatedAt = all.Min(static r => r.CreatedAt),
            ModelsSyncedAt = all.Max(static r => r.ModelsSyncedAt),
        };
        unified.SyncLegacyFieldsFromEndpoints();
        return unified;
    }

    private ICoWorkProviderBridge? Cowork => _coworkAccessor?.Invoke();
    private ITeamProviderBridge? TeamBridge => _teamBridgeAccessor?.Invoke();
    private IProviderSubscriptionService? Subscriptions => _subscriptionAccessor?.Invoke();

    public event EventHandler? Changed;

    public IReadOnlyList<ModelProviderRecord> ListProviders() =>
        _store.Current.Providers.Select(CloneProvider).ToList();

    public IReadOnlyList<ModelProviderRecord> ListCompatibleProviders(AgentDefinition definition, bool requireRemoteTunnel = false)
    {
        if (definition.ProviderSupport is not { Protocols.Count: > 0 })
        {
            return [];
        }

        return _store.Current.Providers
            .Where(p => p.Enabled
                && (!requireRemoteTunnel || p.AllowRemoteTunnel)
                && ManagedClientConfiguration.Supports(definition, p))
            .Select(CloneProvider)
            .ToList();
    }

    public ModelProviderRecord? Find(string providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId)) return null;
        var trimmed = providerId.Trim();
        var match = _store.Current.Providers.FirstOrDefault(p => string.Equals(p.Id, trimmed, StringComparison.Ordinal))
            ?? _store.Current.Providers.FirstOrDefault(p => string.Equals(p.Id, trimmed, StringComparison.OrdinalIgnoreCase));

        // Legacy alias fallback: split CoWork / Team IDs resolve to their unified multi-protocol record.
        if (match is null && CoWorkProviderIds.IsLegacySplitId(trimmed))
        {
            match = _store.Current.Providers.FirstOrDefault(static p =>
                string.Equals(p.Id, CoWorkProviderIds.Unified, StringComparison.OrdinalIgnoreCase));
        }
        else if (match is null && TeamProviderIds.TryParseTeamId(trimmed, out var teamId))
        {
            var unifiedTeamId = TeamProviderIds.Unified(teamId);
            match = _store.Current.Providers.FirstOrDefault(p =>
                string.Equals(p.Id, unifiedTeamId, StringComparison.OrdinalIgnoreCase));
        }

        return match is null ? null : CloneProvider(match);
    }

    public IReadOnlyList<PinnedLaunchPreset> ListPinnedPresets() =>
        _store.Current.PinnedPresets.Select(ClonePreset).ToList();

    public async Task<ModelProviderRecord> SaveAsync(
        ModelProviderRecord record,
        string? newApiKey = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        var copy = CloneProvider(record);
        if (string.IsNullOrWhiteSpace(copy.Id))
        {
            copy.Id = GenerateShortId();
            copy.CreatedAt = DateTimeOffset.UtcNow;
        }
        else
        {
            copy.Id = copy.Id.Trim();
        }

        if (string.IsNullOrWhiteSpace(copy.Name))
        {
            copy.Name = copy.Id;
        }
        if (copy.Endpoints.Count == 0)
        {
            copy.Endpoints.Add(new ProviderProtocolEndpoint
            {
                Protocol = copy.Protocol,
                BaseUrl = copy.BaseUrl,
                Enabled = true,
                AuthEnvPreference = copy.AuthEnvPreference,
            });
        }
        else if (copy.Endpoints.Count == 1)
        {
            // Respect legacy callers that mutate Protocol/BaseUrl directly on single-endpoint records.
            var stored = _store.Current.Providers.FirstOrDefault(p => string.Equals(p.Id, copy.Id, StringComparison.Ordinal));
            var legacyChanged = stored is not null
                && (stored.Protocol != copy.Protocol || !string.Equals(stored.BaseUrl, copy.BaseUrl, StringComparison.Ordinal))
                && stored.Endpoints.Count == 1
                && stored.Endpoints[0].Protocol == copy.Endpoints[0].Protocol
                && string.Equals(stored.Endpoints[0].BaseUrl, copy.Endpoints[0].BaseUrl, StringComparison.Ordinal);
            if (legacyChanged)
            {
                copy.Endpoints[0].Protocol = copy.Protocol;
                copy.Endpoints[0].BaseUrl = copy.BaseUrl;
                copy.Endpoints[0].AuthEnvPreference = copy.AuthEnvPreference;
            }
        }
        copy.SyncLegacyFieldsFromEndpoints();

        await _credentialGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (newApiKey is not null)
            {
                var trimmedKey = newApiKey.Trim();
                if (trimmedKey.Length == 0)
                {
                    await _secrets.DeleteAsync(SecretServiceName, copy.Id, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await _secrets.SetAsync(SecretServiceName, copy.Id, trimmedKey, cancellationToken).ConfigureAwait(false);
                }
            }

            _store.Update(doc =>
            {
                if (doc.Version < ProvidersDocument.CurrentVersion)
                {
                    if (doc.Version < 2) ModelEffortInference.MigrateLegacyModelEfforts(doc);
                    if (doc.Version < 3) MigrateToMultiProtocolV3(doc);
                    doc.Version = ProvidersDocument.CurrentVersion;
                }
                var idx = doc.Providers.FindIndex(p => string.Equals(p.Id, copy.Id, StringComparison.Ordinal));
                if (idx >= 0)
                {
                    copy.CreatedAt = doc.Providers[idx].CreatedAt;
                    // ProviderSubscriptionService owns all account-pool mutations (token refresh, failover, cooldown,
                    // quota); always keep stored accounts authoritative so stale UI clones never clobber live state.
                    if (copy.IsOAuthSubscription && doc.Providers[idx].Subscription is { } existingSub)
                    {
                        copy.Subscription ??= existingSub.Clone();
                        copy.Subscription.Accounts = [.. existingSub.Accounts.Select(static a => a.Clone())];
                    }
                    doc.Providers[idx] = copy;
                }
                else
                {
                    doc.Providers.Add(copy);
                }
            });

            return Find(copy.Id) ?? copy;
        }
        finally
        {
            _credentialGate.Release();
        }
    }

    public async Task RemoveAsync(string providerId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(providerId)) return;
        var trimmed = providerId.Trim();
        if (Subscriptions is { } subscriptions)
        {
            await subscriptions.RemoveAllSecretsForProviderAsync(trimmed, cancellationToken).ConfigureAwait(false);
        }

        if (_secrets.IsAvailable)
        {
            await _secrets.DeleteAsync(SecretServiceName, trimmed, cancellationToken).ConfigureAwait(false);
        }

        var providerRef = AgentBackendRefs.Provider(trimmed);
        var tunnelRef = AgentBackendRefs.Tunnel(trimmed);
        _store.Update(doc =>
        {
            doc.Providers.RemoveAll(p => string.Equals(p.Id, trimmed, StringComparison.Ordinal));
            doc.PinnedPresets.RemoveAll(p =>
                string.Equals(p.BackendRef, providerRef, StringComparison.Ordinal)
                || string.Equals(p.BackendRef, tunnelRef, StringComparison.Ordinal));
        });
    }

    public void SetEnabled(string providerId, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(providerId)) return;
        var trimmed = providerId.Trim();
        _store.Update(doc =>
        {
            var target = doc.Providers.FirstOrDefault(p => string.Equals(p.Id, trimmed, StringComparison.Ordinal));
            target?.Enabled = enabled;
        });
    }

    public async Task<bool> HasSecretAsync(string providerId, CancellationToken cancellationToken = default)
    {
        if (Find(providerId) is { IsOAuthSubscription: true } && Subscriptions is { } subscriptions)
        {
            return await subscriptions.HasUsableOrEnabledAccountAsync(providerId, cancellationToken).ConfigureAwait(false);
        }

        var value = await ReadSecretAsync(providerId, cancellationToken).ConfigureAwait(false);
        return !string.IsNullOrEmpty(value);
    }

    public async Task<string?> ReadSecretAsync(string providerId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(providerId) || !_secrets.IsAvailable) return null;
        await _credentialGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await _secrets.GetAsync(SecretServiceName, providerId.Trim(), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _credentialGate.Release();
        }
    }

    public async Task<ProviderTestResult> TestConnectionAsync(
        ModelProviderRecord record,
        string? overrideApiKey = null,
        CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var effective = record.WithProtocolView(record.GetEnabledEndpoints().FirstOrDefault()?.Protocol ?? record.Protocol);
            if (record.IsCodexSubscription && overrideApiKey is null)
            {
                var (subOk, subModels, subError) = await QueryCodexSubscriptionModelsAsync(effective, cancellationToken).ConfigureAwait(false);
                sw.Stop();
                return new ProviderTestResult(subOk, (int)sw.ElapsedMilliseconds, subError, subOk ? subModels.Count : null);
            }

            string? apiKey;
            if (overrideApiKey is null && TeamProviderIds.TryParse(record.Id, out var teamId, out var teamProtocol))
            {
                if (TeamBridge is not { } teamBridge)
                {
                    sw.Stop();
                    return new ProviderTestResult(false, (int)sw.ElapsedMilliseconds, "Octopus Team provider bridge is unavailable.");
                }

                var effectiveTeamProtocol = TeamProviderIds.IsTeamProvider(record.Id) && record.Endpoints.Count > 1
                    ? effective.Protocol
                    : teamProtocol;
                var runtime = await teamBridge.ResolveRuntimeEndpointAsync(teamId, effectiveTeamProtocol, cancellationToken).ConfigureAwait(false);
                if (runtime is null)
                {
                    sw.Stop();
                    return new ProviderTestResult(false, (int)sw.ElapsedMilliseconds, "Octopus Team session is signed out or unavailable.");
                }

                effective.BaseUrl = runtime.BaseUrl;
                apiKey = runtime.LocalApiKey;
            }
            else if (overrideApiKey is null && CoWorkProviderIds.IsCoWorkProvider(record.Id) && Cowork is { } cowork)
            {
                var runtime = await cowork.ResolveRuntimeEndpointAsync(effective.Protocol, cancellationToken).ConfigureAwait(false);
                if (runtime is null)
                {
                    sw.Stop();
                    return new ProviderTestResult(false, (int)sw.ElapsedMilliseconds, "CoWork is not linked or authorization expired.");
                }

                effective.BaseUrl = runtime.BaseUrl;
                apiKey = runtime.LocalApiKey;
            }
            else
            {
                apiKey = overrideApiKey ?? await ReadSecretAsync(record.Id, cancellationToken).ConfigureAwait(false);
            }

            var (ok, models, error) = await QueryModelsEndpointAsync(effective, apiKey, cancellationToken).ConfigureAwait(false);
            sw.Stop();
            return new ProviderTestResult(ok, (int)sw.ElapsedMilliseconds, error, ok ? models.Count : null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new ProviderTestResult(false, (int)sw.ElapsedMilliseconds, ex.Message);
        }
    }

    public async Task<IReadOnlyList<ManagedModelSpec>> FetchRemoteModelsAsync(
        ModelProviderRecord record,
        string? overrideApiKey = null,
        CancellationToken cancellationToken = default)
    {
        var enabledEndpoints = record.GetEnabledEndpoints();
        if (enabledEndpoints.Count == 0)
        {
            enabledEndpoints = [new ProviderProtocolEndpoint { Protocol = record.Protocol, BaseUrl = record.BaseUrl, Enabled = true, AuthEnvPreference = record.AuthEnvPreference }];
        }

        string? storedKey = null;
        var keyLoaded = false;

        // Try enabled endpoints in order (preferring OpenAI Chat/Responses which almost always expose /models, then Anthropic/Gemini).
        var ordered = enabledEndpoints
            .OrderBy(static e => e.Protocol switch
            {
                ProviderProtocol.OpenAIChat => 0,
                ProviderProtocol.OpenAIResponses => 1,
                ProviderProtocol.Gemini or ProviderProtocol.GeminiOfficialKey => 2,
                _ => 3,
            })
            .ToList();

        foreach (var endpoint in ordered)
        {
            var effective = record.WithProtocolView(endpoint.Protocol);
            if (record.IsCodexSubscription && overrideApiKey is null)
            {
                var (subOk, subModels, _) = await QueryCodexSubscriptionModelsAsync(effective, cancellationToken).ConfigureAwait(false);
                if (subOk && subModels.Count > 0)
                {
                    return subModels;
                }

                continue;
            }

            string? apiKey;
            if (overrideApiKey is null && TeamProviderIds.TryParse(record.Id, out var teamId, out _))
            {
                if (TeamBridge is not { } teamBridge) return [];
                var runtime = await teamBridge.ResolveRuntimeEndpointAsync(teamId, endpoint.Protocol, cancellationToken).ConfigureAwait(false);
                if (runtime is null) return [];
                effective.BaseUrl = runtime.BaseUrl;
                apiKey = runtime.LocalApiKey;
            }
            else if (overrideApiKey is null && CoWorkProviderIds.IsCoWorkProvider(record.Id) && Cowork is { } cowork)
            {
                var runtime = await cowork.ResolveRuntimeEndpointAsync(endpoint.Protocol, cancellationToken).ConfigureAwait(false);
                if (runtime is null) return [];
                effective.BaseUrl = runtime.BaseUrl;
                apiKey = runtime.LocalApiKey;
            }
            else
            {
                if (!keyLoaded)
                {
                    storedKey = overrideApiKey ?? await ReadSecretAsync(record.Id, cancellationToken).ConfigureAwait(false);
                    keyLoaded = true;
                }
                apiKey = storedKey;
            }

            var (ok, models, _) = await QueryModelsEndpointAsync(effective, apiKey, cancellationToken).ConfigureAwait(false);
            if (ok && models.Count > 0)
            {
                return models;
            }
        }

        return [];
    }

    public PinnedLaunchPreset PinPreset(PinnedLaunchPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        var copy = ClonePreset(preset);
        if (string.IsNullOrWhiteSpace(copy.Id))
        {
            copy.Id = GenerateShortId();
        }

        _store.Update(doc =>
        {
            var dup = doc.PinnedPresets.FirstOrDefault(p =>
                string.Equals(p.AgentId, copy.AgentId, StringComparison.Ordinal)
                && string.Equals(p.BackendRef, copy.BackendRef, StringComparison.Ordinal)
                && string.Equals(p.ModelId ?? "", copy.ModelId ?? "", StringComparison.Ordinal));
            if (dup is not null)
            {
                copy.Id = dup.Id;
                dup.Effort = copy.Effort;
                dup.CustomLabel = copy.CustomLabel;
            }
            else
            {
                doc.PinnedPresets.Add(copy);
            }
        });
        return copy;
    }

    public void UnpinPreset(string presetId)
    {
        if (string.IsNullOrWhiteSpace(presetId)) return;
        var trimmed = presetId.Trim();
        _store.Update(doc => doc.PinnedPresets.RemoveAll(p => string.Equals(p.Id, trimmed, StringComparison.Ordinal)));
    }

    private async Task<(bool Ok, IReadOnlyList<ManagedModelSpec> Models, string? Error)> QueryCodexSubscriptionModelsAsync(
        ModelProviderRecord record,
        CancellationToken cancellationToken)
    {
        if (Subscriptions is not { } subscriptions)
        {
            return (false, [], "Subscription service is unavailable.");
        }

        ResolvedSubscriptionCredentials creds;
        try
        {
            creds = await subscriptions.ResolveCredentialsAsync(record, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (SubscriptionAuthException ex)
        {
            return (false, [], ex.Message);
        }

        using (creds)
        {
            var baseUrl = ProviderRoute.BaseUrl(record);
            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri) || baseUri.Scheme is not ("http" or "https"))
            {
                return (false, [], "Invalid Base URL (must start with http:// or https://).");
            }

            var url = $"{baseUrl.TrimEnd('/')}/models?client_version={Uri.EscapeDataString(creds.ClientVersion)}";
            var currentCreds = creds;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                HttpClient? ownedClient = null;
                try
                {
                    var client = _httpClient;
                    if (client is null)
                    {
                        if (!string.IsNullOrWhiteSpace(currentCreds.HttpProxy))
                        {
                            ownedClient = CodexSubscriptionProtocol.CreateHttpClient(currentCreds.HttpProxy, RequestTimeout);
                            client = ownedClient;
                        }
                        else
                        {
                            client = baseUri.IsLoopback ? SharedLoopbackHttp.Value : SharedRemoteHttp.Value;
                        }
                    }

                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                    CodexGatewayShaping.ApplyCodexRequestHeaders(req, currentCreds, stream: false);
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    cts.CancelAfter(RequestTimeout);
                    using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);

                    if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized && attempt == 0 && currentCreds.CanRefresh)
                    {
                        currentCreds = await subscriptions.RefreshAfterUnauthorizedAsync(record, currentCreds.AccountId, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    if (!resp.IsSuccessStatusCode)
                    {
                        return (false, [], $"HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase})");
                    }

                    var body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                    var models = ParseModels(record.Protocol, body);
                    return (true, models, null);
                }
                catch (SubscriptionAuthException ex)
                {
                    return (false, [], ex.Message);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
                {
                    return (false, [], ex.Message);
                }
                finally
                {
                    ownedClient?.Dispose();
                }
            }

            return (false, [], "Unable to reach Codex subscription models endpoint.");
        }
    }

    private async Task<(bool Ok, IReadOnlyList<ManagedModelSpec> Models, string? Error)> QueryModelsEndpointAsync(
        ModelProviderRecord record,
        string? apiKey,
        CancellationToken cancellationToken)
    {
        var rawBase = ProviderRoute.BaseUrl(record);
        if (!Uri.TryCreate(rawBase, UriKind.Absolute, out var baseUri)
            || baseUri.Scheme is not ("http" or "https"))
        {
            return (false, [], "Invalid Base URL (must start with http:// or https://).");
        }

        var urls = BuildModelUrls(record.Protocol, rawBase);
        var client = _httpClient ?? (baseUri.IsLoopback ? SharedLoopbackHttp.Value : SharedRemoteHttp.Value);
        string? lastError = null;

        foreach (var url in urls)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                ApplyAuthHeaders(req, record, apiKey);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(RequestTimeout);
                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    lastError = $"HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase})";
                    continue;
                }
                var body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                var models = ParseModels(record.Protocol, body);
                return (true, models, null);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
            }
        }

        return (false, [], lastError ?? "Unable to reach provider endpoint.");
    }

    private static IReadOnlyList<string> BuildModelUrls(ProviderProtocol protocol, string baseUrl)
    {
        if (protocol is ProviderProtocol.Gemini or ProviderProtocol.GeminiOfficialKey)
        {
            return baseUrl.EndsWith("/v1beta", StringComparison.OrdinalIgnoreCase)
                ? [$"{baseUrl}/models"]
                : [$"{baseUrl}/v1beta/models", $"{baseUrl}/models"];
        }

        return baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? [$"{baseUrl}/models"]
            : [$"{baseUrl}/v1/models", $"{baseUrl}/models"];
    }

    internal static void ApplyAuthHeaders(HttpRequestMessage req, ModelProviderRecord record, string? apiKey) =>
        ProviderRoute.Authenticate(req, record, apiKey);

    public static IReadOnlyList<ManagedModelSpec> ParseModels(ProviderProtocol protocol, string json)
    {
        IReadOnlyList<ManagedModelSpec> parsed;
        if (protocol is ProviderProtocol.Gemini or ProviderProtocol.GeminiOfficialKey)
        {
            var gemini = ParseGeminiModels(json, protocol);
            parsed = gemini.Count > 0 ? gemini : ParseGatewayManagedModels(protocol, json);
        }
        else
        {
            parsed = ParseGatewayManagedModels(protocol, json);
        }

        foreach (var spec in parsed)
        {
            ModelCatalog.Enrich(spec);
        }

        return parsed;
    }

    private static IReadOnlyList<ManagedModelSpec> ParseGatewayManagedModels(ProviderProtocol protocol, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return [];

            // 1. Codex catalog / Magpie shape: { "models": [{ "slug", "display_name", "visibility", "priority", "supported_reasoning_levels" }] }
            if (root.TryGetProperty("models", out var modelsEl) && modelsEl.ValueKind == JsonValueKind.Array)
            {
                var entries = new List<(int Priority, int Order, ManagedModelSpec Spec)>();
                HashSet<string> seen = [with(StringComparer.Ordinal)];
                var index = 0;
                foreach (var item in modelsEl.EnumerateArray())
                {
                    index++;
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var visibility = TryJsonStr(item, "visibility");
                    if (string.Equals(visibility, "hide", StringComparison.OrdinalIgnoreCase)) continue;
                    var id = TryJsonStr(item, "slug") ?? TryJsonStr(item, "id") ?? TryJsonStr(item, "model");
                    if (string.IsNullOrWhiteSpace(id) || !seen.Add(id)) continue;
                    var label = TryJsonStr(item, "display_name") ?? TryJsonStr(item, "displayName") ?? TryJsonStr(item, "name");
                    if (!ModelCapabilityFilter.IsChatCapable(id, label, item)) continue;
                    var priority = item.TryGetProperty("priority", out var pEl) && pEl.TryGetInt32(out var p) ? p : int.MaxValue;
                    entries.Add((priority, index, new ManagedModelSpec
                    {
                        Id = id,
                        DisplayName = string.IsNullOrWhiteSpace(label) ? null : label,
                        Enabled = true,
                        SupportedEfforts = ModelEffortInference.InferEfforts(id, protocol, item),
                        ContextWindow = ModelEffortInference.TryExtractContextWindow(item),
                    }));
                }
                entries.Sort((a, b) =>
                {
                    var cmp = a.Priority.CompareTo(b.Priority);
                    return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
                });
                return entries.Select(e => e.Spec).ToList();
            }

            // 2. OpenAI / Anthropic / OpenRouter / NewAPI standard shape: { "data": [{ "id", "display_name"|"name", ... }] }
            if (root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Array)
            {
                var list = new List<ManagedModelSpec>();
                HashSet<string> seen = [with(StringComparer.Ordinal)];
                foreach (var item in dataEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    if (item.TryGetProperty("hidden", out var hiddenEl) && hiddenEl.ValueKind == JsonValueKind.True) continue;
                    var id = TryJsonStr(item, "id") ?? TryJsonStr(item, "model") ?? TryJsonStr(item, "slug");
                    if (string.IsNullOrWhiteSpace(id) || !seen.Add(id)) continue;
                    var label = TryJsonStr(item, "display_name") ?? TryJsonStr(item, "displayName") ?? TryJsonStr(item, "name");
                    if (!ModelCapabilityFilter.IsChatCapable(id, label, item)) continue;
                    list.Add(new ManagedModelSpec
                    {
                        Id = id,
                        DisplayName = string.IsNullOrWhiteSpace(label) ? null : label,
                        Enabled = true,
                        SupportedEfforts = ModelEffortInference.InferEfforts(id, protocol, item),
                        ContextWindow = ModelEffortInference.TryExtractContextWindow(item),
                    });
                }
                return list;
            }

            return [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string? TryJsonStr(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static IReadOnlyList<ManagedModelSpec> ParseGeminiModels(string json, ProviderProtocol protocol)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("models", out var modelsEl)
                || modelsEl.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var list = new List<ManagedModelSpec>();
            HashSet<string> seen = [with(StringComparer.Ordinal)];
            foreach (var item in modelsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var rawName = item.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(rawName)) continue;
                var id = rawName.StartsWith("models/", StringComparison.Ordinal) ? rawName["models/".Length..] : rawName;
                if (string.IsNullOrWhiteSpace(id) || !seen.Add(id)) continue;
                var display = item.TryGetProperty("displayName", out var dEl) && dEl.ValueKind == JsonValueKind.String ? dEl.GetString() : null;
                if (!ModelCapabilityFilter.IsChatCapable(id, display, item)) continue;
                list.Add(new ManagedModelSpec
                {
                    Id = id,
                    DisplayName = string.IsNullOrWhiteSpace(display) ? null : display,
                    Enabled = true,
                    SupportedEfforts = ModelEffortInference.InferEfforts(id, protocol, item),
                    ContextWindow = ModelEffortInference.TryExtractContextWindow(item),
                });
            }
            return list;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string GenerateShortId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));

    private static ModelProviderRecord CloneProvider(ModelProviderRecord p) => new()
    {
        Id = p.Id,
        Name = p.Name,
        ModelVendor = string.IsNullOrWhiteSpace(p.ModelVendor) ? null : p.ModelVendor.Trim().ToLowerInvariant(),
        AuthKind = p.AuthKind,
        Subscription = p.Subscription?.Clone(),
        Protocol = p.Protocol,
        BaseUrl = p.BaseUrl,
        Endpoints = p.Endpoints.Select(static ep => new ProviderProtocolEndpoint
        {
            Protocol = ep.Protocol,
            BaseUrl = ep.BaseUrl,
            Enabled = ep.Enabled,
            AuthEnvPreference = ep.AuthEnvPreference,
            Headers = new Dictionary<string, string>(ep.Headers, StringComparer.Ordinal),
        }).ToList(),
        AuthEnvPreference = p.AuthEnvPreference,
        Headers = new Dictionary<string, string>(p.Headers, StringComparer.Ordinal),
        Enabled = p.Enabled,
        IsolateConfigDir = p.IsolateConfigDir,
        AllowRemoteTunnel = p.AllowRemoteTunnel,
        EnableAutoModeServer = p.EnableAutoModeServer,
        ExternalId = p.ExternalId,
        Source = p.Source,
        CreatedAt = p.CreatedAt,
        ModelsSyncedAt = p.ModelsSyncedAt,
        Models = p.Models.Select(CloneModel).ToList(),
    };

    private static ManagedModelSpec CloneModel(ManagedModelSpec m) => new()
    {
        Id = m.Id,
        DisplayName = m.DisplayName,
        Enabled = m.Enabled,
        Tier = m.Tier,
        SupportedEfforts = m.SupportedEfforts is { Count: > 0 } ? [.. m.SupportedEfforts] : null,
        ContextWindow = m.ContextWindow,
        Protocols = m.Protocols is { Count: > 0 } ? [.. m.Protocols] : null,
    };

    private static PinnedLaunchPreset ClonePreset(PinnedLaunchPreset p) => new()
    {
        Id = p.Id,
        AgentId = p.AgentId,
        BackendRef = p.BackendRef,
        ModelId = p.ModelId,
        Effort = p.Effort,
        CustomLabel = p.CustomLabel,
    };
}
