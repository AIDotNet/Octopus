using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Plugins;
using Octopus.App.Settings.Agents;
using Octopus.Core.Settings;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Skills;
using Octopus.Storage;

namespace Octopus.App.Settings.Skills;

/// <summary>One row of a location table: a folder, whether it is used, and what it holds right now.</summary>
public sealed partial class CustomizationLocationRowViewModel : ObservableObject
{
    private readonly Action<CustomizationLocationRowViewModel> _onEnabledChanged;
    private readonly bool _ready;

    public CustomizationLocationRowViewModel(
        CustomizationKind kind,
        CustomizationLocationInfo info,
        bool enabled,
        Action<CustomizationLocationRowViewModel> onEnabledChanged)
    {
        _onEnabledChanged = onEnabledChanged;
        Kind = kind;
        Path = info.Path;
        ResolvedPathTooltip = info.ResolvedPath ?? info.Path;
        IsProjectRelative = info.Scope == SkillInstallScope.ProjectLocal;
        StatusText = info switch
        {
            { ResolvedPath: null, Scope: SkillInstallScope.ProjectLocal } => PluginText.Get("需打开项目", "Needs a project"),
            { Exists: false } => PluginText.Get("不存在", "Not found"),
            _ when kind == CustomizationKind.Skill => PluginText.Get($"{info.ItemCount} 个技能", $"{info.ItemCount} skill(s)"),
            _ => PluginText.Get($"{info.ItemCount} 个 agent", $"{info.ItemCount} agent(s)"),
        };
        IsEnabled = enabled;
        _ready = true;
    }

    public CustomizationKind Kind { get; }
    public string Path { get; }
    public string ResolvedPathTooltip { get; }
    public bool IsProjectRelative { get; }
    public string StatusText { get; }
    public string ScopeLabel => IsProjectRelative ? PluginText.Get("项目", "Project") : PluginText.Get("用户", "User");

    [ObservableProperty] public partial bool IsEnabled { get; set; }

    partial void OnIsEnabledChanged(bool value)
    {
        if (_ready) _onEnabledChanged(this);
    }
}

/// <summary>An agent that discovered items can be copied into.</summary>
public sealed partial class CustomizationTargetRowViewModel : ObservableObject
{
    private readonly Action _onSelectionChanged;
    private readonly bool _ready;

    public CustomizationTargetRowViewModel(CustomizationSyncTarget target, string userHome, bool selected, Action onSelectionChanged)
    {
        _onSelectionChanged = onSelectionChanged;
        Id = target.Id;
        DisplayName = PluginText.Language.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? target.DisplayNameZh : target.DisplayName;
        var skills = "~/" + target.SkillsDirectory.Replace('\\', '/');
        FoldersText = target.AgentsDirectory is { } agents
            ? $"{skills} · ~/{agents.Replace('\\', '/')}"
            : skills + PluginText.Get("（无 agent 文件目录）", " (no agent file folder)");
        IsDetected = Directory.Exists(System.IO.Path.Combine(userHome, FirstSegment(target.SkillsDirectory)));
        IsSelected = selected;
        _ready = true;
    }

    public string Id { get; }
    public string DisplayName { get; }
    public string FoldersText { get; }
    public bool IsDetected { get; }

    [ObservableProperty] public partial bool IsSelected { get; set; }

    partial void OnIsSelectedChanged(bool value)
    {
        if (_ready) _onSelectionChanged();
    }

    private static string FirstSegment(string relative) =>
        relative.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? relative;
}

/// <summary>A skill or agent file found in the enabled locations.</summary>
/// <param name="EditPath">The file to open for editing: the agent file, or a skill's <c>SKILL.md</c>.</param>
public sealed record DiscoveredCustomizationItem(string Name, string Description, string SourcePath, string EditPath, string KindLabel, string ScopeLabel)
{
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
}

