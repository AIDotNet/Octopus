using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Localization;
using Octopus.Core.Common;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.AgentGui;

/// <summary>Ordered categories exposed by the composer's two-level <c>@</c> mention picker.</summary>
public enum MentionPickerCategory
{
    Sessions = 0,
    Files = 1,
    Agents = 2,
    Devices = 3,
    Plugins = 4,
}

/// <summary>One visual row inside <see cref="MentionPickerView"/>: a non-interactive section header, a drill-down category entry, or a selectable suggestion.</summary>
public sealed partial class MentionPickerRow : ObservableObject
{
    private MentionPickerRow()
    {
    }

    public bool IsSectionHeader { get; private init; }
    public bool IsCategoryEntry { get; private init; }
    public bool IsSuggestion { get; private init; }
    public bool IsSelectable => IsCategoryEntry || IsSuggestion;

    public MentionPickerCategory Category { get; private init; }
    public string Title { get; private init; } = "";
    public string? Subtitle { get; private init; }
    public string? CountText { get; private init; }
    public string? BadgeText { get; private init; }
    public LucideIconKind Icon { get; private init; } = LucideIconKind.File;
    public bool IsFirstSection { get; private init; }

    public FileMentionSuggestion? Suggestion { get; private init; }
    public string? AgentId { get; private init; }
    public string? AgentName { get; private init; }
    public bool HasAgentIcon => !string.IsNullOrWhiteSpace(AgentId);
    public bool HasSubtitle => !string.IsNullOrWhiteSpace(Subtitle);
    public bool HasCountText => !string.IsNullOrWhiteSpace(CountText);
    public bool HasBadge => !string.IsNullOrWhiteSpace(BadgeText);
    public bool ShowStatusDot { get; private init; }
    public bool IsStatusRunning { get; private init; }
    public bool IsFileSubtitleMono => IsSuggestion && Category == MentionPickerCategory.Files;

    // Semantic category flags used by AXAML style classes for low-noise visual distinction.
    public bool IsSessionCategory => Category == MentionPickerCategory.Sessions;
    public bool IsFileCategory => Category == MentionPickerCategory.Files;
    public bool IsAgentCategory => Category == MentionPickerCategory.Agents;
    public bool IsDeviceCategory => Category == MentionPickerCategory.Devices;
    public bool IsPluginCategory => Category == MentionPickerCategory.Plugins;

    [ObservableProperty] public partial bool IsSelected { get; set; }

    public static MentionPickerRow CreateSectionHeader(
        string title,
        LucideIconKind icon,
        MentionPickerCategory category,
        string? countText = null,
        bool isFirst = false) => new()
        {
            IsSectionHeader = true,
            Title = title,
            Icon = icon,
            Category = category,
            CountText = countText,
            IsFirstSection = isFirst,
        };

    public static MentionPickerRow CreateCategoryEntry(
        MentionPickerCategory category,
        string title,
        LucideIconKind icon,
        string? previewText,
        string countText) => new()
        {
            IsCategoryEntry = true,
            Category = category,
            Title = title,
            Subtitle = previewText,
            CountText = countText,
            Icon = icon,
        };

    public static MentionPickerRow CreateSuggestion(
        FileMentionSuggestion suggestion,
        MentionPickerCategory category,
        string title,
        string? subtitle,
        string? badgeText,
        LucideIconKind icon,
        bool showStatusDot = false,
        bool isStatusRunning = false) => new()
        {
            IsSuggestion = true,
            Category = category,
            Suggestion = suggestion,
            Title = title,
            Subtitle = subtitle,
            BadgeText = badgeText,
            Icon = icon,
            AgentId = suggestion.AgentId,
            AgentName = suggestion.RelativePath,
            ShowStatusDot = showStatusDot,
            IsStatusRunning = isStatusRunning,
        };
}

/// <summary>
/// Two-level Cursor-style state machine for the composer's <c>@</c> mention picker:
/// Root (compact high-frequency picks + category drill-down entries) → Category Level 2 (full filtered category view),
/// and automatic grouped Global Search as soon as the user types a query.
/// </summary>
public sealed partial class MentionPickerViewModel : ObservableObject
{
    private const int MaxSuggestedSessions = 2;
    private const int MaxSuggestedFiles = 2;
    private const int MinSuggestedFallbackCount = 2;
    private const int MaxGlobalSearchPerCategory = 8;

