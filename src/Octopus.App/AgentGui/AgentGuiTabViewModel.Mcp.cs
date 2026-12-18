using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Acp.Protocol;
using Octopus.Agents.Mcp;
using Octopus.App.Common.Abstractions;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Shell;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Mcp;
using TKCode.Arc;
using McpStatus = Octopus.Core.Mcp.McpServerStatus;

namespace Octopus.App.AgentGui;

/// <summary>Live runtime status row for one MCP server attached to (or skipped/dropped by) an agent session.</summary>
public sealed partial class SessionMcpItemViewModel : ObservableObject
{
    private readonly Func<McpServerRecord, CancellationToken, Task<McpProbeResult>>? _probeFunc;

    public SessionMcpItemViewModel(
        SessionMcpEntry entry,
        Func<McpServerRecord, CancellationToken, Task<McpProbeResult>>? probeFunc = null)
    {
        Entry = entry;
        _probeFunc = probeFunc;
    }

    public SessionMcpEntry Entry { get; }
    public string Name => Entry.Name;
    public string TransportBadge => McpTransportKinds.Normalize(Entry.Transport).ToUpperInvariant();
    public string EndpointSummary => Entry.EndpointSummary ?? "";
    public bool HasEndpointSummary => !string.IsNullOrWhiteSpace(Entry.EndpointSummary);
    public string? Reason => Entry.Reason;
    public bool HasReason => !string.IsNullOrWhiteSpace(Entry.Reason);
    public bool CanInspectTools => Entry.ProbeRecord is not null && _probeFunc is not null;

    public string SourceBadgeText => Entry.Source switch
    {
        SessionMcpSourceKind.Team => AppLangResources.Get(AppLangResourceKind.SessionMcpSourceTeam),
        SessionMcpSourceKind.TeamCloud => AppLangResources.Get(AppLangResourceKind.SessionMcpSourceTeamCloud),
        SessionMcpSourceKind.LegacyAcp => AppLangResources.Get(AppLangResourceKind.SessionMcpSourceLegacyAcp),
        SessionMcpSourceKind.BotConnector => AppLangResources.Get(AppLangResourceKind.SessionMcpSourceBot),
        SessionMcpSourceKind.BuiltIn => AppLangResources.Get(AppLangResourceKind.SessionMcpSourceBuiltIn),
        SessionMcpSourceKind.Plugin => AppLangResources.Get(AppLangResourceKind.SessionMcpSourcePlugin),
        _ => AppLangResources.Get(AppLangResourceKind.SessionMcpSourceUser),
    };

    public string StateBadgeText => Entry.State switch
    {
        SessionMcpLoadState.Loaded => AppLangResources.Get(AppLangResourceKind.SessionMcpStateLoaded),
        SessionMcpLoadState.SkippedUnsupportedTransport => AppLangResources.Get(AppLangResourceKind.SessionMcpStateSkipped),
        SessionMcpLoadState.SkippedInvalidConfig => AppLangResources.Get(AppLangResourceKind.SessionMcpStateInvalid),
        SessionMcpLoadState.FailedAndDropped => AppLangResources.Get(AppLangResourceKind.SessionMcpStateFailed),
        _ => AppLangResources.Get(AppLangResourceKind.SessionMcpStateLoaded),
    };