/// <summary>
/// The "Locations &amp; Sync" tab: VS Code-style skill and agent file locations (path → on/off), the agents their items
/// are copied into, and what is discovered right now.
/// </summary>
public sealed partial class AgentCustomizationsViewModel : ObservableObject
{
    private readonly ISettingsStore _settings;
    private readonly AgentCustomizationService _service;
    private readonly Func<string?> _projectRoot;
    private readonly IPathPicker? _pathPicker;
    private readonly string _userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private readonly Action<string> _openFile;
    private bool _syncQueued;
    private int _scanGeneration;

    public AgentCustomizationsViewModel(
        ISettingsStore settings,
        AgentCustomizationService service,
        Func<string?> projectRoot,
        IPathPicker? pathPicker,
        Action<string>? openFile = null)
    {
        _openFile = openFile ?? (path => Composition.AppHost.TryGetExisting<Octopus.Platform.IFileOpener>()?.Open(path));
        _settings = settings;
        _service = service;
        _projectRoot = projectRoot;
        _pathPicker = pathPicker;
        _ = RefreshAsync();
    }

    public ObservableCollection<CustomizationLocationRowViewModel> SkillLocations { get; } = [];
    public ObservableCollection<CustomizationLocationRowViewModel> AgentFileLocations { get; } = [];
    public ObservableCollection<CustomizationTargetRowViewModel> Targets { get; } = [];
    public ObservableCollection<DiscoveredCustomizationItem> DiscoveredItems { get; } = [];

    [ObservableProperty] public partial string NewSkillLocationInput { get; set; } = "";
    [ObservableProperty] public partial string NewAgentFileLocationInput { get; set; } = "";
    [ObservableProperty] public partial bool IsSyncing { get; set; }
    [ObservableProperty] public partial string? SyncStatus { get; set; }
    [ObservableProperty] public partial string? LocationError { get; set; }

    public bool CanBrowse => _pathPicker is not null;
    public bool HasDiscoveredItems => DiscoveredItems.Count > 0;
    public bool HasSyncStatus => !string.IsNullOrWhiteSpace(SyncStatus);
    public bool HasLocationError => !string.IsNullOrWhiteSpace(LocationError);
    public string DiscoveredTitle => PluginText.Get($"已发现（{DiscoveredItems.Count}）", $"Discovered ({DiscoveredItems.Count})");

    private AgentCustomizationSettings Current => _settings.Current.Agents.Customizations;

    // --- Copy ---
    public string LabelSkillLocationsTitle => PluginText.Get("技能目录", "Agent Skills Locations");
    public string LabelSkillLocationsHint => PluginText.Get(
        "指定存放技能（SKILL.md）的目录。每个目录下放技能子文件夹，例如有 my-skills/skillA/SKILL.md 时添加 my-skills。",
        "Specify locations of agent skills (SKILL.md). Each path should contain skill subfolders, e.g. add my-skills if you have my-skills/skillA/SKILL.md.");
    public string LabelAgentFileLocationsTitle => PluginText.Get("Agent 文件目录", "Agent Files Locations");
    public string LabelAgentFileLocationsHint => PluginText.Get(
        "指定存放自定义 agent 文件的目录：*.agent.md（Copilot 格式）或 *.md（Claude 格式），每个文件是一个 agent。",
        "Specify locations of custom agent files: *.agent.md (Copilot format) or *.md (Claude format), one agent per file.");
    public string LabelPathRules => PluginText.Get(
        "相对路径基于当前项目根目录，~ 表示用户目录。",
        "Relative paths are resolved from the current project root; ~ is your home folder.");
    public string LabelTargetsTitle => PluginText.Get("同步到智能体", "Sync to Agents");
    public string LabelTargetsHint => PluginText.Get(
        "把用户目录（~ 或绝对路径）中发现的技能和 agent 文件复制到所选智能体的用户目录，让对应的 CLI 也能用到。"
            + "已存在的同名内容不会被覆盖；Octopus 只更新或删除自己复制过去的副本。项目内的相对目录不会同步，避免往仓库里写文件。",
        "Copies the skills and agent files found in user locations (~ or absolute paths) into the selected agents' user folders so their CLIs can use them. "
            + "Existing items of the same name are never overwritten; Octopus only updates or removes the copies it made. "
            + "Relative (project) locations are not synced, so nothing is written into your repository.");
    public string LabelItem => PluginText.Get("路径", "Item");
    public string LabelValue => PluginText.Get("启用", "Value");
    public string LabelAddItem => PluginText.Get("添加", "Add Item");
    public string LabelBrowse => PluginText.Get("选目录", "Folder");
    public string LabelReset => PluginText.Get("恢复默认", "Reset");
    public string LabelRemove => PluginText.Get("移除", "Remove");
    public string LabelSyncNow => PluginText.Get("立即同步", "Sync Now");
    public string LabelDetected => PluginText.Get("已安装", "Detected");
    public string LabelNoDiscovered => PluginText.Get("当前启用的目录里没有发现技能或 agent 文件。", "No skills or agent files found in the enabled locations.");
    public string LabelEditItem => PluginText.Get("编辑", "Edit");
    public string SkillPlaceholder => PluginText.Get("例如 ~/dev-collection/skills", "e.g. ~/dev-collection/skills");
    public string AgentFilePlaceholder => PluginText.Get("例如 ~/dev-collection/agents", "e.g. ~/dev-collection/agents");

