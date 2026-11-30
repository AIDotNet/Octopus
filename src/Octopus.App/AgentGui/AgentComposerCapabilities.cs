using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Acp.Dialects;
using Octopus.Acp.Protocol;
using Octopus.App.Common;
using Octopus.App.Launcher;
using Octopus.App.Localization;
using Octopus.App.Settings;
using Octopus.Core.Agents;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.AgentGui;

/// <summary>One selectable slash command shown in the composer's <c>/</c> popup.</summary>
public sealed partial class SlashCommandSuggestion(string name, string description, string? inputHint, bool isSkill) : ObservableObject
{
    public string Name { get; } = name;
    public string Description { get; } = description;
    public string? InputHint { get; } = inputHint;
    public bool IsSkill { get; } = isSkill;
    public string DisplayName => $"/{Name}";

    [ObservableProperty] public partial bool IsSelected { get; set; }
}

/// <summary>One selectable item shown in the composer's unified <c>@</c> mention popup (active session, installed agent, or workspace file).</summary>
public sealed partial class FileMentionSuggestion : ObservableObject
{
    public FileMentionSuggestion(string relativePath, string fullPath)
        : this("file", fullPath, relativePath, null, ExtractDirectory(relativePath), null)
    {
    }

    public FileMentionSuggestion(
        string kind,
        string targetId,
        string displayName,
        string? agentId = null,
        string? subtitle = null,
        string? status = null)
    {
        Kind = kind;
        TargetId = targetId;
        RelativePath = displayName;
        FullPath = targetId;
        AgentId = agentId;
        Subtitle = subtitle;
        Status = status;
    }

    /// <summary><c>session</c>, <c>agent</c>, or <c>file</c>.</summary>
    public string Kind { get; }
    public string TargetId { get; }
    public string RelativePath { get; }
    public string FullPath { get; }
    public string? AgentId { get; }
    public string? Subtitle { get; }
    public string? Status { get; }

    public bool IsSession => Kind == "session";
    public bool IsAgent => Kind == "agent";
    public bool IsFile => Kind == "file";
    public bool HasAgentIcon => !string.IsNullOrWhiteSpace(AgentId);
    public bool HasSubtitle => !string.IsNullOrWhiteSpace(Subtitle);
    public string DisplayName => IsSession
        ? $"@{RelativePath}"
        : IsAgent
            ? $"@{RelativePath}"
            : ExtractFileName(RelativePath);
    public string KindBadge => Kind switch
    {
        "session" => "会话",
        "agent" => "智能体",
        _ => "",
    };
    public bool HasKindBadge => KindBadge.Length > 0;

    [ObservableProperty] public partial bool IsSelected { get; set; }

    private static string ExtractFileName(string relativePath)
    {
        var slash = relativePath.LastIndexOf('/');
        return slash >= 0 && slash + 1 < relativePath.Length ? relativePath[(slash + 1)..] : relativePath;
    }

    private static string? ExtractDirectory(string relativePath)
    {
        var slash = relativePath.LastIndexOf('/');
        return slash > 0 ? relativePath[..slash] : null;
    }
}

/// <summary>One selectable item displayed inside a composer popover picker (Mode, Permission, Model, or Effort).</summary>
public sealed partial class ComposerChoiceItem : ObservableObject
{
    private readonly Action<string> _select;

    public ComposerChoiceItem(
        string id,
        string label,
        Action<string> select,
        string? description = null,
        string? meta = null,
        LucideIconKind? icon = null,
        bool isDanger = false,
        string? modelIconKey = null)
    {
        Id = id;
        Label = label;
        Description = description;
        Meta = meta;
        Icon = icon;
        IsDanger = isDanger;
        ModelIconKey = modelIconKey;
        _select = select;
    }

    public string Id { get; }
    public string Label { get; }
    public string? Description { get; }
    public string? Meta { get; }
    public LucideIconKind? Icon { get; }
    public string? ModelIconKey { get; }
    public bool HasIcon => Icon.HasValue;
    public LucideIconKind DisplayIcon => Icon ?? LucideIconKind.Circle;
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
    public bool HasMeta => !string.IsNullOrWhiteSpace(Meta);
    public bool IsDanger { get; }

    [ObservableProperty] public partial bool IsSelected { get; set; }

    [RelayCommand]
    private void Select() => _select(Id);
}

/// <summary>Generic custom ACP <c>session/configOptions</c> item rendered inside the Composer Options popover.</summary>
public sealed partial class CustomConfigOptionViewModel : ObservableObject
{
    private readonly Func<string, string, Task>? _onSelectChanged;
    private readonly Func<string, bool, Task>? _onBoolChanged;

    public CustomConfigOptionViewModel(
        AcpSessionConfigOption option,
        Func<string, string, Task>? onSelectChanged,
        Func<string, bool, Task>? onBoolChanged)
    {
        Id = option.Id;
        Name = string.IsNullOrWhiteSpace(option.Name) ? option.Id : option.Name;
        Description = option.Description;
        IsBoolean = string.Equals(option.Type, "boolean", StringComparison.OrdinalIgnoreCase);

        // Assign initial values before wiring callbacks so seeding does not emit outbound RPCs.
        BoolValue = option.CurrentBoolValue ?? string.Equals(option.CurrentValue, "true", StringComparison.OrdinalIgnoreCase);
        SelectedValue = option.CurrentValue ?? option.Options.FirstOrDefault()?.Value ?? "";
        foreach (var opt in option.Options)
        {
            Choices.Add(new ComposerChoiceItem(opt.Value, opt.Name, ChooseValue, opt.Description, opt.GroupName)
            {
                IsSelected = opt.Value == SelectedValue,
            });
        }

        _onSelectChanged = onSelectChanged;
        _onBoolChanged = onBoolChanged;
    }