    private static readonly MentionPickerCategory[] CategoryOrder =
    [
        MentionPickerCategory.Sessions,
        MentionPickerCategory.Files,
        MentionPickerCategory.Agents,
        MentionPickerCategory.Devices,
        MentionPickerCategory.Plugins,
    ];

    private readonly Action<FileMentionSuggestion> _onInsert;
    private readonly Action<MentionPickerCategory?>? _onCategoryChanged;
    private readonly BatchObservableCollection<MentionPickerRow> _rows = [];
    private IReadOnlyList<FileMentionSuggestion> _candidates = [];
    private int _selectedRowIndex = -1;
    private MentionPickerCategory? _lastExitedCategory;

    public MentionPickerViewModel(
        Action<FileMentionSuggestion> onInsert,
        Action<MentionPickerCategory?>? onCategoryChanged = null)
    {
        _onInsert = onInsert;
        _onCategoryChanged = onCategoryChanged;
    }

    public ObservableCollection<MentionPickerRow> Rows => _rows;

    [ObservableProperty] public partial MentionPickerCategory? ActiveCategory { get; private set; }
    [ObservableProperty] public partial string Query { get; private set; } = "";
    [ObservableProperty] public partial string HeaderTitle { get; private set; } = "";
    [ObservableProperty] public partial string HeaderSummary { get; private set; } = "";
    [ObservableProperty] public partial LucideIconKind HeaderIcon { get; private set; } = LucideIconKind.AtSign;
    [ObservableProperty] public partial string FooterHint { get; private set; } = "";
    [ObservableProperty] public partial bool ShowEmptyCategoryState { get; private set; }

    public bool IsInCategory => ActiveCategory.HasValue;
    public bool IsSearchMode => !ActiveCategory.HasValue && !string.IsNullOrWhiteSpace(Query);
    public bool IsRootMode => !ActiveCategory.HasValue && string.IsNullOrWhiteSpace(Query);
    public bool HasHeaderSummary => !string.IsNullOrWhiteSpace(HeaderSummary);
    public bool HasSelectableRows => _rows.Any(static r => r.IsSelectable);

    public MentionPickerRow? SelectedRow =>
        _selectedRowIndex >= 0 && _selectedRowIndex < _rows.Count ? _rows[_selectedRowIndex] : null;

    /// <summary>Updates the candidate pool and active query, rebuilding the visible two-level or grouped search rows.</summary>
    public void Update(IReadOnlyList<FileMentionSuggestion> candidates, string query, bool preserveCategory = true)
    {
        _candidates = candidates;
        var trimmed = query.Trim();
        var queryChanged = !string.Equals(Query, trimmed, StringComparison.Ordinal);
        Query = trimmed;

        if (!preserveCategory)
        {
            ActiveCategory = null;
            _lastExitedCategory = null;
        }
        else if (ActiveCategory is { } active && candidates.Count == 0)
        {
            // Keep category only while suggestions exist; if completely empty the popup will close anyway.
            ActiveCategory = active;
        }

        RebuildRows(preferCategoryEntry: queryChanged ? null : _lastExitedCategory);
        _lastExitedCategory = null;
    }

    /// <summary>Rebuilds localized labels while keeping the active category and query intact.</summary>
    public void RefreshLocalization()
    {
        if (_candidates.Count == 0 && _rows.Count == 0) return;
        RebuildRows(preferCategoryEntry: null);
    }

    /// <summary>Resets transient drill-down state and rows when the mention popup closes.</summary>
    public void Reset()
    {
        var hadCategory = ActiveCategory.HasValue;
        ActiveCategory = null;
        _lastExitedCategory = null;
        Query = "";
        _candidates = [];
        _selectedRowIndex = -1;
        ShowEmptyCategoryState = false;
        _rows.Clear();
        NotifyModeProperties();
        if (hadCategory)
        {
            _onCategoryChanged?.Invoke(null);
        }
    }

    /// <summary>Drills into a specific category (Level 2).</summary>
    public void EnterCategory(MentionPickerCategory category)
    {
        if (ActiveCategory == category) return;
        ActiveCategory = category;
        _lastExitedCategory = null;
        RebuildRows(preferCategoryEntry: null);
        _onCategoryChanged?.Invoke(category);
    }