    partial void OnSyncStatusChanged(string? value) => OnPropertyChanged(nameof(HasSyncStatus));
    partial void OnLocationErrorChanged(string? value) => OnPropertyChanged(nameof(HasLocationError));

    [RelayCommand]
    public Task RefreshAsync()
    {
        RebuildTargets();
        return RefreshLocationsAsync(rebuildRows: true);
    }

    [RelayCommand]
    private Task AddSkillLocationAsync() => AddLocationAsync(CustomizationKind.Skill);

    [RelayCommand]
    private Task AddAgentFileLocationAsync() => AddLocationAsync(CustomizationKind.AgentFile);

    [RelayCommand]
    private async Task BrowseSkillLocationAsync()
    {
        if (await PickFolderAsync() is { } path) NewSkillLocationInput = path;
    }

    [RelayCommand]
    private async Task BrowseAgentFileLocationAsync()
    {
        if (await PickFolderAsync() is { } path) NewAgentFileLocationInput = path;
    }

    [RelayCommand]
    private void EditItem(DiscoveredCustomizationItem? item)
    {
        if (item is not null) _openFile(item.EditPath);
    }

    [RelayCommand]
    private Task RemoveLocationAsync(CustomizationLocationRowViewModel? row)
    {
        if (row is null) return Task.CompletedTask;
        _settings.Update(s => ListOf(s.Agents.Customizations, row.Kind).RemoveAll(l => string.Equals(l.Path, row.Path, StringComparison.Ordinal)));
        return ApplyChangeAsync(rebuildRows: true);
    }

    [RelayCommand]
    private Task ResetSkillLocationsAsync() => ResetAsync(CustomizationKind.Skill);

    [RelayCommand]
    private Task ResetAgentFileLocationsAsync() => ResetAsync(CustomizationKind.AgentFile);

    [RelayCommand]
    public async Task SyncNowAsync()
    {
        if (IsSyncing)
        {
            // A change arrived mid-sync: run once more afterwards so the last state wins.
            _syncQueued = true;
            return;
        }

        IsSyncing = true;
        try
        {
            do
            {
                _syncQueued = false;
                var settings = AgentCustomizationService.Snapshot(Current);
                var result = await Task.Run(() => _service.Sync(settings));
                SyncStatus = DescribeSyncResult(result);
            }
            while (_syncQueued);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            SyncStatus = PluginText.Get($"同步失败：{e.Message}", $"Sync failed: {e.Message}");
        }
        finally
        {
            IsSyncing = false;
        }
    }