    public string Id { get; }
    public string Name { get; }
    public string? Description { get; }
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
    public bool IsBoolean { get; }
    public bool IsSelect => !IsBoolean && Choices.Count > 0;
    public ObservableCollection<ComposerChoiceItem> Choices { get; } = [];

    [ObservableProperty] public partial bool BoolValue { get; set; }
    [ObservableProperty] public partial string SelectedValue { get; set; } = "";

    public string SelectedLabel =>
        Choices.FirstOrDefault(c => c.Id == SelectedValue)?.Label ?? SelectedValue;

    private void ChooseValue(string value)
    {
        if (SelectedValue == value) return;
        SelectedValue = value;
    }

    partial void OnBoolValueChanged(bool value)
    {
        if (!IsBoolean) return;
        if (_onBoolChanged is not null) _ = _onBoolChanged(Id, value);
    }

    partial void OnSelectedValueChanged(string value)
    {
        foreach (var c in Choices) c.IsSelected = c.Id == value;
        OnPropertyChanged(nameof(SelectedLabel));
        if (IsBoolean || string.IsNullOrEmpty(value)) return;
        if (_onSelectChanged is not null) _ = _onSelectChanged(Id, value);
    }
}

/// <summary>
/// Reactive capability model for the compact Style A composer.
/// Every button, selector, and toggle in the input box is dynamically computed from the current agent's catalog
/// definition (<see cref="AgentDefinition"/>) combined with live ACP session capabilities and config options.
/// Once an ACP session completes <c>initialize</c>, only controls genuinely backed by the live session remain shown.
/// </summary>
public sealed partial class AgentComposerCapabilities : ObservableObject
{
    private readonly AgentDefinition _definition;
    private readonly IAcpDialect _dialect;
    private readonly Func<string, Task>? _onModeChanged;
    private readonly Func<string, Task>? _onPermissionChanged;
    private readonly Func<string, Task>? _onModelChanged;
    private readonly Func<string, string, Task>? _onConfigSelectChanged;
    private readonly Func<string, bool, Task>? _onConfigBoolChanged;

    private string? _modeConfigId;
    private string? _modelConfigId;
    private string? _effortConfigId;
    private string? _fastConfigId;
    private bool _fastConfigIsBoolean = true;
    private string? _thinkingConfigId;
    private bool _sessionInitialized;
    private bool _hasLiveEffort;
    private bool _hasSessionModels;
    private bool _syncing;
    private List<(string Id, string Label, string? Description, string? Meta)> _sessionModelItems = [];
    private List<(string Id, string Label, string? Description, string? Meta)> _discoveredModelItems = [];
    private readonly List<(string Id, string Label, string? Description, string? Meta)> _customModelItems = [];

    public AgentComposerCapabilities(
        AgentDefinition definition,
        IAcpDialect dialect,
        string initialPermissionMode,
        string? initialModelId,
        string? initialEffortId,
        bool? initialFast,
        Func<string, Task>? onModeChanged = null,
        Func<string, Task>? onPermissionChanged = null,
        Func<string, Task>? onModelChanged = null,
        Func<string, string, Task>? onConfigSelectChanged = null,
        Func<string, bool, Task>? onConfigBoolChanged = null)
    {
        _definition = definition;
        _dialect = dialect;
        _onModeChanged = onModeChanged;
        _onPermissionChanged = onPermissionChanged;
        _onModelChanged = onModelChanged;
        _onConfigSelectChanged = onConfigSelectChanged;
        _onConfigBoolChanged = onConfigBoolChanged;

        _syncing = true;
        SelectedPermissionId = initialPermissionMode;
        SelectedModelId = initialModelId;
        SelectedEffortId = initialEffortId;
        FastMode = initialFast ?? false;
        InitializeFromCatalog();
        _syncing = false;
    }

    // Dynamic input-action capabilities
    [ObservableProperty] public partial bool SupportsSlashCommands { get; private set; }
    [ObservableProperty] public partial bool SupportsFileMentions { get; private set; } = true;
    [ObservableProperty] public partial bool SupportsImageAttachments { get; private set; }

    // Dynamic toolbar selectors (shown ONLY when the active agent supports them)
    [ObservableProperty] public partial bool ShowModeSelector { get; private set; }
    [ObservableProperty] public partial bool ShowPermissionSelector { get; private set; }
    [ObservableProperty] public partial bool ShowModelSelector { get; private set; }
    [ObservableProperty] public partial bool ShowEffortSelector { get; private set; }
    [ObservableProperty] public partial bool ShowFastToggle { get; private set; }
    [ObservableProperty] public partial bool ShowThinkingToggle { get; private set; }
    [ObservableProperty] public partial bool ShowCustomOptionsButton { get; private set; }