    /// <summary>Returns from Level 2 category view back to Level 1 root (or search) view.</summary>
    public bool TryGoBack()
    {
        if (ActiveCategory is not { } previous) return false;
        ActiveCategory = null;
        _lastExitedCategory = previous;
        RebuildRows(preferCategoryEntry: previous);
        _onCategoryChanged?.Invoke(null);
        return true;
    }

    /// <summary>Moves selection up/down across selectable rows, skipping non-interactive section headers.</summary>
    public bool MoveSelection(int delta)
    {
        if (_rows.Count == 0 || delta == 0) return false;

        var selectableIndices = new List<int>(_rows.Count);
        for (var i = 0; i < _rows.Count; i++)
        {
            if (_rows[i].IsSelectable) selectableIndices.Add(i);
        }
        if (selectableIndices.Count == 0) return false;

        var currentPos = selectableIndices.IndexOf(_selectedRowIndex);
        var nextPos = currentPos < 0
            ? (delta > 0 ? 0 : selectableIndices.Count - 1)
            : (currentPos + delta % selectableIndices.Count + selectableIndices.Count) % selectableIndices.Count;

        SetSelectedRowIndex(selectableIndices[nextPos]);
        return true;
    }

    /// <summary>Commits the currently highlighted row: drills into a category entry, or inserts a suggestion.</summary>
    public bool CommitSelected()
    {
        if (ShowEmptyCategoryState && ActiveCategory.HasValue)
        {
            SearchAllCategories();
            return true;
        }
        if (SelectedRow is not { } row) return false;
        ActivateRow(row);
        return true;
    }

    /// <summary>Drills into the highlighted row when it is a category entry (bound to Right arrow at end of query).</summary>
    public bool TryDrillIntoSelected()
    {
        if (SelectedRow is not { IsCategoryEntry: true } row) return false;
        EnterCategory(row.Category);
        return true;
    }

    [RelayCommand]
    private void ActivateRow(MentionPickerRow? row)
    {
        if (row is null) return;
        if (row.IsCategoryEntry)
        {
            EnterCategory(row.Category);
            return;
        }
        if (row.IsSuggestion && row.Suggestion is { } suggestion)
        {
            _onInsert(suggestion);
        }
    }

    [RelayCommand]
    private void GoBack() => TryGoBack();

    [RelayCommand]
    private void SearchAllCategories()
    {
        if (!ActiveCategory.HasValue) return;
        ActiveCategory = null;
        _lastExitedCategory = null;
        RebuildRows(preferCategoryEntry: null);
        _onCategoryChanged?.Invoke(null);
    }

    public static MentionPickerCategory Classify(FileMentionSuggestion suggestion) => suggestion.Kind switch
    {
        "session" => MentionPickerCategory.Sessions,
        "file" => MentionPickerCategory.Files,
        "agent" => MentionPickerCategory.Agents,
        Octopus.Core.Agents.CollabMentionKinds.DeviceAgent => MentionPickerCategory.Devices,
        "plugin" => MentionPickerCategory.Plugins,
        _ => MentionPickerCategory.Files,
    };

    private void RebuildRows(MentionPickerCategory? preferCategoryEntry)
    {
        var buckets = BucketByCategory(_candidates);
        var next = new List<MentionPickerRow>();
        ShowEmptyCategoryState = false;

        if (ActiveCategory is { } activeCategory)
        {
            BuildCategoryDrillDownRows(activeCategory, buckets[activeCategory], next);
        }
        else if (!string.IsNullOrWhiteSpace(Query))
        {
            BuildGlobalSearchRows(buckets, next);
        }
        else
        {
            BuildRootRows(buckets, next);
        }

        _rows.ReplaceAll(next);
        RestoreOrSelectFirst(preferCategoryEntry);
        UpdateChrome(buckets);
        NotifyModeProperties();
    }