    private async Task AddLocationAsync(CustomizationKind kind)
    {
        var input = kind == CustomizationKind.Skill ? NewSkillLocationInput : NewAgentFileLocationInput;
        var path = input.Trim();
        if (path.Length == 0) return;
        LocationError = null;
        if (ListOf(Current, kind).Any(l => string.Equals(l.Path.Trim(), path, StringComparison.OrdinalIgnoreCase)))
        {
            LocationError = PluginText.Get($"「{path}」已在列表中。", $"'{path}' is already in the list.");
            return;
        }

        _settings.Update(s => ListOf(s.Agents.Customizations, kind).Add(new CustomizationLocationSetting { Path = path }));
        if (kind == CustomizationKind.Skill) NewSkillLocationInput = "";
        else NewAgentFileLocationInput = "";
        await ApplyChangeAsync(rebuildRows: true);
    }

    private Task ResetAsync(CustomizationKind kind)
    {
        _settings.Update(s =>
        {
            var defaults = AgentCustomizationSettings.CreateLocations(kind == CustomizationKind.Skill
                ? AgentCustomizationSettings.DefaultSkillLocations
                : AgentCustomizationSettings.DefaultAgentFileLocations);
            if (kind == CustomizationKind.Skill) s.Agents.Customizations.SkillLocations = defaults;
            else s.Agents.Customizations.AgentFileLocations = defaults;
        });
        return ApplyChangeAsync(rebuildRows: true);
    }

    private void OnLocationToggled(CustomizationLocationRowViewModel row)
    {
        _settings.Update(s =>
        {
            foreach (var location in ListOf(s.Agents.Customizations, row.Kind).Where(l => string.Equals(l.Path, row.Path, StringComparison.Ordinal)))
            {
                location.Enabled = row.IsEnabled;
            }
        });
        // The rows stay as they are: the switch that raised this is still updating.
        _ = ApplyChangeAsync(rebuildRows: false);
    }

    private void OnTargetsChanged()
    {
        var selected = Targets.Where(t => t.IsSelected).Select(t => t.Id).ToList();
        _settings.Update(s => s.Agents.Customizations.SyncTargets = selected);
        _ = SyncNowAsync();
    }

    private async Task ApplyChangeAsync(bool rebuildRows)
    {
        await RefreshLocationsAsync(rebuildRows);
        await SyncNowAsync();
    }