    // Option collections (kept as SelectOption for API/test compatibility alongside rich popover choices)
    [ObservableProperty] public partial IReadOnlyList<SelectOption> ModeOptions { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<SelectOption> PermissionOptions { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<SelectOption> ModelOptions { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<SelectOption> EffortOptions { get; private set; } = [];

    // Rich popover choice lists
    public ObservableCollection<ComposerChoiceItem> ModeChoices { get; } = [];
    public ObservableCollection<ComposerChoiceItem> PermissionChoices { get; } = [];
    public ObservableCollection<ComposerChoiceItem> ModelChoices { get; } = [];
    public ObservableCollection<ComposerChoiceItem> FilteredModelChoices { get; } = [];
    public ObservableCollection<ComposerChoiceItem> EffortChoices { get; } = [];
    public ObservableCollection<CustomConfigOptionViewModel> CustomConfigOptions { get; } = [];

    // Popover open states & model filter query
    [ObservableProperty] public partial bool IsModePickerOpen { get; set; }
    [ObservableProperty] public partial bool IsPermissionPickerOpen { get; set; }
    [ObservableProperty] public partial bool IsModelPickerOpen { get; set; }
    [ObservableProperty] public partial bool IsEffortPickerOpen { get; set; }
    [ObservableProperty] public partial bool IsCustomOptionsPickerOpen { get; set; }
    [ObservableProperty] public partial string ModelSearchQuery { get; set; } = "";

    // Selected values
    [ObservableProperty] public partial string? SelectedModeId { get; set; }
    [ObservableProperty] public partial string? SelectedPermissionId { get; set; }
    [ObservableProperty] public partial string? SelectedModelId { get; set; }
    [ObservableProperty] public partial string? SelectedEffortId { get; set; }
    [ObservableProperty] public partial bool FastMode { get; set; }
    [ObservableProperty] public partial bool ThinkingEnabled { get; set; } = true;

    public ObservableCollection<SlashCommandSuggestion> AllCommands { get; } = [];
    public ObservableCollection<string> CapabilityBadges { get; } = [];

    public bool LinksFileMentions => _dialect.LinksFileMentions;
    public bool AllowCustomModel => _definition.Capabilities.Model?.AllowCustom == true;
    public bool ShowModelSearch => ModelChoices.Count > 6 || AllowCustomModel;
    public bool HasFilteredModels => FilteredModelChoices.Count > 0;
    public bool CanUseCustomModelQuery =>
        AllowCustomModel
        && ModelSearchQuery.Trim().Length > 0
        && ModelChoices.All(c => !string.Equals(c.Id, ModelSearchQuery.Trim(), StringComparison.OrdinalIgnoreCase));
    public string CustomModelOptionLabel =>
        CanUseCustomModelQuery
            ? AppLangResources.Format(AppLangResourceKind.UseCustomModel, ModelSearchQuery.Trim())
            : "";
    public bool ShowNoModelMatches => !HasFilteredModels && !CanUseCustomModelQuery;
    public string? ModelConfigId => _modelConfigId;
    public string? EffortConfigId => _effortConfigId;
    public string? FastConfigId => _fastConfigId;
    public bool FastConfigIsBoolean => _fastConfigIsBoolean;

    public string SelectedModeLabel =>
        ModeChoices.FirstOrDefault(c => c.Id == SelectedModeId)?.Label
        ?? AppLangResources.Get(AppLangResourceKind.AgentGuiModeLabel);

    public string SelectedPermissionLabel =>
        PermissionChoices.FirstOrDefault(c => c.Id == SelectedPermissionId)?.Label
        ?? AppLangResources.Get(AppLangResourceKind.AgentGuiPermissionLabel);

    public bool IsPermissionDanger => string.Equals(SelectedPermissionId, PermissionModes.Full, StringComparison.OrdinalIgnoreCase);

    public LucideIconKind PermissionIcon => PermissionIconFor(SelectedPermissionId);

    public string SelectedModelLabel =>
        ModelChoices.FirstOrDefault(c => c.Id == SelectedModelId)?.Label
        ?? (!string.IsNullOrWhiteSpace(SelectedModelId) ? SelectedModelId! : AppLangResources.Get(AppLangResourceKind.AgentGuiModelLabel));

    public string? SelectedModelIconKey
    {
        get
        {
            var chosen = ModelChoices.FirstOrDefault(c => c.Id == SelectedModelId);
            return chosen is not null
                ? chosen.ModelIconKey
                : ModelIcons.KeyFor(SelectedModelId, fallbackAgentId: _definition.Id);
        }
    }

    public string SelectedEffortLabel =>
        EffortChoices.FirstOrDefault(c => c.Id == SelectedEffortId)?.Label
        ?? AppLangResources.Get(AppLangResourceKind.AgentGuiEffortLabel);

    [RelayCommand]
    private void ToggleFast() => FastMode = !FastMode;

    [RelayCommand]
    private void ToggleThinking() => ThinkingEnabled = !ThinkingEnabled;

    [RelayCommand]
    private void UseCustomModelQuery()
    {
        var id = ModelSearchQuery.Trim();
        if (id.Length == 0 || !AllowCustomModel) return;
        SelectCustomModel(id);
    }

    /// <summary>Enter in the model search box: chooses an exact match, sole filtered match, or typed custom model id.</summary>
    public bool CommitModelSearch()
    {
        var query = ModelSearchQuery.Trim();
        if (query.Length == 0) return false;
        var exact = FilteredModelChoices.FirstOrDefault(c => string.Equals(c.Id, query, StringComparison.OrdinalIgnoreCase))
            ?? FilteredModelChoices.FirstOrDefault(c => string.Equals(c.Label, query, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
        {
            SelectModel(exact.Id);
            return true;
        }
        if (FilteredModelChoices.Count == 1 && !CanUseCustomModelQuery)
        {
            SelectModel(FilteredModelChoices[0].Id);
            return true;
        }
        if (CanUseCustomModelQuery)
        {
            SelectCustomModel(query);
            return true;
        }
        if (FilteredModelChoices.Count > 0)
        {
            SelectModel(FilteredModelChoices[0].Id);
            return true;
        }
        return false;
    }

    /// <summary>Updates <see cref="SelectedModelId"/> without firing the outbound model-change callback (e.g. rollback on RPC error).</summary>
    public void SyncModelSelectionSilently(string? modelId)
    {
        _syncing = true;
        try
        {
            SelectedModelId = modelId;
            SyncAllSelectionStates();
        }
        finally
        {
            _syncing = false;
        }
    }

    /// <summary>
    /// Merges models discovered from third-party gateways / local agent config alongside live ACP session models
    /// so custom API models appear directly in the GUI model picker.
    /// </summary>
    public void MergeSupplementalModels(IReadOnlyList<AgentOption> discovered)
    {
        if (discovered.Count == 0) return;
        _syncing = true;
        try
        {
            var lang = AgentLanguage.Current;
            _discoveredModelItems = discovered
                .Where(o => !string.IsNullOrWhiteSpace(o.Id))
                .Select(o => (o.Id, o.LabelFor(lang), (string?)null, o.NoteFor(lang)))
                .ToList();
            if (_sessionInitialized)
            {
                RebuildEffectiveSessionModels();
                SyncAllSelectionStates();
                RebuildCapabilityBadges();
            }
            else if (ModelChoices.Count == 0 || _definition.Capabilities.Model is not null)
            {
                var combined = new List<(string Id, string Label, string? Description, string? Meta)>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in _discoveredModelItems)
                {
                    if (seen.Add(item.Id)) combined.Add(item);
                }
                foreach (var c in ModelChoices)
                {
                    if (seen.Add(c.Id)) combined.Add((c.Id, c.Label, c.Description, c.Meta));
                }
                ModelOptions = [.. combined.Select(m => new SelectOption(m.Id, m.Label))];
                ShowModelSelector = ModelOptions.Count > 0;
                RebuildModelChoices(combined);
                SyncAllSelectionStates();
                RebuildCapabilityBadges();
            }
        }
        finally
        {
            _syncing = false;
        }
    }

    private void SelectCustomModel(string id)
    {
        if (_customModelItems.All(c => !string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase))
            && _sessionModelItems.All(c => !string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase))
            && _discoveredModelItems.All(c => !string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase)))
        {
            _customModelItems.Insert(0, (id, id, null, null));
        }
        if (_sessionInitialized)
        {
            _syncing = true;
            try { RebuildEffectiveSessionModels(); }
            finally { _syncing = false; }
        }
        else if (ModelChoices.All(c => !string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase)))
        {
            ModelChoices.Insert(0, new ComposerChoiceItem(id, id, SelectModel));
            ModelOptions = [.. ModelChoices.Select(c => new SelectOption(c.Id, c.Label))];
            ShowModelSelector = true;
        }
        ModelSearchQuery = "";
        SelectedModelId = id;
        IsModelPickerOpen = false;
    }