    private void BuildRootRows(Dictionary<MentionPickerCategory, List<FileMentionSuggestion>> buckets, List<MentionPickerRow> next)
    {
        var nonEmptyCategories = CategoryOrder.Where(c => buckets[c].Count > 0).ToList();
        if (nonEmptyCategories.Count == 0) return;

        // When only a single category has candidates, skip the extra drill-down level and display items directly.
        if (nonEmptyCategories.Count == 1)
        {
            var only = nonEmptyCategories[0];
            if (only == MentionPickerCategory.Devices)
            {
                AppendDeviceGroupedRows(buckets[only], next, isFirstSection: true);
            }
            else
            {
                foreach (var suggestion in buckets[only])
                {
                    next.Add(CreateSuggestionRow(suggestion, only, includeBadge: false, groupedUnderDevice: false));
                }
            }
            return;
        }

        // Section 1: High-signal quick picks (Sessions -> Files -> fallback Agents when empty).
        var suggested = BuildSuggestedPicks(buckets);
        if (suggested.Count > 0)
        {
            next.Add(MentionPickerRow.CreateSectionHeader(
                AppLangResources.Get(AppLangResourceKind.MentionPickerSectionSuggested),
                LucideIconKind.Sparkles,
                MentionPickerCategory.Sessions,
                isFirst: true));
            foreach (var (suggestion, category) in suggested)
            {
                next.Add(CreateSuggestionRow(suggestion, category, includeBadge: true, groupedUnderDevice: false));
            }
        }

        // Section 2: Compact two-level category directory in strict priority order.
        next.Add(MentionPickerRow.CreateSectionHeader(
            AppLangResources.Get(AppLangResourceKind.MentionPickerSectionBrowse),
            LucideIconKind.AtSign,
            MentionPickerCategory.Files,
            isFirst: suggested.Count == 0));

        foreach (var category in nonEmptyCategories)
        {
            var items = buckets[category];
            next.Add(MentionPickerRow.CreateCategoryEntry(
                category,
                CategoryLabel(category),
                CategoryIcon(category),
                BuildCategoryPreview(category, items),
                BuildCategoryCountBadge(category, items)));
        }
    }

    private void BuildCategoryDrillDownRows(
        MentionPickerCategory category,
        List<FileMentionSuggestion> items,
        List<MentionPickerRow> next)
    {
        if (items.Count == 0)
        {
            ShowEmptyCategoryState = true;
            return;
        }

        if (category == MentionPickerCategory.Devices)
        {
            AppendDeviceGroupedRows(items, next, isFirstSection: true);
            return;
        }

        var ordered = category == MentionPickerCategory.Sessions
            ? OrderSessionsRunningFirst(items)
            : items;

        foreach (var suggestion in ordered)
        {
            next.Add(CreateSuggestionRow(suggestion, category, includeBadge: false, groupedUnderDevice: false));
        }
    }

    private void BuildGlobalSearchRows(
        Dictionary<MentionPickerCategory, List<FileMentionSuggestion>> buckets,
        List<MentionPickerRow> next)
    {
        var nonEmptyCategories = CategoryOrder.Where(c => buckets[c].Count > 0).ToList();
        if (nonEmptyCategories.Count == 0) return;

        var isFirst = true;
        foreach (var category in nonEmptyCategories)
        {
            var items = category == MentionPickerCategory.Sessions
                ? OrderSessionsRunningFirst(buckets[category])
                : buckets[category];

            next.Add(MentionPickerRow.CreateSectionHeader(
                CategoryLabel(category),
                CategoryIcon(category),
                category,
                items.Count.ToString(),
                isFirst));
            isFirst = false;

            var limit = nonEmptyCategories.Count == 1 ? items.Count : Math.Min(items.Count, MaxGlobalSearchPerCategory);
            for (var i = 0; i < limit; i++)
            {
                next.Add(CreateSuggestionRow(items[i], category, includeBadge: false, groupedUnderDevice: false));
            }
        }
    }

    private static List<(FileMentionSuggestion Suggestion, MentionPickerCategory Category)> BuildSuggestedPicks(
        Dictionary<MentionPickerCategory, List<FileMentionSuggestion>> buckets)
    {
        var picks = new List<(FileMentionSuggestion, MentionPickerCategory)>(4);

        var sessions = OrderSessionsRunningFirst(buckets[MentionPickerCategory.Sessions]);
        for (var i = 0; i < Math.Min(MaxSuggestedSessions, sessions.Count); i++)
        {
            picks.Add((sessions[i], MentionPickerCategory.Sessions));
        }

        var files = buckets[MentionPickerCategory.Files];
        for (var i = 0; i < Math.Min(MaxSuggestedFiles, files.Count); i++)
        {
            picks.Add((files[i], MentionPickerCategory.Files));
        }

        if (picks.Count < MinSuggestedFallbackCount)
        {
            var agents = buckets[MentionPickerCategory.Agents];
            var needed = Math.Min(MinSuggestedFallbackCount - picks.Count, agents.Count);
            for (var i = 0; i < needed; i++)
            {
                picks.Add((agents[i], MentionPickerCategory.Agents));
            }
        }

        return picks;
    }