    public BadgeTone StateBadgeTone => Entry.State switch
    {
        SessionMcpLoadState.Loaded => BadgeTone.Success,
        SessionMcpLoadState.FailedAndDropped => BadgeTone.Danger,
        _ => BadgeTone.Warning,
    };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InspectToolsLabel))]
    public partial bool IsProbingTools { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InspectToolsLabel), nameof(ShowNoToolsHint))]
    public partial bool HasProbedTools { get; set; }

    [ObservableProperty] public partial bool IsToolsExpanded { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProbeError), nameof(ShowNoToolsHint))]
    public partial string? ProbeError { get; set; }

    public ObservableCollection<McpToolInfo> Tools { get; } = [];
    public bool HasTools => Tools.Count > 0;
    public bool HasProbeError => !string.IsNullOrWhiteSpace(ProbeError);
    public bool ShowNoToolsHint => HasProbedTools && !HasTools && !HasProbeError;

    public string InspectToolsLabel
    {
        get
        {
            if (IsProbingTools) return AppLangResources.Get(AppLangResourceKind.SessionMcpInspectingTools);
            if (HasProbedTools && Tools.Count > 0) return AppLangResources.Format(AppLangResourceKind.SessionMcpToolsCount, Tools.Count);
            return AppLangResources.Get(AppLangResourceKind.SessionMcpInspectTools);
        }
    }

    [RelayCommand]
    private async Task InspectToolsAsync()
    {
        if (IsProbingTools || Entry.ProbeRecord is null || _probeFunc is null) return;
        if (HasProbedTools && !HasProbeError)
        {
            IsToolsExpanded = !IsToolsExpanded;
            return;
        }

        IsProbingTools = true;
        ProbeError = null;
        try
        {
            var result = await _probeFunc(Entry.ProbeRecord, CancellationToken.None).ConfigureAwait(false);
            await UiDispatcher.Current.InvokeAsync(() =>
            {
                Tools.Clear();
                foreach (var tool in result.Tools)
                {
                    Tools.Add(tool);
                }
                ProbeError = result.Status == McpStatus.Failed ? result.Message : null;
                HasProbedTools = true;
                IsToolsExpanded = true;
                OnPropertyChanged(nameof(HasTools));
                OnPropertyChanged(nameof(InspectToolsLabel));
                OnPropertyChanged(nameof(ShowNoToolsHint));
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await UiDispatcher.Current.InvokeAsync(() =>
            {
                ProbeError = ex.Message;
                HasProbedTools = true;
                IsToolsExpanded = true;
                OnPropertyChanged(nameof(ShowNoToolsHint));
            });
        }
        finally
        {
            await UiDispatcher.Current.InvokeAsync(() => IsProbingTools = false);
        }
    }
}

/// <summary>Editable MCP toggle row inside an active ACP session's MCP details popover.</summary>
public sealed partial class SessionMcpToggleViewModel : ObservableObject
{
    private readonly Action _onChanged;
    private bool _suppress;

    public SessionMcpToggleViewModel(SessionMcpCandidate candidate, bool initialSelected, Action onChanged)
    {
        Candidate = candidate;
        _onChanged = onChanged;
        _suppress = true;
        IsSelected = initialSelected;
        _suppress = false;
    }

    public SessionMcpCandidate Candidate { get; }
    public string NormalizedName => Candidate.NormalizedName;
    public string DisplayName => string.IsNullOrWhiteSpace(Candidate.Record.Name) ? Candidate.NormalizedName : Candidate.Record.Name;
    public string TransportBadge => McpTransportKinds.Normalize(Candidate.Record.Transport).ToUpperInvariant();
    public bool IsDefaultEnabled => Candidate.IsDefaultEnabled;

    public string EndpointSummary => McpTransportKinds.Normalize(Candidate.Record.Transport) == McpTransportKinds.Stdio
        ? $"{Candidate.Record.Command} {string.Join(' ', Candidate.Record.Args)}".Trim()
        : (Candidate.Record.Url ?? "");

    public string? StatusTagText
    {
        get
        {
            if (Candidate.Record.IsTeamSourced) return AppLangResources.Get(AppLangResourceKind.LaunchMcpTeamTag);
            if (Candidate.Record.IsTeamCloudSourced) return AppLangResources.Get(AppLangResourceKind.LaunchMcpTeamCloudTag);
            if (!Candidate.IsGloballyEnabled) return AppLangResources.Get(AppLangResourceKind.LaunchMcpGloballyDisabledTag);
            if (!Candidate.IsAssignedToAgent) return AppLangResources.Get(AppLangResourceKind.LaunchMcpUnassignedTag);
            return null;
        }
    }

    public bool HasStatusTag => !string.IsNullOrEmpty(StatusTagText);

    [ObservableProperty] public partial bool IsSelected { get; set; }

    public void SetSelectedSilently(bool selected)
    {
        _suppress = true;
        IsSelected = selected;
        _suppress = false;
    }

    partial void OnIsSelectedChanged(bool value)
    {
        if (!_suppress)
        {
            _onChanged();
        }
    }
}

public sealed partial class AgentGuiTabViewModel
{
    private sealed record PlannedMcpMeta(
        SessionMcpSourceKind Source,
        string? EndpointSummary,
        McpServerRecord? ProbeRecord);

    [ObservableProperty] public partial bool IsMcpPopoverOpen { get; set; }

    public ObservableCollection<SessionMcpItemViewModel> SessionMcpServers { get; } = [];
    public ObservableCollection<SessionMcpToggleViewModel> SessionMcpEditChoices { get; } = [];

    public int LoadedMcpCount => SessionMcpServers.Count(static m => m.Entry.State == SessionMcpLoadState.Loaded);
    public int SkippedMcpCount => SessionMcpServers.Count(static m => m.Entry.State is SessionMcpLoadState.SkippedUnsupportedTransport or SessionMcpLoadState.SkippedInvalidConfig);
    public int FailedMcpCount => SessionMcpServers.Count(static m => m.Entry.State == SessionMcpLoadState.FailedAndDropped);
    public bool HasMcpIssues => SkippedMcpCount > 0 || FailedMcpCount > 0;
    public bool HasSessionMcpServers => SessionMcpServers.Count > 0;
    public bool HasEditableSessionMcps => SessionMcpEditChoices.Count > 0;
    public bool HasSessionMcpOverride => _item.Launch?.McpServers is not null;
    public bool ShowSessionMcpCountBadge => LoadedMcpCount > 0 || HasMcpIssues;
    public string SessionMcpCountBadgeText => LoadedMcpCount.ToString();

    public string SessionMcpOverrideBadgeText => HasSessionMcpOverride
        ? AppLangResources.Get(AppLangResourceKind.SessionMcpOverrideBadge)
        : AppLangResources.Get(AppLangResourceKind.SessionMcpDefaultBadge);

    public string SessionMcpSummaryText
    {
        get
        {
            var parts = new List<string>(3)
            {
                AppLangResources.Format(AppLangResourceKind.SessionMcpSummaryLoaded, LoadedMcpCount),
            };
            if (SkippedMcpCount > 0)
            {
                parts.Add(AppLangResources.Format(AppLangResourceKind.SessionMcpSummarySkipped, SkippedMcpCount));
            }
            if (FailedMcpCount > 0)
            {
                parts.Add(AppLangResources.Format(AppLangResourceKind.SessionMcpSummaryFailed, FailedMcpCount));
            }
            return string.Join(" · ", parts);
        }
    }

    public bool IsMcpEditDifferentFromDefault =>
        SessionMcpEditChoices.Any(static c => c.IsSelected != c.IsDefaultEnabled);

    public bool HasPendingMcpChanges
    {
        get
        {
            if (SessionMcpEditChoices.Count == 0) return false;
            var currentOverride = _item.Launch?.McpServers;
            if (currentOverride is null)
            {
                return IsMcpEditDifferentFromDefault;
            }
            HashSet<string> active = [with(StringComparer.OrdinalIgnoreCase)];
            foreach (var name in currentOverride)
            {
                if (!string.IsNullOrWhiteSpace(name))
                {
                    active.Add(BotCatalog.NormalizeMcpServerName(name));
                }
            }
            foreach (var choice in SessionMcpEditChoices)
            {
                if (choice.IsSelected != active.Contains(choice.NormalizedName))
                {
                    return true;
                }
            }
            return false;
        }
    }

    partial void OnIsMcpPopoverOpenChanged(bool value)
    {
        if (value)
        {
            RefreshEditableSessionMcps();
        }
    }

    [RelayCommand]
    private void ResetSessionMcpToDefault()
    {
        foreach (var choice in SessionMcpEditChoices)
        {
            choice.SetSelectedSilently(choice.IsDefaultEnabled);
        }
        NotifySessionMcpEditStateChanged();
    }

    [RelayCommand]
    private async Task ApplySessionMcpChangesAsync()
    {
        if (!HasPendingMcpChanges) return;
        var nextOverride = IsMcpEditDifferentFromDefault
            ? SessionMcpEditChoices.Where(static c => c.IsSelected).Select(static c => c.NormalizedName).ToList()
            : null;

        _item.Launch ??= new AgentLaunchOptions();
        _item.Launch.McpServers = nextOverride;
        _projects.SetItemMcpServers(_item.Id, nextOverride);
        _bots?.UpdateChatLaunch(_item.Id, chat => chat.McpServers = nextOverride is null ? null : [.. nextOverride]);
        NotifySessionMcpEditStateChanged();
        IsMcpPopoverOpen = false;
        await ReconnectAsync();
    }

    [RelayCommand]
    private void OpenMcpSettings()
    {
        IsMcpPopoverOpen = false;
        if (AppHost.Services.GetService(typeof(ISettingsNavigator)) is ISettingsNavigator navigator)
        {
            navigator.OpenSettings("mcp");
        }
    }

    private static Dictionary<string, PlannedMcpMeta> BuildPlannedMcpMetadata(
        IReadOnlyList<McpServerRecord> effectiveRecords,
        IReadOnlyList<AcpMcpServerConfig> userConfigs,
        IReadOnlyList<AcpMcpServerConfig> legacyAcpConfigs)
    {
        Dictionary<string, PlannedMcpMeta> meta = [with(StringComparer.OrdinalIgnoreCase)];
        Dictionary<string, McpServerRecord> recordsByName = [with(StringComparer.OrdinalIgnoreCase)];
        foreach (var rec in effectiveRecords)
        {
            if (rec is null || string.IsNullOrWhiteSpace(rec.Name)) continue;
            var norm = BotCatalog.NormalizeMcpServerName(rec.Name);
            if (!string.IsNullOrWhiteSpace(norm))
            {
                recordsByName.TryAdd(norm, rec);
            }
        }

        foreach (var cfg in legacyAcpConfigs)
        {
            if (cfg is null || string.IsNullOrWhiteSpace(cfg.Name)) continue;
            meta[cfg.Name.Trim()] = new PlannedMcpMeta(
                SessionMcpSourceKind.LegacyAcp,
                FormatAcpEndpointSummary(cfg),
                BuildProbeRecordFromAcpConfig(cfg));
        }

        foreach (var cfg in userConfigs)
        {
            if (cfg is null || string.IsNullOrWhiteSpace(cfg.Name)) continue;
            recordsByName.TryGetValue(cfg.Name, out var rec);
            var source = rec switch
            {
                { IsTeamSourced: true } => SessionMcpSourceKind.Team,
                { IsTeamCloudSourced: true } => SessionMcpSourceKind.TeamCloud,
                _ => SessionMcpSourceKind.User,
            };
            meta[cfg.Name.Trim()] = new PlannedMcpMeta(
                source,
                FormatAcpEndpointSummary(cfg),
                rec?.Clone() ?? BuildProbeRecordFromAcpConfig(cfg));
        }

        return meta;
    }

    private static void RegisterPlannedMcpMetadata(
        Dictionary<string, PlannedMcpMeta> meta,
        IReadOnlyList<AcpMcpServerConfig> configs,
        SessionMcpSourceKind source)
    {
        foreach (var cfg in configs)
        {
            if (cfg is null || string.IsNullOrWhiteSpace(cfg.Name)) continue;
            var probe = source is SessionMcpSourceKind.BotConnector
                ? BuildProbeRecordFromAcpConfig(cfg)
                : null;
            meta[cfg.Name.Trim()] = new PlannedMcpMeta(source, FormatAcpEndpointSummary(cfg), probe);
        }
    }

    private void ApplySessionMcpReport(
        IReadOnlyList<AcpMcpAttachmentStatus> attachments,
        IReadOnlyList<AcpMcpServerConfig> plannedConfigs,
        IReadOnlyDictionary<string, PlannedMcpMeta> metaByName)
    {
        var probeClient = TryGetMcpClient();
        Func<McpServerRecord, CancellationToken, Task<McpProbeResult>>? probeFunc = probeClient is null
            ? null
            : (record, ct) => probeClient.ProbeAsync(record, ct);

        SessionMcpServers.Clear();
        if (attachments.Count > 0)
        {
            foreach (var status in attachments)
            {
                metaByName.TryGetValue(status.Name, out var meta);
                var state = status.State switch
                {
                    AcpMcpAttachmentState.Loaded => SessionMcpLoadState.Loaded,
                    AcpMcpAttachmentState.SkippedUnsupportedTransport => SessionMcpLoadState.SkippedUnsupportedTransport,
                    AcpMcpAttachmentState.SkippedInvalidConfig => SessionMcpLoadState.SkippedInvalidConfig,
                    AcpMcpAttachmentState.FailedAndDropped => SessionMcpLoadState.FailedAndDropped,
                    _ => SessionMcpLoadState.Loaded,
                };
                var transport = !string.IsNullOrWhiteSpace(status.EffectiveTransport)
                    ? status.EffectiveTransport
                    : status.RequestedTransport;
                var entry = new SessionMcpEntry(
                    Name: status.Name,
                    Transport: transport,
                    EndpointSummary: meta?.EndpointSummary,
                    Source: meta?.Source ?? SessionMcpSourceKind.User,
                    State: state,
                    Reason: status.Reason,
                    ProbeRecord: meta?.ProbeRecord);
                SessionMcpServers.Add(new SessionMcpItemViewModel(entry, probeFunc));
            }
        }
        else if (plannedConfigs.Count > 0)
        {
            // Fallback for mock/stub IAcpSession implementations that do not populate McpAttachments.
            foreach (var cfg in plannedConfigs)
            {
                if (cfg is null || !cfg.Enabled || string.IsNullOrWhiteSpace(cfg.Name)) continue;
                var name = cfg.Name.Trim();
                metaByName.TryGetValue(name, out var meta);
                var entry = new SessionMcpEntry(
                    Name: name,
                    Transport: McpTransportKinds.Normalize(cfg.Transport),
                    EndpointSummary: meta?.EndpointSummary ?? FormatAcpEndpointSummary(cfg),
                    Source: meta?.Source ?? SessionMcpSourceKind.User,
                    State: SessionMcpLoadState.Loaded,
                    ProbeRecord: meta?.ProbeRecord);
                SessionMcpServers.Add(new SessionMcpItemViewModel(entry, probeFunc));
            }
        }

        NotifySessionMcpSummaryChanged();
        if (IsMcpPopoverOpen)
        {
            RefreshEditableSessionMcps();
        }
    }

    public void RefreshEditableSessionMcps()
    {
        SessionMcpEditChoices.Clear();
        var agentSettings = _settings.Current.Agents;
        var effectiveRecords = _teamConfig is not null
            ? _teamConfig.ResolveEffectiveMcpServers(_project, WorkingDirectory)
            : agentSettings.McpServers;
        var candidates = new List<SessionMcpCandidate>(
            new McpConfigInjector().ListSessionCandidates(effectiveRecords, AgentId, WorkingDirectory));

        if (agentSettings.AcpMcpServers is { Count: > 0 } legacyAcp)
        {
            var blockedSet = _teamConfig?.ResolveEnforcedPolicy(_project)?.BlockedMcpNames is { Count: > 0 } blocked
                ? new HashSet<string>(
                    blocked.Where(static n => !string.IsNullOrWhiteSpace(n))
                        .Select(static n => BotCatalog.NormalizeMcpServerName(n.Trim())),
                    StringComparer.OrdinalIgnoreCase)
                : null;
            HashSet<string> existing = [with(StringComparer.OrdinalIgnoreCase)];
            foreach (var c in candidates) existing.Add(c.NormalizedName);
            foreach (var legacy in legacyAcp)
            {
                if (legacy is null || string.IsNullOrWhiteSpace(legacy.Name)) continue;
                var norm = BotCatalog.NormalizeMcpServerName(legacy.Name);
                if (string.IsNullOrWhiteSpace(norm) || !existing.Add(norm)) continue;
                if (blockedSet is not null && blockedSet.Contains(norm)) continue;
                candidates.Add(new SessionMcpCandidate(
                    NormalizedName: norm,
                    Record: BuildProbeRecordFromAcpConfig(legacy),
                    IsDefaultEnabled: legacy.Enabled,
                    IsGloballyEnabled: legacy.Enabled,
                    IsAssignedToAgent: true));
            }
        }

        HashSet<string>? activeOverride = null;
        if (_item.Launch?.McpServers is { } currentOverride)
        {
            activeOverride = [with(StringComparer.OrdinalIgnoreCase)];
            foreach (var name in currentOverride)
            {
                if (!string.IsNullOrWhiteSpace(name))
                {
                    activeOverride.Add(BotCatalog.NormalizeMcpServerName(name));
                }
            }
        }

        foreach (var candidate in candidates)
        {
            var isSelected = activeOverride is not null
                ? activeOverride.Contains(candidate.NormalizedName)
                : candidate.IsDefaultEnabled;
            SessionMcpEditChoices.Add(new SessionMcpToggleViewModel(candidate, isSelected, NotifySessionMcpEditStateChanged));
        }

        NotifySessionMcpEditStateChanged();
    }

    private void NotifySessionMcpSummaryChanged()
    {
        OnPropertyChanged(nameof(LoadedMcpCount));
        OnPropertyChanged(nameof(SkippedMcpCount));
        OnPropertyChanged(nameof(FailedMcpCount));
        OnPropertyChanged(nameof(HasMcpIssues));
        OnPropertyChanged(nameof(HasSessionMcpServers));
        OnPropertyChanged(nameof(ShowSessionMcpCountBadge));
        OnPropertyChanged(nameof(SessionMcpCountBadgeText));
        OnPropertyChanged(nameof(SessionMcpSummaryText));
        OnPropertyChanged(nameof(HasSessionMcpOverride));
        OnPropertyChanged(nameof(SessionMcpOverrideBadgeText));
    }

    private void NotifySessionMcpEditStateChanged()
    {
        OnPropertyChanged(nameof(HasEditableSessionMcps));
        OnPropertyChanged(nameof(HasSessionMcpOverride));
        OnPropertyChanged(nameof(SessionMcpOverrideBadgeText));
        OnPropertyChanged(nameof(IsMcpEditDifferentFromDefault));
        OnPropertyChanged(nameof(HasPendingMcpChanges));
    }

    private static string FormatAcpEndpointSummary(AcpMcpServerConfig cfg)
    {
        var transport = string.IsNullOrWhiteSpace(cfg.Transport) ? McpTransportKinds.Stdio : cfg.Transport.Trim().ToLowerInvariant();
        if (transport is McpTransportKinds.Http or McpTransportKinds.Sse || (transport == "auto" && !string.IsNullOrWhiteSpace(cfg.Url)))
        {
            return cfg.Url ?? "";
        }
        return $"{cfg.Command} {string.Join(' ', cfg.Args ?? [])}".Trim();
    }

    private static McpServerRecord BuildProbeRecordFromAcpConfig(AcpMcpServerConfig cfg) => new()
    {
        Name = cfg.Name,
        Transport = McpTransportKinds.Normalize(cfg.Transport),
        Command = cfg.Command,
        Args = cfg.Args is null ? [] : [.. cfg.Args],
        Env = cfg.Env is null ? new(StringComparer.Ordinal) : new Dictionary<string, string>(cfg.Env, StringComparer.Ordinal),
        Url = cfg.Url,
        Headers = cfg.Headers is null ? new(StringComparer.Ordinal) : new Dictionary<string, string>(cfg.Headers, StringComparer.Ordinal),
        Enabled = cfg.Enabled,
    };

    private static IMcpClient? TryGetMcpClient()
    {
        try
        {
            return AppHost.Services.GetService(typeof(IMcpClient)) as IMcpClient;
        }
        catch
        {
            return null;
        }
    }
}