    /// <summary>Seeds composer controls from static catalog metadata before the ACP handshake completes.</summary>
    private void InitializeFromCatalog()
    {
        var permModes = new List<(string Id, string Label)>();
        if (_definition.Acp?.PermissionModes is { Count: > 0 } acpPerms)
        {
            foreach (var key in PermissionModes.All)
            {
                if (acpPerms.ContainsKey(key))
                {
                    permModes.Add((key, AgentLaunchViewModel.PermissionLabel(key)));
                }
            }
        }
        else if (_definition.Capabilities.Permission is { Modes.Count: > 0 } capPerm)
        {
            foreach (var key in PermissionModes.All)
            {
                if (capPerm.Modes.TryGetValue(key, out var spec))
                {
                    var label = spec.LabelFor(AgentLanguage.Current);
                    permModes.Add((key, string.IsNullOrWhiteSpace(label) ? AgentLaunchViewModel.PermissionLabel(key) : label));
                }
            }
        }
        else
        {
            permModes.Add((PermissionModes.Default, AgentLaunchViewModel.PermissionLabel(PermissionModes.Default)));
            permModes.Add((PermissionModes.AcceptEdits, AgentLaunchViewModel.PermissionLabel(PermissionModes.AcceptEdits)));
            permModes.Add((PermissionModes.Full, AgentLaunchViewModel.PermissionLabel(PermissionModes.Full)));
        }

        PermissionOptions = [.. permModes.Select(p => new SelectOption(p.Id, p.Label))];
        ShowPermissionSelector = permModes.Count > 1;
        if (permModes.Count > 0 && permModes.All(o => o.Id != SelectedPermissionId))
        {
            SelectedPermissionId = permModes[0].Id;
        }
        RebuildPermissionChoices(permModes);

        if (_definition.Capabilities.Model is { Options.Count: > 0 } catModel)
        {
            var lang = AgentLanguage.Current;
            ModelOptions = [.. catModel.Options.Select(o => new SelectOption(o.Id, o.LabelFor(lang)))];
            ShowModelSelector = ModelOptions.Count > 0;
            if (string.IsNullOrEmpty(SelectedModelId) && ModelOptions.Count > 0)
            {
                SelectedModelId = ModelOptions[0].Value?.ToString();
            }
            RebuildModelChoices(catModel.Options.Select(o => (o.Id, o.LabelFor(lang), (string?)null, o.Note)));
        }

        RebuildCatalogEffortsForModel(SelectedModelId);
        ShowFastToggle = _definition.Capabilities.Fast is not null;
        RebuildCapabilityBadges();
    }

    private void RebuildCatalogEffortsForModel(string? modelId)
    {
        if (_hasLiveEffort || _definition.Capabilities.Effort is not { Options.Count: > 0 } catEffort)
        {
            return;
        }
        IEnumerable<AgentOption> filtered = catEffort.Options;
        if (!string.IsNullOrWhiteSpace(modelId) && catEffort.PerModel is { Count: > 0 } perModel)
        {
            if (perModel.TryGetValue(modelId, out var allowed))
            {
                var set = allowed.ToHashSet(StringComparer.OrdinalIgnoreCase);
                filtered = catEffort.Options.Where(o => set.Contains(o.Id));
            }
        }
        var items = filtered.ToList();
        EffortOptions = [.. items.Select(o => new SelectOption(o.Id, o.DisplayLabel))];
        ShowEffortSelector = EffortOptions.Count > 0;
        if (ShowEffortSelector && !string.IsNullOrEmpty(SelectedEffortId)
            && EffortOptions.All(o => o.Value?.ToString() != SelectedEffortId))
        {
            SelectedEffortId = EffortOptions[0].Value?.ToString();
        }
        RebuildEffortChoices(items.Select(o => (o.Id, o.DisplayLabel, (string?)null)));
    }