    private static void AppendDeviceGroupedRows(
        List<FileMentionSuggestion> deviceItems,
        List<MentionPickerRow> next,
        bool isFirstSection)
    {
        var groups = new List<(string DeviceName, List<FileMentionSuggestion> Items)>();
        var byDevice = new Dictionary<string, List<FileMentionSuggestion>>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in deviceItems)
        {
            var (deviceName, _) = SplitDeviceAgentName(item.RelativePath);
            if (!byDevice.TryGetValue(deviceName, out var list))
            {
                list = [];
                byDevice[deviceName] = list;
                groups.Add((deviceName, list));
            }
            list.Add(item);
        }

        var first = isFirstSection;
        foreach (var (deviceName, items) in groups)
        {
            next.Add(MentionPickerRow.CreateSectionHeader(
                deviceName,
                LucideIconKind.Monitor,
                MentionPickerCategory.Devices,
                items.Count.ToString(),
                first));
            first = false;

            foreach (var item in items)
            {
                next.Add(CreateSuggestionRow(item, MentionPickerCategory.Devices, includeBadge: false, groupedUnderDevice: true));
            }
        }
    }

    private static MentionPickerRow CreateSuggestionRow(
        FileMentionSuggestion suggestion,
        MentionPickerCategory category,
        bool includeBadge,
        bool groupedUnderDevice)
    {
        var title = suggestion.DisplayName;
        var subtitle = suggestion.Subtitle;
        var icon = CategoryIcon(category);
        var showStatusDot = false;
        var isStatusRunning = false;

        switch (category)
        {
            case MentionPickerCategory.Sessions:
                showStatusDot = true;
                isStatusRunning = IsRunningStatus(suggestion.Status);
                break;

            case MentionPickerCategory.Files:
                icon = ResolveFileIcon(suggestion.RelativePath);
                break;

            case MentionPickerCategory.Devices:
                var (deviceName, agentName) = SplitDeviceAgentName(suggestion.RelativePath);
                if (groupedUnderDevice)
                {
                    title = $"@{agentName}";
                    subtitle = AppLangResources.Get(AppLangResourceKind.MentionPickerDeviceNewBranchShort);
                }
                else
                {
                    title = $"@{agentName}";
                    subtitle = deviceName;
                }
                break;

            case MentionPickerCategory.Plugins:
                title = suggestion.RelativePath;
                break;
        }

        var badge = includeBadge ? ResolveBadgeText(suggestion, category) : null;
        return MentionPickerRow.CreateSuggestion(
            suggestion,
            category,
            title,
            subtitle,
            badge,
            icon,
            showStatusDot,
            isStatusRunning);
    }

    private void RestoreOrSelectFirst(MentionPickerCategory? preferCategoryEntry)
    {
        var chosen = -1;
        if (preferCategoryEntry is { } preferred)
        {
            for (var i = 0; i < _rows.Count; i++)
            {
                if (_rows[i].IsCategoryEntry && _rows[i].Category == preferred)
                {
                    chosen = i;
                    break;
                }
            }
        }

        if (chosen < 0)
        {
            for (var i = 0; i < _rows.Count; i++)
            {
                if (_rows[i].IsSelectable)
                {
                    chosen = i;
                    break;
                }
            }
        }

        SetSelectedRowIndex(chosen);
    }

    private void SetSelectedRowIndex(int index)
    {
        _selectedRowIndex = index;
        FileMentionSuggestion? selectedSuggestion = null;

        for (var i = 0; i < _rows.Count; i++)
        {
            var isSelected = i == index;
            _rows[i].IsSelected = isSelected;
            if (isSelected && _rows[i].IsSuggestion)
            {
                selectedSuggestion = _rows[i].Suggestion;
            }
        }

        foreach (var candidate in _candidates)
        {
            candidate.IsSelected = ReferenceEquals(candidate, selectedSuggestion);
        }

        OnPropertyChanged(nameof(SelectedRow));
    }

    private void UpdateChrome(Dictionary<MentionPickerCategory, List<FileMentionSuggestion>> buckets)
    {
        if (ActiveCategory is { } category)
        {
            HeaderIcon = CategoryIcon(category);
            HeaderTitle = CategoryLabel(category);
            HeaderSummary = BuildCategoryCountBadge(category, buckets[category]);
            FooterHint = AppLangResources.Get(AppLangResourceKind.MentionPickerFooterCategory);
        }
        else if (!string.IsNullOrWhiteSpace(Query))
        {
            HeaderIcon = LucideIconKind.Search;
            HeaderTitle = AppLangResources.Format(AppLangResourceKind.MentionPickerSearchHeader, Query);
            HeaderSummary = AppLangResources.Format(AppLangResourceKind.MentionPickerItemCount, _candidates.Count);
            FooterHint = AppLangResources.Get(AppLangResourceKind.MentionPickerFooterSearch);
        }
        else
        {
            var nonEmpty = CategoryOrder.Where(c => buckets[c].Count > 0).ToList();
            if (nonEmpty.Count == 1)
            {
                var only = nonEmpty[0];
                HeaderIcon = CategoryIcon(only);
                HeaderTitle = CategoryLabel(only);
                HeaderSummary = BuildCategoryCountBadge(only, buckets[only]);
                FooterHint = AppLangResources.Get(AppLangResourceKind.MentionPickerFooterSearch);
            }
            else
            {
                HeaderIcon = LucideIconKind.AtSign;
                HeaderTitle = AppLangResources.Get(AppLangResourceKind.MentionPickerHeaderTitle);
                HeaderSummary = AppLangResources.Format(AppLangResourceKind.MentionPickerItemCount, _candidates.Count);
                FooterHint = AppLangResources.Get(AppLangResourceKind.MentionPickerFooterRoot);
            }
        }
    }

    private void NotifyModeProperties()
    {
        OnPropertyChanged(nameof(IsInCategory));
        OnPropertyChanged(nameof(IsSearchMode));
        OnPropertyChanged(nameof(IsRootMode));
        OnPropertyChanged(nameof(HasHeaderSummary));
        OnPropertyChanged(nameof(HasSelectableRows));
        OnPropertyChanged(nameof(SelectedRow));
    }

    private static Dictionary<MentionPickerCategory, List<FileMentionSuggestion>> BucketByCategory(
        IReadOnlyList<FileMentionSuggestion> candidates)
    {
        var buckets = new Dictionary<MentionPickerCategory, List<FileMentionSuggestion>>(CategoryOrder.Length);
        foreach (var category in CategoryOrder)
        {
            buckets[category] = [];
        }
        foreach (var item in candidates)
        {
            buckets[Classify(item)].Add(item);
        }
        return buckets;
    }

    private static List<FileMentionSuggestion> OrderSessionsRunningFirst(List<FileMentionSuggestion> sessions)
    {
        if (sessions.Count <= 1) return sessions;
        var running = new List<FileMentionSuggestion>(sessions.Count);
        var others = new List<FileMentionSuggestion>(sessions.Count);
        foreach (var s in sessions)
        {
            if (IsRunningStatus(s.Status)) running.Add(s);
            else others.Add(s);
        }
        if (running.Count == 0 || others.Count == 0) return sessions;
        running.AddRange(others);
        return running;
    }

    private static bool IsRunningStatus(string? status) =>
        !string.IsNullOrWhiteSpace(status)
        && (status.Contains("running", StringComparison.OrdinalIgnoreCase)
            || status.Contains("working", StringComparison.OrdinalIgnoreCase)
            || status.Contains("busy", StringComparison.OrdinalIgnoreCase)
            || status.Contains("active", StringComparison.OrdinalIgnoreCase));

    private static string BuildCategoryPreview(MentionPickerCategory category, List<FileMentionSuggestion> items)
    {
        if (items.Count == 0) return "";

        if (category == MentionPickerCategory.Devices)
        {
            var deviceNames = new List<string>(3);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                var (deviceName, _) = SplitDeviceAgentName(item.RelativePath);
                if (seen.Add(deviceName))
                {
                    deviceNames.Add(deviceName);
                    if (deviceNames.Count >= 3) break;
                }
            }
            return string.Join(" · ", deviceNames);
        }

        var ordered = category == MentionPickerCategory.Sessions ? OrderSessionsRunningFirst(items) : items;
        var previews = new List<string>(2);
        for (var i = 0; i < Math.Min(2, ordered.Count); i++)
        {
            var label = category == MentionPickerCategory.Files
                ? ordered[i].DisplayName
                : ordered[i].RelativePath;
            previews.Add(label);
        }
        return string.Join(", ", previews);
    }

    private static string BuildCategoryCountBadge(MentionPickerCategory category, List<FileMentionSuggestion> items)
    {
        if (category == MentionPickerCategory.Devices)
        {
            var deviceCount = items
                .Select(static i => SplitDeviceAgentName(i.RelativePath).DeviceName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();
            return AppLangResources.Format(AppLangResourceKind.MentionPickerDeviceCountSummary, deviceCount, items.Count);
        }
        return items.Count.ToString();
    }

    private static (string DeviceName, string AgentName) SplitDeviceAgentName(string relativePath)
    {
        var slash = relativePath.IndexOf('/');
        if (slash > 0 && slash + 1 < relativePath.Length)
        {
            return (relativePath[..slash], relativePath[(slash + 1)..]);
        }
        return (relativePath, relativePath);
    }

    private static string CategoryLabel(MentionPickerCategory category) => category switch
    {
        MentionPickerCategory.Sessions => AppLangResources.Get(AppLangResourceKind.MentionPickerCategorySessions),
        MentionPickerCategory.Files => AppLangResources.Get(AppLangResourceKind.MentionPickerCategoryFiles),
        MentionPickerCategory.Agents => AppLangResources.Get(AppLangResourceKind.MentionPickerCategoryAgents),
        MentionPickerCategory.Devices => AppLangResources.Get(AppLangResourceKind.MentionPickerCategoryDevices),
        MentionPickerCategory.Plugins => AppLangResources.Get(AppLangResourceKind.MentionPickerCategoryPlugins),
        _ => "",
    };

    private static string ResolveBadgeText(FileMentionSuggestion suggestion, MentionPickerCategory category)
    {
        if (!string.IsNullOrWhiteSpace(suggestion.CustomBadge)) return suggestion.CustomBadge;
        return category switch
        {
            MentionPickerCategory.Sessions => AppLangResources.Get(AppLangResourceKind.MentionPickerBadgeSession),
            MentionPickerCategory.Files => AppLangResources.Get(AppLangResourceKind.MentionPickerBadgeFile),
            MentionPickerCategory.Agents => AppLangResources.Get(AppLangResourceKind.MentionPickerBadgeAgent),
            MentionPickerCategory.Devices => AppLangResources.Get(AppLangResourceKind.MentionPickerBadgeDevice),
            MentionPickerCategory.Plugins => AppLangResources.Get(AppLangResourceKind.MentionPickerBadgePlugin),
            _ => "",
        };
    }

    private static LucideIconKind CategoryIcon(MentionPickerCategory category) => category switch
    {
        MentionPickerCategory.Sessions => LucideIconKind.MessageSquare,
        MentionPickerCategory.Files => LucideIconKind.Files,
        MentionPickerCategory.Agents => LucideIconKind.Bot,
        MentionPickerCategory.Devices => LucideIconKind.Monitor,
        MentionPickerCategory.Plugins => LucideIconKind.Plug,
        _ => LucideIconKind.FileCode,
    };

    private static LucideIconKind ResolveFileIcon(string relativePath)
    {
        var ext = Path.GetExtension(relativePath);
        if (string.IsNullOrEmpty(ext)) return LucideIconKind.FileText;
        return ext.ToLowerInvariant() switch
        {
            ".json" or ".yaml" or ".yml" or ".toml" or ".xml" or ".csproj" or ".slnx" => LucideIconKind.FileJson,
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".svg" or ".ico" => LucideIconKind.Image,
            ".md" or ".txt" or ".log" or ".csv" or ".xlf" => LucideIconKind.FileText,
            _ => LucideIconKind.FileCode,
        };
    }
}
