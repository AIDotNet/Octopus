using Octopus.Core.Agents;

namespace Octopus.Agents.Providers;

/// <summary>One planned provider import entry paired with any detected conflict against existing providers.</summary>
public sealed class ProviderImportPlanItem
{
    public required ProviderImportItem Source { get; init; }
    public ModelProviderRecord? MatchedExisting { get; init; }
    public string? ConflictReason { get; init; }
    public bool Selected { get; set; } = true;
    public ProviderImportConflictAction ConflictAction { get; set; } = ProviderImportConflictAction.CreateNew;
    public string Name { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public string? ApiKey { get; set; }
    public List<ManagedModelSpec> Models { get; init; } = [];
    public List<string> PinAgents { get; init; } = [];
}

/// <summary>Result of importing a single planned provider entry.</summary>
public sealed record ProviderImportCommitItemResult(
    ModelProviderRecord SavedRecord,
    bool WasUpdated,
    int DiscoveredModelCount,
    string? ModelFetchWarning = null);

/// <summary>Aggregate result of committing a <see cref="ProviderImportPlanItem"/> batch.</summary>
public sealed record ProviderImportCommitResult(
    IReadOnlyList<ProviderImportCommitItemResult> Imported,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Plans and executes OPIP v1 provider imports: matches conflicts against existing managed providers (skipping
/// built-in CoWork providers), applies built-in preset defaults when requested, persists secrets solely through
/// <see cref="IModelProviderService"/>, optionally fetches <c>/models</c> and infers Claude tier slots, and pins
/// quick-launch presets (design/25-提供商深链导入协议.md §6.2).
/// </summary>
public static class ProviderImportPlanner
{
    public static IReadOnlyList<ProviderImportPlanItem> BuildPlan(
        ProviderImportPayload payload,
        IReadOnlyList<ModelProviderRecord> existingProviders)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(existingProviders);

        var eligibleExisting = existingProviders
            .Where(p => !CoWorkProviderIds.IsCoWorkProvider(p.Id))
            .ToList();

        List<ProviderImportPlanItem> plan = [with(capacity: payload.Items.Count)];
        foreach (var item in payload.Items)
        {
            var mergedModels = MergePresetModels(item);
            var (matched, reason) = FindConflict(item, eligibleExisting);

            plan.Add(new ProviderImportPlanItem
            {
                Source = item,
                MatchedExisting = matched,
                ConflictReason = reason,
                Selected = item.SelectedByDefault,
                // Security invariant: never silently overwrite an existing provider by default.
                ConflictAction = ProviderImportConflictAction.CreateNew,
                Name = item.Name,
                BaseUrl = item.BaseUrl,
                ApiKey = item.ApiKey,
                Models = mergedModels,
                PinAgents = [.. item.PinAgents],
            });
        }
        return plan;
    }

    public static async Task<ProviderImportCommitResult> CommitAsync(
        IReadOnlyList<ProviderImportPlanItem> planItems,
        IModelProviderService providers,
        IAgentCatalog catalog,
        IReadOnlyCollection<string>? installedAgentIds = null,
        string? sourceTag = null,
        bool fetchRemoteModels = true,
        bool pinToLauncher = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(planItems);
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(catalog);

        var selected = planItems.Where(p => p.Selected).ToList();
        List<ProviderImportCommitItemResult> results = [with(capacity: selected.Count)];
        var warnings = new List<string>();
        var existingSnapshot = providers.ListProviders();
        var usedNames = new HashSet<string>(existingSnapshot.Select(p => p.Name), StringComparer.OrdinalIgnoreCase);

        foreach (var item in selected)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var baseUrl = item.Source.Protocol == ProviderProtocol.GeminiOfficialKey
                ? "https://generativelanguage.googleapis.com"
                : (item.BaseUrl ?? "").Trim().TrimEnd('/');

            if (item.Source.Protocol != ProviderProtocol.GeminiOfficialKey
                && !ProviderImportLink.TryValidateEndpointUrl(baseUrl, out _, out _, out var urlError))
            {
                throw new InvalidOperationException($"Invalid Base URL for '{item.Name}': {urlError}");
            }

            var existingToUpdate = item.ConflictAction == ProviderImportConflictAction.UpdateExisting
                && item.MatchedExisting is { } matched
                && !CoWorkProviderIds.IsCoWorkProvider(matched.Id)
                ? providers.Find(matched.Id)
                : null;

            var isUpdate = existingToUpdate is not null;
            var name = string.IsNullOrWhiteSpace(item.Name)
                ? (item.Source.TargetHost ?? "Imported Provider")
                : item.Name.Trim();
            if (!isUpdate)
            {
                name = EnsureUniqueName(name, usedNames);
            }
            usedNames.Add(name);

            var models = CloneModels(item.Models);
            if (isUpdate && existingToUpdate is not null && models.Count == 0)
            {
                models = CloneModels(existingToUpdate.Models);
            }

            var recordEndpoints = item.Source.Endpoints is { Count: > 0 }
                ? item.Source.Endpoints.Select(static e => new ProviderProtocolEndpoint
                {
                    Protocol = e.Protocol,
                    BaseUrl = e.BaseUrl,
                    Enabled = e.Enabled,
                    AuthEnvPreference = e.AuthEnvPreference,
                    Headers = new Dictionary<string, string>(e.Headers, StringComparer.Ordinal),
                }).ToList()
                : new List<ProviderProtocolEndpoint>
                {
                    new()
                    {
                        Protocol = item.Source.Protocol,
                        BaseUrl = baseUrl,
                        Enabled = true,
                        AuthEnvPreference = item.Source.Protocol == ProviderProtocol.Anthropic
                            ? (item.Source.AuthEnvPreference ?? existingToUpdate?.AuthEnvPreference ?? "ANTHROPIC_AUTH_TOKEN")
                            : null,
                    },
                };

            var record = new ModelProviderRecord
            {
                Id = isUpdate ? existingToUpdate!.Id : "",
                Name = name,
                Protocol = item.Source.Protocol,
                BaseUrl = baseUrl,
                Endpoints = recordEndpoints,
                AuthEnvPreference = item.Source.Protocol == ProviderProtocol.Anthropic
                    ? (item.Source.AuthEnvPreference ?? existingToUpdate?.AuthEnvPreference ?? "ANTHROPIC_AUTH_TOKEN")
                    : null,
                Headers = new Dictionary<string, string>(item.Source.Headers, StringComparer.Ordinal),
                Enabled = true,
                IsolateConfigDir = item.Source.IsolateConfigDir,
                AllowRemoteTunnel = item.Source.AllowRemoteTunnel,
                EnableAutoModeServer = recordEndpoints.Any(static e => e.Protocol == ProviderProtocol.Anthropic) && item.Source.EnableAutoModeServer,
                ExternalId = item.Source.ExternalId ?? existingToUpdate?.ExternalId,
                Source = sourceTag ?? existingToUpdate?.Source ?? "deep-link",
                Models = models,
                ModelsSyncedAt = existingToUpdate?.ModelsSyncedAt,
            };
            record.SyncLegacyFieldsFromEndpoints();

            var apiKeyToSave = string.IsNullOrWhiteSpace(item.ApiKey) ? null : item.ApiKey.Trim();
            ModelEffortInference.FillMissingEfforts(record.Models, record.Protocol);
            if (record.Protocol == ProviderProtocol.Anthropic)
            {
                InferAnthropicTiers(record.Models);
            }

            var saved = await providers.SaveAsync(record, apiKeyToSave, cancellationToken).ConfigureAwait(false);

            var discoveredCount = 0;
            string? fetchWarning = null;
            if (fetchRemoteModels && !string.IsNullOrWhiteSpace(saved.BaseUrl))
            {
                try
                {
                    var remote = await providers.FetchRemoteModelsAsync(saved, apiKeyToSave, cancellationToken).ConfigureAwait(false);
                    discoveredCount = remote.Count;
                    if (remote.Count > 0)
                    {
                        var merged = MergeDiscoveredModels(saved.Models, remote, saved.Protocol);
                        ModelEffortInference.FillMissingEfforts(merged, saved.Protocol);
                        if (saved.Protocol == ProviderProtocol.Anthropic)
                        {
                            InferAnthropicTiers(merged);
                        }
                        saved.Models = merged;
                        saved.ModelsSyncedAt = DateTimeOffset.UtcNow;
                        saved = await providers.SaveAsync(saved, newApiKey: null, cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    fetchWarning = ex.Message;
                    warnings.Add($"{saved.Name}: {ex.Message}");
                }
            }

            if (pinToLauncher)
            {
                PinCompatibleAgents(saved, item.PinAgents, providers, catalog, installedAgentIds);
            }

            results.Add(new ProviderImportCommitItemResult(saved, isUpdate, discoveredCount, fetchWarning));
        }

        return new ProviderImportCommitResult(results, warnings);
    }

    /// <summary>
    /// Heuristically fills unassigned Anthropic Flagship / Balanced / Fast model tier slots so Claude Code sub-tasks
    /// never fall back to missing upstream model IDs.
    /// </summary>
    public static void InferAnthropicTiers(List<ManagedModelSpec> models)
    {
        if (models.Count == 0) return;

        var enabled = models.Where(m => m.Enabled).ToList();
        if (enabled.Count == 0) return;

        var hasFlagship = enabled.Any(m => m.Tier == ModelSlotTier.Flagship);
        var hasBalanced = enabled.Any(m => m.Tier == ModelSlotTier.Balanced);
        var hasFast = enabled.Any(m => m.Tier == ModelSlotTier.Fast);

        if (!hasFlagship)
        {
            var pick = enabled.FirstOrDefault(m => m.Tier == ModelSlotTier.None && MatchesAny(m.Id, "opus", "reasoner", "pro", "max"));
            pick?.Tier = ModelSlotTier.Flagship;
        }
        if (!hasBalanced)
        {
            var pick = enabled.FirstOrDefault(m => m.Tier == ModelSlotTier.None && MatchesAny(m.Id, "sonnet", "coder", "chat"));
            pick?.Tier = ModelSlotTier.Balanced;
        }
        if (!hasFast)
        {
            var pick = enabled.FirstOrDefault(m => m.Tier == ModelSlotTier.None && MatchesAny(m.Id, "haiku", "mini", "flash", "air", "turbo", "lightning"));
            pick?.Tier = ModelSlotTier.Fast;
        }
    }

    /// <summary>Builds a draft <see cref="ModelProviderRecord"/> for opening inside the Settings provider editor.</summary>
    public static ModelProviderRecord BuildEditorDraft(ProviderImportPlanItem item, string? sourceTag = null)
    {
        var models = CloneModels(item.Models);
        ModelEffortInference.FillMissingEfforts(models, item.Source.Protocol);
        return new ModelProviderRecord
        {
            Id = item.ConflictAction == ProviderImportConflictAction.UpdateExisting && item.MatchedExisting is { } m ? m.Id : "",
            Name = string.IsNullOrWhiteSpace(item.Name) ? (item.Source.TargetHost ?? "Imported Provider") : item.Name.Trim(),
            Protocol = item.Source.Protocol,
            BaseUrl = (item.BaseUrl ?? "").Trim().TrimEnd('/'),
            AuthEnvPreference = item.Source.Protocol == ProviderProtocol.Anthropic
                ? (item.Source.AuthEnvPreference ?? "ANTHROPIC_AUTH_TOKEN")
                : null,
            Headers = new Dictionary<string, string>(item.Source.Headers, StringComparer.Ordinal),
            Enabled = true,
            IsolateConfigDir = item.Source.IsolateConfigDir,
            AllowRemoteTunnel = item.Source.AllowRemoteTunnel,
            EnableAutoModeServer = item.Source.Protocol == ProviderProtocol.Anthropic && item.Source.EnableAutoModeServer,
            ExternalId = item.Source.ExternalId,
            Source = sourceTag ?? "deep-link",
            Models = models,
        };
    }

    /// <summary>Merges selected multi-protocol fan-out plan items into a single unified multi-protocol plan item.</summary>
    public static IReadOnlyList<ProviderImportPlanItem> CollapseFanOutItems(IReadOnlyList<ProviderImportPlanItem> planItems, string? unifiedName = null)
    {
        var selected = planItems.Where(static p => p.Selected).ToList();
        if (selected.Count <= 1) return planItems;

        var first = selected[0];
        var endpoints = new List<ProviderProtocolEndpoint>(selected.Count);
        var seen = new HashSet<ProviderProtocol>();
        var mergedModels = new List<ManagedModelSpec>();
        var seenModels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mergedPins = new List<string>();
        var seenPins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in selected)
        {
            if (seen.Add(item.Source.Protocol))
            {
                endpoints.Add(new ProviderProtocolEndpoint
                {
                    Protocol = item.Source.Protocol,
                    BaseUrl = item.Source.Protocol == ProviderProtocol.GeminiOfficialKey
                        ? "https://generativelanguage.googleapis.com"
                        : (item.BaseUrl ?? "").Trim().TrimEnd('/'),
                    Enabled = true,
                    AuthEnvPreference = item.Source.AuthEnvPreference,
                });
            }

            foreach (var model in item.Models)
            {
                if (!string.IsNullOrWhiteSpace(model.Id) && seenModels.Add(model.Id))
                {
                    mergedModels.Add(new ManagedModelSpec
                    {
                        Id = model.Id,
                        DisplayName = model.DisplayName,
                        Enabled = model.Enabled,
                        Tier = model.Tier,
                        SupportedEfforts = model.SupportedEfforts is { Count: > 0 } ? [.. model.SupportedEfforts] : null,
                        ContextWindow = model.ContextWindow,
                        Protocols = model.Protocols is { Count: > 0 } ? [.. model.Protocols] : null,
                    });
                }
            }

            foreach (var pin in item.PinAgents)
            {
                if (!string.IsNullOrWhiteSpace(pin) && seenPins.Add(pin))
                {
                    mergedPins.Add(pin);
                }
            }
        }

        var cleanName = !string.IsNullOrWhiteSpace(unifiedName)
            ? unifiedName.Trim()
            : StripProtocolSuffix(first.Name);

        var combinedSource = new ProviderImportItem
        {
            ExternalId = first.Source.ExternalId?.Split(':')[0],
            Name = cleanName,
            Protocol = endpoints[0].Protocol,
            BaseUrl = endpoints[0].BaseUrl,
            Endpoints = endpoints,
            ApiKey = first.ApiKey ?? first.Source.ApiKey,
            AuthEnvPreference = first.Source.AuthEnvPreference,
            Headers = new Dictionary<string, string>(first.Source.Headers, StringComparer.Ordinal),
            IsolateConfigDir = first.Source.IsolateConfigDir,
            AllowRemoteTunnel = first.Source.AllowRemoteTunnel,
            EnableAutoModeServer = selected.Any(static s => s.Source.EnableAutoModeServer),
            PresetId = first.Source.PresetId,
            SelectedByDefault = true,
            IsInsecureHttp = selected.Any(static s => s.Source.IsInsecureHttp),
            TargetHost = first.Source.TargetHost,
            Models = mergedModels,
            PinAgents = mergedPins,
        };

        return
        [
            new ProviderImportPlanItem
            {
                Source = combinedSource,
                MatchedExisting = first.MatchedExisting,
                ConflictReason = first.ConflictReason,
                Selected = true,
                ConflictAction = first.ConflictAction,
                Name = cleanName,
                BaseUrl = endpoints[0].BaseUrl,
                ApiKey = first.ApiKey,
                Models = mergedModels,
                PinAgents = mergedPins,
            },
        ];
    }

    private static string StripProtocolSuffix(string name)
    {
        var trimmed = (name ?? "").Trim();
        var open = trimmed.LastIndexOf(" (", StringComparison.Ordinal);
        return open > 0 && trimmed.EndsWith(')') ? trimmed[..open].Trim() : trimmed;
    }

    private static List<ManagedModelSpec> MergePresetModels(ProviderImportItem item)
    {
        var result = CloneModels(item.Models);
        if (string.IsNullOrWhiteSpace(item.PresetId))
        {
            return result;
        }

        var preset = ProviderPresets.FindByIdOrAlias(item.PresetId);
        if (preset is null)
        {
            return result;
        }

        var seen = new HashSet<string>(result.Select(m => m.Id), StringComparer.Ordinal);
        foreach (var presetModel in preset.DefaultModels)
        {
            if (seen.Add(presetModel.Id))
            {
                result.Add(new ManagedModelSpec
                {
                    Id = presetModel.Id,
                    DisplayName = presetModel.DisplayName,
                    Enabled = presetModel.Enabled,
                    Tier = presetModel.Tier,
                    SupportedEfforts = presetModel.SupportedEfforts is { Count: > 0 } ? [.. presetModel.SupportedEfforts] : null,
                    ContextWindow = presetModel.ContextWindow,
                });
            }
        }
        return result;
    }

    private static (ModelProviderRecord? Match, string? Reason) FindConflict(
        ProviderImportItem item,
        IReadOnlyList<ModelProviderRecord> existing)
    {
        if (!string.IsNullOrWhiteSpace(item.ExternalId))
        {
            var byExt = existing.FirstOrDefault(p =>
                p.Protocol == item.Protocol
                && string.Equals(p.ExternalId, item.ExternalId, StringComparison.OrdinalIgnoreCase));
            if (byExt is not null)
            {
                return (byExt, "externalId");
            }
        }

        var normBase = (item.BaseUrl ?? "").Trim().TrimEnd('/');
        if (normBase.Length > 0)
        {
            var byUrl = existing.FirstOrDefault(p =>
                p.Protocol == item.Protocol
                && string.Equals((p.BaseUrl ?? "").Trim().TrimEnd('/'), normBase, StringComparison.OrdinalIgnoreCase));
            if (byUrl is not null)
            {
                return (byUrl, "baseUrl");
            }
        }

        var byName = existing.FirstOrDefault(p =>
            p.Protocol == item.Protocol
            && string.Equals(p.Name.Trim(), item.Name.Trim(), StringComparison.OrdinalIgnoreCase));
        if (byName is not null)
        {
            return (byName, "name");
        }

        return (null, null);
    }

    private static List<ManagedModelSpec> MergeDiscoveredModels(
        IReadOnlyList<ManagedModelSpec> existing,
        IReadOnlyList<ManagedModelSpec> remote,
        ProviderProtocol protocol)
    {
        var merged = CloneModels(existing);
        var byId = new Dictionary<string, ManagedModelSpec>(StringComparer.Ordinal);
        foreach (var model in merged)
        {
            byId.TryAdd(model.Id, model);
        }
        foreach (var spec in remote)
        {
            if (byId.TryGetValue(spec.Id, out var existingModel))
            {
                if (existingModel.SupportedEfforts is not { Count: > 0 })
                {
                    existingModel.SupportedEfforts = spec.SupportedEfforts is { Count: > 0 }
                        ? [.. spec.SupportedEfforts]
                        : ModelEffortInference.InferEfforts(spec.Id, protocol);
                }
                if (existingModel.ContextWindow is null && spec.ContextWindow is > 0)
                {
                    existingModel.ContextWindow = spec.ContextWindow;
                }
                continue;
            }
            if (merged.Count >= ProviderImportLink.MaxModelsPerProvider) break;
            var added = new ManagedModelSpec
            {
                Id = spec.Id,
                DisplayName = spec.DisplayName,
                Enabled = spec.Enabled,
                Tier = spec.Tier,
                SupportedEfforts = spec.SupportedEfforts is { Count: > 0 }
                    ? [.. spec.SupportedEfforts]
                    : ModelEffortInference.InferEfforts(spec.Id, protocol),
                ContextWindow = spec.ContextWindow,
            };
            merged.Add(added);
            byId[added.Id] = added;
        }
        return merged;
    }

    private static void PinCompatibleAgents(
        ModelProviderRecord saved,
        IReadOnlyList<string> requestedAgents,
        IModelProviderService providers,
        IAgentCatalog catalog,
        IReadOnlyCollection<string>? installedAgentIds)
    {
        var compatibleDefs = catalog.Definitions
            .Where(d => ManagedClientConfiguration.Supports(d, saved))
            .ToList();
        if (compatibleDefs.Count == 0) return;

        var defaultModel = saved.Models.FirstOrDefault(m => m.Enabled)?.Id;
        var targets = new List<string>();

        if (requestedAgents.Count > 0)
        {
            foreach (var req in requestedAgents)
            {
                var match = compatibleDefs.FirstOrDefault(d => string.Equals(d.Id, req, StringComparison.OrdinalIgnoreCase));
                if (match is not null && !targets.Contains(match.Id, StringComparer.OrdinalIgnoreCase))
                {
                    targets.Add(match.Id);
                }
            }
        }

        if (targets.Count == 0)
        {
            var preferred = installedAgentIds is { Count: > 0 }
                ? compatibleDefs.FirstOrDefault(d => installedAgentIds.Contains(d.Id)) ?? compatibleDefs[0]
                : compatibleDefs[0];
            targets.Add(preferred.Id);
        }

        foreach (var agentId in targets)
        {
            providers.PinPreset(new PinnedLaunchPreset
            {
                AgentId = agentId,
                BackendRef = AgentBackendRefs.Provider(saved.Id),
                ModelId = defaultModel,
            });
        }
    }

    private static string EnsureUniqueName(string desired, HashSet<string> usedNames)
    {
        if (!usedNames.Contains(desired)) return desired;
        for (var i = 2; i < 1000; i++)
        {
            var candidate = $"{desired} ({i})";
            if (!usedNames.Contains(candidate)) return candidate;
        }
        return $"{desired} ({Guid.NewGuid().ToString("N")[..4]})";
    }

    private static bool MatchesAny(string value, params string[] keywords)
    {
        foreach (var kw in keywords)
        {
            if (value.Contains(kw, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static List<ManagedModelSpec> CloneModels(IReadOnlyList<ManagedModelSpec> models) =>
        models.Select(m => new ManagedModelSpec
        {
            Id = m.Id,
            DisplayName = m.DisplayName,
            Enabled = m.Enabled,
            Tier = m.Tier,
            SupportedEfforts = m.SupportedEfforts is { Count: > 0 } ? [.. m.SupportedEfforts] : null,
            ContextWindow = m.ContextWindow,
        }).ToList();
}