    /// <summary>Updates all dynamic composer controls from live ACP session state.</summary>
    public void UpdateFromSession(
        AcpInitializeResult? initialized,
        AcpSessionModeState? modes,
        AcpSessionModelState? models,
        IReadOnlyList<AcpSessionConfigOption> configOptions,
        IReadOnlyList<AcpAvailableCommand> commands,
        bool preserveConfiguredPermission = false)
    {
        _syncing = true;
        try
        {
            if (initialized is not null) _sessionInitialized = true;
            var configuredPerm = SelectedPermissionId;
            SupportsImageAttachments = initialized?.AgentCapabilities.PromptCapabilities.Image == true
                && !_dialect.DropsPromptImages;

            AllCommands.Clear();
            foreach (var cmd in commands)
            {
                AllCommands.Add(new SlashCommandSuggestion(cmd.Name, cmd.Description, cmd.InputHint, cmd.IsSkill));
            }
            SupportsSlashCommands = AllCommands.Count > 0;

            _modeConfigId = null;
            _modelConfigId = null;
            _effortConfigId = null;
            _fastConfigId = null;
            _thinkingConfigId = null;

            AcpSessionConfigOption? modeOpt = null;
            AcpSessionConfigOption? modelOpt = null;
            AcpSessionConfigOption? effortOpt = null;
            AcpSessionConfigOption? fastOpt = null;
            AcpSessionConfigOption? thinkingOpt = null;

            foreach (var opt in configOptions)
            {
                if (string.Equals(opt.Category, "mode", StringComparison.OrdinalIgnoreCase))
                {
                    modeOpt ??= opt;
                }
                else if (string.Equals(opt.Category, "model", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(opt.Category, "model_config", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(opt.Id, "model", StringComparison.OrdinalIgnoreCase))
                {
                    modelOpt ??= opt;
                }
                else if (IsEffortOption(opt))
                {
                    effortOpt ??= opt;
                }
                if (_dialect.FastConfigId is { } fastId && string.Equals(opt.Id, fastId, StringComparison.OrdinalIgnoreCase))
                {
                    fastOpt = opt;
                }
                if (_dialect.ThinkingConfigId is { } thinkId && string.Equals(opt.Id, thinkId, StringComparison.OrdinalIgnoreCase))
                {
                    thinkingOpt = opt;
                }
            }

            var permValues = _definition.Acp?.PermissionModes?.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (modeOpt is { Options.Count: > 1 })
            {
                var allModesArePermission = permValues is { Count: > 0 }
                    && modeOpt.Options.All(m => permValues.Contains(m.Value));
                if (allModesArePermission)
                {
                    ShowModeSelector = false;
                    ModeOptions = [];
                    ModeChoices.Clear();
                    if (!preserveConfiguredPermission || string.IsNullOrEmpty(configuredPerm))
                    {
                        var matched = _definition.Acp!.PermissionModes!
                            .FirstOrDefault(kv => string.Equals(kv.Value, modeOpt.CurrentValue, StringComparison.OrdinalIgnoreCase)).Key;
                        if (!string.IsNullOrEmpty(matched)) SelectedPermissionId = matched;
                    }
                }
                else
                {
                    _modeConfigId = modeOpt.Id;
                    ModeOptions = [.. modeOpt.Options.Select(o => new SelectOption(o.Value, o.Name))];
                    SelectedModeId = modeOpt.CurrentValue ?? modeOpt.Options[0].Value;
                    ShowModeSelector = true;
                    RebuildModeChoices(modeOpt.Options.Select(o => (o.Value, o.Name, o.Description)));
                }
            }
            else if (modes is { AvailableModes.Count: > 1 })
            {
                var allModesArePermission = permValues is { Count: > 0 }
                    && modes.AvailableModes.All(m => permValues.Contains(m.Id));
                if (allModesArePermission)
                {
                    ShowModeSelector = false;
                    ModeOptions = [];
                    ModeChoices.Clear();
                    if (!preserveConfiguredPermission || string.IsNullOrEmpty(configuredPerm))
                    {
                        var matched = _definition.Acp!.PermissionModes!
                            .FirstOrDefault(kv => string.Equals(kv.Value, modes.CurrentModeId, StringComparison.OrdinalIgnoreCase)).Key;
                        if (!string.IsNullOrEmpty(matched)) SelectedPermissionId = matched;
                    }
                }
                else
                {
                    ModeOptions = [.. modes.AvailableModes.Select(m => new SelectOption(m.Id, m.Name))];
                    SelectedModeId = string.IsNullOrEmpty(modes.CurrentModeId) ? modes.AvailableModes[0].Id : modes.CurrentModeId;
                    ShowModeSelector = true;
                    RebuildModeChoices(modes.AvailableModes.Select(m => (m.Id, m.Name, m.Description)));
                }
            }
            else
            {
                ShowModeSelector = false;
                ModeOptions = [];
                ModeChoices.Clear();
            }

            if (modelOpt is { Options.Count: > 0 })
            {
                _modelConfigId = modelOpt.Id;
                _hasSessionModels = true;
                _sessionModelItems = modelOpt.Options.Select(o => (o.Value, o.Name, o.Description, o.GroupName)).ToList();
                SelectedModelId = modelOpt.CurrentValue ?? modelOpt.Options[0].Value;
                RebuildEffectiveSessionModels();
            }
            else if (models is { AvailableModels.Count: > 0 })
            {
                _hasSessionModels = true;
                _sessionModelItems = models.AvailableModels.Select(m => (m.ModelId, m.Name, m.Description, (string?)null)).ToList();
                SelectedModelId = string.IsNullOrEmpty(models.CurrentModelId) ? models.AvailableModels[0].ModelId : models.CurrentModelId;
                RebuildEffectiveSessionModels();
            }
            else if (initialized is not null)
            {
                _hasSessionModels = false;
                _sessionModelItems = [];
                RebuildEffectiveSessionModels();
            }

            if (effortOpt is { Options.Count: > 0 })
            {
                _hasLiveEffort = true;
                _effortConfigId = effortOpt.Id;
                EffortOptions = [.. effortOpt.Options.Select(o => new SelectOption(o.Value, o.Name))];
                SelectedEffortId = effortOpt.CurrentValue ?? effortOpt.Options[0].Value;
                ShowEffortSelector = true;
                RebuildEffortChoices(effortOpt.Options.Select(o => (o.Value, o.Name, o.Description)));
            }
            else if (initialized is not null)
            {
                // Connected ACP server has no live effort/thought_level option (e.g. agy encodes effort in model variants).
                _hasLiveEffort = false;
                EffortOptions = [];
                EffortChoices.Clear();
                ShowEffortSelector = false;
            }
            else
            {
                _hasLiveEffort = false;
                RebuildCatalogEffortsForModel(SelectedModelId);
            }

            if (fastOpt is not null)
            {
                _fastConfigId = fastOpt.Id;
                _fastConfigIsBoolean = string.Equals(fastOpt.Type, "boolean", StringComparison.OrdinalIgnoreCase);
                FastMode = fastOpt.CurrentBoolValue
                    ?? (string.Equals(fastOpt.CurrentValue, "true", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(fastOpt.CurrentValue, "on", StringComparison.OrdinalIgnoreCase));
                ShowFastToggle = true;
            }
            else if (initialized is not null)
            {
                ShowFastToggle = false;
            }
            else
            {
                ShowFastToggle = _definition.Capabilities.Fast is not null;
            }

            if (thinkingOpt is not null)
            {
                _thinkingConfigId = thinkingOpt.Id;
                ThinkingEnabled = thinkingOpt.CurrentBoolValue ?? !string.Equals(thinkingOpt.CurrentValue, "false", StringComparison.OrdinalIgnoreCase);
                ShowThinkingToggle = true;
            }
            else
            {
                ShowThinkingToggle = false;
            }

            // Expose any remaining ACP session configOptions not bound to dedicated composer slots.
            CustomConfigOptions.Clear();
            foreach (var opt in configOptions)
            {
                if (ReferenceEquals(opt, modeOpt)
                    || ReferenceEquals(opt, modelOpt)
                    || ReferenceEquals(opt, effortOpt)
                    || ReferenceEquals(opt, fastOpt)
                    || ReferenceEquals(opt, thinkingOpt))
                {
                    continue;
                }
                if (string.Equals(opt.Type, "boolean", StringComparison.OrdinalIgnoreCase) || opt.Options.Count > 0)
                {
                    CustomConfigOptions.Add(new CustomConfigOptionViewModel(opt, _onConfigSelectChanged, _onConfigBoolChanged));
                }
            }
            ShowCustomOptionsButton = CustomConfigOptions.Count > 0;

            SyncAllSelectionStates();
            RebuildCapabilityBadges();
        }
        finally
        {
            _syncing = false;
        }
    }

    /// <summary>Shows only choices exported by an existing host-owned conversation, using the same desktop pickers.</summary>
    internal void UpdateFromRemote(Octopus.Remote.Protocol.AcpComposerMessage composer)
    {
        _syncing = true;
        try
        {
            _sessionInitialized = true;
            SupportsSlashCommands = SupportsFileMentions = SupportsImageAttachments = false;
            ShowPermissionSelector = ShowFastToggle = ShowThinkingToggle = ShowCustomOptionsButton = false;
            AllCommands.Clear();
            PermissionChoices.Clear();
            CustomConfigOptions.Clear();
            _modeConfigId = _modelConfigId = null;
            _effortConfigId = "effort";
            ModeOptions = composer.Modes.Select(o => new SelectOption(o.Id, o.Label)).ToList();
            SelectedModeId = composer.Mode;
            ShowModeSelector = composer.Modes.Count > 1;
            RebuildModeChoices(composer.Modes.Select(o => (o.Id, o.Label, o.Detail)));
            _hasSessionModels = composer.Models.Count > 0;
            _sessionModelItems = composer.Models.Select(o => (o.Id, o.Label, o.Detail, (string?)null)).ToList();
            SelectedModelId = composer.Model;
            RebuildEffectiveSessionModels();
            _hasLiveEffort = composer.Efforts.Count > 0;
            EffortOptions = composer.Efforts.Select(o => new SelectOption(o.Id, o.Label)).ToList();
            SelectedEffortId = composer.Effort;
            ShowEffortSelector = _hasLiveEffort;
            RebuildEffortChoices(composer.Efforts.Select(o => (o.Id, o.Label, o.Detail)));
            SyncAllSelectionStates();
            RebuildCapabilityBadges();
        }
        finally { _syncing = false; }
    }

    private static bool IsEffortOption(AcpSessionConfigOption opt) =>
        string.Equals(opt.Category, "thought_level", StringComparison.OrdinalIgnoreCase)
        || string.Equals(opt.Category, "reasoning_effort", StringComparison.OrdinalIgnoreCase)
        || string.Equals(opt.Category, "effort", StringComparison.OrdinalIgnoreCase)
        || string.Equals(opt.Id, "thought_level", StringComparison.OrdinalIgnoreCase)
        || string.Equals(opt.Id, "reasoning_effort", StringComparison.OrdinalIgnoreCase)
        || string.Equals(opt.Id, "effort", StringComparison.OrdinalIgnoreCase);

    private void RebuildModeChoices(IEnumerable<(string Id, string Label, string? Description)> items)
    {
        ModeChoices.Clear();
        foreach (var (id, label, desc) in items)
        {
            ModeChoices.Add(new ComposerChoiceItem(id, label, SelectMode, desc) { IsSelected = id == SelectedModeId });
        }
        OnPropertyChanged(nameof(SelectedModeLabel));
    }

    private void RebuildPermissionChoices(IEnumerable<(string Id, string Label)> items)
    {
        PermissionChoices.Clear();
        foreach (var (id, label) in items)
        {
            var danger = string.Equals(id, PermissionModes.Full, StringComparison.OrdinalIgnoreCase);
            PermissionChoices.Add(new ComposerChoiceItem(id, label, SelectPermission, icon: PermissionIconFor(id), isDanger: danger)
            {
                IsSelected = id == SelectedPermissionId,
            });
        }
        OnPropertyChanged(nameof(SelectedPermissionLabel));
        OnPropertyChanged(nameof(PermissionIcon));
        OnPropertyChanged(nameof(IsPermissionDanger));
    }

    private void RebuildEffectiveSessionModels()
    {
        if (!_hasSessionModels && _discoveredModelItems.Count == 0 && _customModelItems.Count == 0
            && !(_dialect.ReconnectOnCustomModelSwitch && AllowCustomModel))
        {
            // Connected ACP server did not expose live model selection and no third-party models were discovered -> hide dead selector.
            ModelOptions = [];
            ModelChoices.Clear();
            FilteredModelChoices.Clear();
            ShowModelSelector = false;
            OnPropertyChanged(nameof(ShowModelSearch));
            OnPropertyChanged(nameof(HasFilteredModels));
            OnPropertyChanged(nameof(CanUseCustomModelQuery));
            OnPropertyChanged(nameof(CustomModelOptionLabel));
            OnPropertyChanged(nameof(ShowNoModelMatches));
            return;
        }

        var combined = new List<(string Id, string Label, string? Description, string? Meta)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var sessionIds = _sessionModelItems.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        var staticIds = (_definition.Capabilities.Model?.Options ?? []).Select(o => o.Id).ToHashSet(StringComparer.Ordinal);

        // Put third-party discovered models that the ACP server did not already enumerate first so gateway models
        // (e.g. DeepSeek/Gemini/custom OpenAI-compatible endpoints) are immediately visible at the top of the picker.
        foreach (var item in _discoveredModelItems)
        {
            if (!sessionIds.Contains(item.Id) && !staticIds.Contains(item.Id) && seen.Add(item.Id))
            {
                combined.Add(item);
            }
        }
        foreach (var item in _customModelItems)
        {
            if (!sessionIds.Contains(item.Id) && seen.Add(item.Id))
            {
                combined.Add(item);
            }
        }
        foreach (var item in _sessionModelItems)
        {
            if (seen.Add(item.Id))
            {
                combined.Add(item);
            }
        }
        foreach (var item in _discoveredModelItems)
        {
            if (seen.Add(item.Id))
            {
                combined.Add(item);
            }
        }

        ModelOptions = [.. combined.Select(m => new SelectOption(m.Id, m.Label))];
        ShowModelSelector = combined.Count > 0 || (_dialect.ReconnectOnCustomModelSwitch && AllowCustomModel);
        RebuildModelChoices(combined);
    }

    private void RebuildModelChoices(IEnumerable<(string Id, string Label, string? Description, string? Meta)> items)
    {
        ModelChoices.Clear();
        foreach (var (id, label, desc, meta) in items)
        {
            var cleanMeta = !string.IsNullOrWhiteSpace(meta) && !string.Equals(meta, label, StringComparison.OrdinalIgnoreCase) ? meta : null;
            var iconKey = ModelIcons.KeyFor(id, label, desc, _definition.Id);
            ModelChoices.Add(new ComposerChoiceItem(id, label, SelectModel, desc, cleanMeta, modelIconKey: iconKey) { IsSelected = id == SelectedModelId });
        }
        ApplyModelFilter();
        OnPropertyChanged(nameof(ShowModelSearch));
        OnPropertyChanged(nameof(SelectedModelLabel));
        OnPropertyChanged(nameof(SelectedModelIconKey));
    }

    private void RebuildEffortChoices(IEnumerable<(string Id, string Label, string? Description)> items)
    {
        EffortChoices.Clear();
        foreach (var (id, label, desc) in items)
        {
            EffortChoices.Add(new ComposerChoiceItem(id, label, SelectEffort, desc) { IsSelected = id == SelectedEffortId });
        }
        OnPropertyChanged(nameof(SelectedEffortLabel));
    }

    private void ApplyModelFilter()
    {
        var query = ModelSearchQuery.Trim();
        FilteredModelChoices.Clear();
        foreach (var item in ModelChoices)
        {
            if (query.Length == 0
                || item.Label.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
                || (item.Meta?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
                || (item.Description?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))
            {
                FilteredModelChoices.Add(item);
            }
        }
        OnPropertyChanged(nameof(HasFilteredModels));
        OnPropertyChanged(nameof(CanUseCustomModelQuery));
        OnPropertyChanged(nameof(CustomModelOptionLabel));
        OnPropertyChanged(nameof(ShowNoModelMatches));
    }

    private void SyncAllSelectionStates()
    {
        foreach (var c in ModeChoices) c.IsSelected = c.Id == SelectedModeId;
        foreach (var c in PermissionChoices) c.IsSelected = c.Id == SelectedPermissionId;
        foreach (var c in ModelChoices) c.IsSelected = c.Id == SelectedModelId;
        foreach (var c in EffortChoices) c.IsSelected = c.Id == SelectedEffortId;
        OnPropertyChanged(nameof(SelectedModeLabel));
        OnPropertyChanged(nameof(SelectedPermissionLabel));
        OnPropertyChanged(nameof(PermissionIcon));
        OnPropertyChanged(nameof(IsPermissionDanger));
        OnPropertyChanged(nameof(SelectedModelLabel));
        OnPropertyChanged(nameof(SelectedModelIconKey));
        OnPropertyChanged(nameof(SelectedEffortLabel));
    }

    private void SelectMode(string id)
    {
        SelectedModeId = id;
        IsModePickerOpen = false;
    }

    private void SelectPermission(string id)
    {
        SelectedPermissionId = id;
        IsPermissionPickerOpen = false;
    }

    private void SelectModel(string id)
    {
        SelectedModelId = id;
        IsModelPickerOpen = false;
    }

    private void SelectEffort(string id)
    {
        SelectedEffortId = id;
        IsEffortPickerOpen = false;
    }

    private static LucideIconKind PermissionIconFor(string? id) => id switch
    {
        PermissionModes.Full => LucideIconKind.ShieldAlert,
        PermissionModes.AcceptEdits or PermissionModes.Auto or PermissionModes.DontAsk => LucideIconKind.ShieldCheck,
        _ => LucideIconKind.Shield,
    };

    private void RebuildCapabilityBadges()
    {
        CapabilityBadges.Clear();
        if (SupportsSlashCommands) CapabilityBadges.Add($"/{AllCommands.Count}");
        if (SupportsImageAttachments) CapabilityBadges.Add("Images");
        if (ShowModeSelector) CapabilityBadges.Add("Modes");
        if (ShowModelSelector) CapabilityBadges.Add("Models");
        if (ShowEffortSelector) CapabilityBadges.Add("Effort");
        if (ShowFastToggle) CapabilityBadges.Add("Fast");
        if (ShowThinkingToggle) CapabilityBadges.Add("Thinking");
        if (ShowCustomOptionsButton) CapabilityBadges.Add($"+{CustomConfigOptions.Count} opts");
    }

    partial void OnModelSearchQueryChanged(string value) => ApplyModelFilter();

    partial void OnIsModelPickerOpenChanged(bool value)
    {
        if (value)
        {
            IsModePickerOpen = false;
            IsPermissionPickerOpen = false;
            IsEffortPickerOpen = false;
            IsCustomOptionsPickerOpen = false;
        }
        else if (!string.IsNullOrEmpty(ModelSearchQuery))
        {
            ModelSearchQuery = "";
        }
    }

    partial void OnIsModePickerOpenChanged(bool value)
    {
        if (!value) return;
        IsPermissionPickerOpen = false;
        IsModelPickerOpen = false;
        IsEffortPickerOpen = false;
        IsCustomOptionsPickerOpen = false;
    }

    partial void OnIsPermissionPickerOpenChanged(bool value)
    {
        if (!value) return;
        IsModePickerOpen = false;
        IsModelPickerOpen = false;
        IsEffortPickerOpen = false;
        IsCustomOptionsPickerOpen = false;
    }

    partial void OnIsEffortPickerOpenChanged(bool value)
    {
        if (!value) return;
        IsModePickerOpen = false;
        IsPermissionPickerOpen = false;
        IsModelPickerOpen = false;
        IsCustomOptionsPickerOpen = false;
    }

    partial void OnIsCustomOptionsPickerOpenChanged(bool value)
    {
        if (!value) return;
        IsModePickerOpen = false;
        IsPermissionPickerOpen = false;
        IsModelPickerOpen = false;
        IsEffortPickerOpen = false;
    }

    partial void OnSelectedModeIdChanged(string? value)
    {
        foreach (var c in ModeChoices) c.IsSelected = c.Id == value;
        OnPropertyChanged(nameof(SelectedModeLabel));
        if (_syncing || string.IsNullOrEmpty(value)) return;
        if (_modeConfigId is not null && _onConfigSelectChanged is not null)
        {
            _ = _onConfigSelectChanged(_modeConfigId, value);
        }
        else if (_onModeChanged is not null)
        {
            _ = _onModeChanged(value);
        }
    }

    partial void OnSelectedPermissionIdChanged(string? value)
    {
        foreach (var c in PermissionChoices) c.IsSelected = c.Id == value;
        OnPropertyChanged(nameof(SelectedPermissionLabel));
        OnPropertyChanged(nameof(PermissionIcon));
        OnPropertyChanged(nameof(IsPermissionDanger));
        if (_syncing || string.IsNullOrEmpty(value)) return;
        if (_onPermissionChanged is not null)
        {
            _ = _onPermissionChanged(value);
        }
    }

    partial void OnSelectedModelIdChanged(string? value)
    {
        foreach (var c in ModelChoices) c.IsSelected = c.Id == value;
        OnPropertyChanged(nameof(SelectedModelLabel));
        OnPropertyChanged(nameof(SelectedModelIconKey));
        if (_syncing || string.IsNullOrEmpty(value)) return;
        if (!_sessionInitialized && !_hasLiveEffort)
        {
            _syncing = true;
            RebuildCatalogEffortsForModel(value);
            _syncing = false;
        }
        if (_modelConfigId is not null && _onConfigSelectChanged is not null)
        {
            _ = _onConfigSelectChanged(_modelConfigId, value);
        }
        else if (_onModelChanged is not null)
        {
            _ = _onModelChanged(value);
        }
    }

    partial void OnSelectedEffortIdChanged(string? value)
    {
        foreach (var c in EffortChoices) c.IsSelected = c.Id == value;
        OnPropertyChanged(nameof(SelectedEffortLabel));
        if (_syncing || string.IsNullOrEmpty(value)) return;
        if (_effortConfigId is not null && _onConfigSelectChanged is not null)
        {
            _ = _onConfigSelectChanged(_effortConfigId, value);
        }
    }

    partial void OnFastModeChanged(bool value)
    {
        if (_syncing) return;
        if (_fastConfigId is null) return;
        if (_fastConfigIsBoolean && _onConfigBoolChanged is not null)
        {
            _ = _onConfigBoolChanged(_fastConfigId, value);
        }
        else if (!_fastConfigIsBoolean && _onConfigSelectChanged is not null)
        {
            _ = _onConfigSelectChanged(_fastConfigId, value ? "on" : "off");
        }
    }

    partial void OnThinkingEnabledChanged(bool value)
    {
        if (_syncing) return;
        if (_thinkingConfigId is not null && _onConfigBoolChanged is not null)
        {
            _ = _onConfigBoolChanged(_thinkingConfigId, value);
        }
    }
}