    private async Task RefreshLocationsAsync(bool rebuildRows)
    {
        var generation = ++_scanGeneration;
        var projectRoot = _projectRoot();
        var skills = Current.SkillLocations.Select(l => (l.Path, l.Enabled)).ToArray();
        var agents = Current.AgentFileLocations.Select(l => (l.Path, l.Enabled)).ToArray();
        try
        {
            var (skillResults, agentResults) = await Task.Run(() => (
                Scan(CustomizationKind.Skill, skills), Scan(CustomizationKind.AgentFile, agents)));
            if (generation != _scanGeneration) return;
            DiscoveredItems.Clear();
            Apply(CustomizationKind.Skill, SkillLocations, skillResults, PluginText.Get("\u6280\u80fd", "Skill"));
            Apply(CustomizationKind.AgentFile, AgentFileLocations, agentResults, "Agent");
            OnPropertyChanged(nameof(HasDiscoveredItems));
            OnPropertyChanged(nameof(DiscoveredTitle));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (generation == _scanGeneration) LocationError = e.Message;
        }

        LocationScan[] Scan(CustomizationKind kind, (string Path, bool Enabled)[] locations) =>
            [.. locations.Select(location =>
            {
                var (info, items) = _service.InspectLocation(kind, location.Path, projectRoot);
                return new LocationScan(info, location.Enabled, items);
            })];

        void Apply(CustomizationKind kind, ObservableCollection<CustomizationLocationRowViewModel> rows, LocationScan[] scans, string kindLabel)
        {
            if (rebuildRows || !rows.Select(r => r.Path).SequenceEqual(scans.Select(scan => scan.Info.Path), StringComparer.Ordinal))
            {
                rows.Clear();
                foreach (var scan in scans) rows.Add(new CustomizationLocationRowViewModel(kind, scan.Info, scan.Enabled, OnLocationToggled));
            }
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var scan in scans)
            {
                if (!scan.Enabled || scan.Info.ResolvedPath is not { } path || !roots.Add(Path.TrimEndingDirectorySeparator(path))) continue;
                foreach (var item in scan.Items)
                {
                    if (!names.Add(item.Name)) continue;
                    var scope = item.Scope == SkillInstallScope.ProjectLocal ? PluginText.Get("\u9879\u76ee", "Project") : PluginText.Get("\u7528\u6237", "User");
                    var editPath = kind == CustomizationKind.Skill ? Path.Combine(item.SourcePath, "SKILL.md") : item.SourcePath;
                    DiscoveredItems.Add(new DiscoveredCustomizationItem(item.DisplayName, item.Description, item.SourcePath, editPath, kindLabel, scope));
                }
            }
        }
    }

    private sealed record LocationScan(CustomizationLocationInfo Info, bool Enabled, IReadOnlyList<DiscoveredCustomization> Items);

    private void RebuildTargets()
    {
        Targets.Clear();
        HashSet<string> selected = [with(StringComparer.OrdinalIgnoreCase), .. Current.SyncTargets];
        foreach (var target in AgentCustomizationService.SyncTargets)
        {
            Targets.Add(new CustomizationTargetRowViewModel(target, _userHome, selected.Contains(target.Id), OnTargetsChanged));
        }
    }

    private async Task<string?> PickFolderAsync()
    {
        if (_pathPicker is null) return null;
        var chosen = await _pathPicker.PickAsync(folder: true, PluginText.Get("选择目录", "Choose Folder"));
        return string.IsNullOrWhiteSpace(chosen) ? null : CompactHomePath(chosen);
    }

    /// <summary>Paths under the home folder are stored as <c>~/…</c>, as VS Code shows them, so settings stay portable.</summary>
    private string CompactHomePath(string path)
    {
        if (string.IsNullOrEmpty(_userHome)) return path;
        var relative = System.IO.Path.GetRelativePath(_userHome, path);
        if (relative == ".") return "~";
        if (System.IO.Path.IsPathRooted(relative) || relative.StartsWith("..", StringComparison.Ordinal)) return path;
        return "~/" + relative.Replace('\\', '/');
    }

    private static List<CustomizationLocationSetting> ListOf(AgentCustomizationSettings settings, CustomizationKind kind) =>
        kind == CustomizationKind.Skill ? settings.SkillLocations : settings.AgentFileLocations;

    private static string DescribeSyncResult(CustomizationSyncResult result)
    {
        if (result.Entries.Count == 0)
        {
            return PluginText.Get("没有需要同步的内容。", "Nothing to sync.");
        }
        var text = PluginText.Get(
            $"已同步：复制 {result.CopiedCount}，移除 {result.RemovedCount}，同名已存在跳过 {result.AlreadyPresentCount}",
            $"Synced: {result.CopiedCount} copied, {result.RemovedCount} removed, {result.AlreadyPresentCount} skipped (already present)");
        if (result.FailedCount == 0) return text + PluginText.Get("。", ".");
        var firstError = result.Entries.First(e => e.Outcome == CustomizationSyncOutcome.Failed);
        return text + PluginText.Get(
            $"，失败 {result.FailedCount}（{firstError.DestinationPath}：{firstError.Error}）。",
            $", {result.FailedCount} failed ({firstError.DestinationPath}: {firstError.Error}).");
    }
}
