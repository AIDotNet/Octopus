using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.Core.Bots;
using TKCode.Arc;
using TKCode.Arc.Localization;

namespace Octopus.App.Bots.Calendar;

public enum BotCalendarViewMode
{
    Timeline,
    Week,
    Month,
    Tasks,
    Routines
}

/// <summary>Identifies the backing Octopus entity attached to a TKCode.Arc calendar event via <c>Tag</c>.</summary>
internal sealed record BotCalendarEntityRef(
    string BotId,
    string? WorkItemId,
    string? ScheduleId,
    bool IsRecurringOccurrence = false);

public sealed partial class BotCalendarUrgentItemVm(
    string botId,
    string botName,
    string initial,
    IBrush avatarBrush,
    string workItemId,
    int number,
    string title,
    bool isOverdue,
    string badgeText,
    Action select) : ObservableObject
{
    public string BotId { get; } = botId;
    public string BotName { get; } = botName;
    public string Initial { get; } = initial;
    public IBrush AvatarBrush { get; } = avatarBrush;
    public string WorkItemId { get; } = workItemId;
    public string NumberText => $"#{number}";
    public string Title { get; } = title;
    public bool IsOverdue { get; } = isOverdue;
    public string BadgeText { get; } = badgeText;

    [RelayCommand]
    private void Select() => select();
}

public sealed partial class BotCalendarQuickPickVm(
    string botName,
    string initial,
    IBrush avatarBrush,
    int number,
    string title,
    string rangeText,
    bool isOverdue,
    bool isNeedsYou,
    bool isDone,
    Action select) : ObservableObject
{
    public string BotName { get; } = botName;
    public string Initial { get; } = initial;
    public IBrush AvatarBrush { get; } = avatarBrush;
    public string NumberText => $"#{number}";
    public string Title { get; } = title;
    public string RangeText { get; } = rangeText;
    public bool IsOverdue { get; } = isOverdue;
    public bool IsNeedsYou { get; } = isNeedsYou;
    public bool IsDone { get; } = isDone;

    [RelayCommand]
    private void Select() => select();
}

public sealed partial class BotCalendarInspectorOptionVm(string label, Action choose) : ObservableObject
{
    public string Label { get; } = label;

    [RelayCommand]
    private void Choose() => choose();
}

public sealed partial class BotCalendarDependencyChipVm(string itemId, int number, string title, Action remove) : ObservableObject
{
    public string ItemId { get; } = itemId;
    public string Label { get; } = $"#{number} {title}";

    [RelayCommand]
    private void Remove() => remove();
}

public sealed partial class BotCalendarDependencyChoiceVm(string itemId, int number, string title, Action add) : ObservableObject
{
    public string ItemId { get; } = itemId;
    public string Label { get; } = $"#{number} {title}";

    [RelayCommand]
    private void Add() => add();
}

/// <summary>
/// ViewModel and bidirectional TKCode.Arc block adapter for the Bot Calendar &amp; Scheduling hub
/// (<see cref="GanttTimeline"/>, <see cref="WeekCalendar"/>, <see cref="MonthCalendar"/>,
/// <see cref="AgentTasks"/>, <see cref="AgentRoutines"/>, and the companion Inspector with <see cref="Timeline"/>).
/// </summary>
public sealed partial class BotCalendarViewModel : ObservableObject, IDisposable
{
    private const int HighFrequencyFoldThreshold = 3;

    private readonly IBotService _bots;
    private readonly BotScheduler _scheduler;
    private readonly IDialogService _dialogs;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, (string BotId, string WorkItemId)> _ganttTaskIndex = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string BotId, string WorkItemId)> _boardTaskIndex = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string BotId, string ScheduleId)> _routineIndex = new(StringComparer.Ordinal);

    private bool _disposed;
    private bool _hydrating;
    private bool _applyingBlockMutation;

    private string? _selectedBotId;
    private string? _selectedWorkItemId;
    private string? _selectedScheduleId;

    public BotCalendarViewModel(
        IBotService bots,
        BotScheduler scheduler,
        IDialogService dialogs,
        TimeProvider? time = null)
    {
        _bots = bots;
        _scheduler = scheduler;
        _dialogs = dialogs;
        _time = time ?? TimeProvider.System;

        var today = LocalToday;
        GanttToday = today;
        WeekDate = today;
        MonthDate = new DateOnly(today.Year, today.Month, 1);
        MonthSelectedDate = today;

        ApplyLocalizedLabels();
        _bots.Changed += OnBotsChanged;
        ArcLanguage.Changed += OnLanguageChanged;
        Refresh();
    }

    /// <summary>Raised when Gantt groups or tasks should be pushed to <see cref="GanttTimeline"/>.</summary>
    public event EventHandler? GanttDataUpdated;

    /// <summary>Raised when Week calendars or events should be pushed to <see cref="WeekCalendar"/>.</summary>
    public event EventHandler? WeekDataUpdated;

    /// <summary>Raised when Month calendars or events should be pushed to <see cref="MonthCalendar"/>.</summary>
    public event EventHandler? MonthDataUpdated;

    private DateOnly LocalToday => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_time.GetUtcNow(), _time.LocalTimeZone).DateTime);
    private static bool IsZh => BotCalendarArcLabels.IsZh;

    public ObservableCollection<SelectOption> ScopeOptions { get; } = [];
    public ObservableCollection<AgentTaskItem> BoardTasks { get; } = [];
    public ObservableCollection<AgentRoutine> RoutineItems { get; } = [];
    public ObservableCollection<TimelineEvent> SelectedRunTimeline { get; } = [];
    public ObservableCollection<BotCalendarInspectorOptionVm> SelectedOptions { get; } = [];
    public ObservableCollection<BotCalendarUrgentItemVm> UrgentOverviewItems { get; } = [];
    public ObservableCollection<BotCalendarQuickPickVm> QuickPickTasks { get; } = [];
    public ObservableCollection<BotCalendarDependencyChipVm> SelectedDependencies { get; } = [];
    public ObservableCollection<BotCalendarDependencyChoiceVm> AvailableDependencies { get; } = [];

    public IReadOnlyList<GanttGroup> GanttGroups { get; private set; } = [];
    public IReadOnlyList<GanttTask> GanttTasks { get; private set; } = [];
    public IReadOnlyList<WeekCalendarSource> WeekCalendars { get; private set; } = [];
    public IReadOnlyList<WeekCalendarEvent> WeekEvents { get; private set; } = [];
    public IReadOnlyList<MonthCalendarSource> MonthCalendars { get; private set; } = [];
    public IReadOnlyList<MonthCalendarEvent> MonthEvents { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsTimelineView),
        nameof(IsWeekView),
        nameof(IsMonthView),
        nameof(IsTasksView),
        nameof(IsRoutinesView),
        nameof(SelectedViewKey),
        nameof(AutoHideHostInspector))]
    public partial BotCalendarViewMode ViewMode { get; set; } = BotCalendarViewMode.Timeline;

    /// <summary>Two-way string key bound to the top-bar <see cref="SegmentedControl"/>.</summary>
    public string SelectedViewKey
    {
        get => ViewMode switch
        {
            BotCalendarViewMode.Week => "week",
            BotCalendarViewMode.Month => "month",
            BotCalendarViewMode.Tasks => "tasks",
            BotCalendarViewMode.Routines => "routines",
            _ => "timeline",
        };
        set
        {
            var next = value switch
            {
                "week" => BotCalendarViewMode.Week,
                "month" => BotCalendarViewMode.Month,
                "tasks" => BotCalendarViewMode.Tasks,
                "routines" => BotCalendarViewMode.Routines,
                _ => BotCalendarViewMode.Timeline,
            };
            if (ViewMode != next)
            {
                ViewMode = next;
            }
        }
    }

    public bool IsTimelineView => ViewMode == BotCalendarViewMode.Timeline;
    public bool IsWeekView => ViewMode == BotCalendarViewMode.Week;
    public bool IsMonthView => ViewMode == BotCalendarViewMode.Month;
    public bool IsTasksView => ViewMode == BotCalendarViewMode.Tasks;
    public bool IsRoutinesView => ViewMode == BotCalendarViewMode.Routines;

    /// <summary>
    /// True when the active TKCode.Arc block owns its own detail surface (<see cref="MonthCalendar"/> docked day panel
    /// or <see cref="AgentRoutines"/> inline expansion), so the host right inspector collapses automatically.
    /// </summary>
    public bool AutoHideHostInspector => ViewMode is BotCalendarViewMode.Month or BotCalendarViewMode.Routines;

    [ObservableProperty] public partial string SelectedScopeBotId { get; set; } = "";
    [ObservableProperty] public partial bool ShowBuiltIn { get; set; }
    [ObservableProperty] public partial bool ShowCompleted { get; set; } = true;

    [ObservableProperty] public partial string GanttTitle { get; private set; } = "";
    [ObservableProperty] public partial DateOnly GanttToday { get; private set; }
    [ObservableProperty] public partial GanttZoom GanttZoom { get; set; } = GanttZoom.Week;
    [ObservableProperty] public partial DateOnly WeekDate { get; set; }
    [ObservableProperty] public partial DateOnly MonthDate { get; set; }
    [ObservableProperty] public partial DateOnly MonthSelectedDate { get; set; }
    [ObservableProperty] public partial string MonthWorkspaceName { get; private set; } = "Octopus";

    [ObservableProperty] public partial CultureInfo CalendarCulture { get; private set; } = CultureInfo.CurrentUICulture;
    [ObservableProperty] public partial WeekCalendarLabels WeekLabels { get; private set; } = new();
    [ObservableProperty] public partial MonthCalendarLabels MonthLabels { get; private set; } = new();
    [ObservableProperty] public partial AgentTasksLabels TasksLabels { get; private set; } = new();
    [ObservableProperty] public partial AgentRoutinesLabels RoutinesLabels { get; private set; } = new();
    [ObservableProperty] public partial string? BoardAgentFilter { get; set; }

    [ObservableProperty] public partial bool HasScheduledTasks { get; private set; }
    [ObservableProperty] public partial bool HasUnscheduledTasks { get; private set; }
    [ObservableProperty] public partial bool HasBoardTasks { get; private set; }
    [ObservableProperty] public partial bool HasRoutineItems { get; private set; }
    [ObservableProperty] public partial bool IsGanttEmpty { get; private set; }
    [ObservableProperty] public partial string? TasksUrgentBadge { get; private set; }
    [ObservableProperty] public partial string? RoutinesActiveBadge { get; private set; }
    [ObservableProperty] public partial string? ExportNotice { get; private set; }
    [ObservableProperty] public partial bool HasExportNotice { get; private set; }

    // Inspector state
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowOverviewInspector))]
    public partial bool HasSelectedTask { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowOverviewInspector))]
    public partial bool HasSelectedStandaloneSchedule { get; private set; }

    public bool ShowOverviewInspector => !HasSelectedTask && !HasSelectedStandaloneSchedule;

    [ObservableProperty] public partial string SelectedBotName { get; private set; } = "";
    [ObservableProperty] public partial string SelectedBotInitial { get; private set; } = "B";
    [ObservableProperty] public partial IBrush SelectedBotBrush { get; private set; } = Brushes.SlateBlue;
    [ObservableProperty] public partial string SelectedNumberText { get; private set; } = "";
    [ObservableProperty] public partial string SelectedTitle { get; private set; } = "";
    [ObservableProperty] public partial string SelectedStatusLabel { get; private set; } = "";
    [ObservableProperty] public partial bool SelectedIsOverdue { get; private set; }
    [ObservableProperty] public partial bool SelectedIsClosed { get; private set; }
    [ObservableProperty] public partial bool SelectedIsUnscheduled { get; private set; }
    [ObservableProperty] public partial string? SelectedQuestion { get; private set; }
    [ObservableProperty] public partial bool HasSelectedQuestion { get; private set; }
    [ObservableProperty] public partial string? SelectedMeta { get; private set; }
    [ObservableProperty] public partial bool HasSelectedMeta { get; private set; }
    [ObservableProperty] public partial bool ShowSelectedOptions { get; private set; }
    [ObservableProperty] public partial DateOnly? SelectedStartDate { get; set; }
    [ObservableProperty] public partial DateOnly? SelectedDueDate { get; set; }
    [ObservableProperty] public partial bool CanExtendSelected { get; private set; }
    [ObservableProperty] public partial double SelectedProgress { get; set; }
    [ObservableProperty] public partial string SelectedProgressText { get; private set; } = "0%";
    [ObservableProperty] public partial bool HasSelectedDependencies { get; private set; }
    [ObservableProperty] public partial bool HasAvailableDependencies { get; private set; }

    [ObservableProperty] public partial bool HasLinkedSchedule { get; private set; }
    [ObservableProperty] public partial string LinkedScheduleTitle { get; private set; } = "";
    [ObservableProperty] public partial string LinkedScheduleRuleText { get; private set; } = "";
    [ObservableProperty] public partial string LinkedScheduleWindowText { get; private set; } = "";
    [ObservableProperty] public partial string LinkedSchedulePolicyText { get; private set; } = "";
    [ObservableProperty] public partial bool LinkedScheduleEnabled { get; set; }
    [ObservableProperty] public partial bool HasRunHistory { get; private set; }
    [ObservableProperty] public partial bool HasUrgentOverviewItems { get; private set; }
    [ObservableProperty] public partial bool HasQuickPickTasks { get; private set; }
    [ObservableProperty] public partial int SummaryTodayCount { get; private set; }
    [ObservableProperty] public partial int SummaryOverdueCount { get; private set; }
    [ObservableProperty] public partial int SummaryNeedsYouCount { get; private set; }

    public TimeZoneInfo LocalTimeZone => _time.LocalTimeZone;

    partial void OnViewModeChanged(BotCalendarViewMode value)
    {
        if (!_hydrating) Refresh();
    }

    partial void OnSelectedScopeBotIdChanged(string value)
    {
        if (_hydrating) return;
        var scopedBot = string.IsNullOrWhiteSpace(value)
            ? null
            : _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, value, StringComparison.Ordinal));
        _hydrating = true;
        BoardAgentFilter = scopedBot?.Name;
        _hydrating = false;
        Refresh();
    }

    partial void OnBoardAgentFilterChanged(string? value)
    {
        if (_hydrating) return;
        var match = string.IsNullOrWhiteSpace(value)
            ? null
            : _bots.Bots.FirstOrDefault(b => string.Equals(b.Name, value, StringComparison.Ordinal));
        var nextScope = match?.Id ?? "";
        if (!string.Equals(SelectedScopeBotId, nextScope, StringComparison.Ordinal))
        {
            _hydrating = true;
            SelectedScopeBotId = nextScope;
            _hydrating = false;
            Refresh();
        }
    }

    partial void OnShowBuiltInChanged(bool value)
    {
        if (!_hydrating) Refresh();
    }

    partial void OnShowCompletedChanged(bool value)
    {
        if (!_hydrating) Refresh();
    }

    partial void OnWeekDateChanged(DateOnly value)
    {
        if (!_hydrating && ViewMode == BotCalendarViewMode.Week) Refresh();
    }

    partial void OnMonthDateChanged(DateOnly value)
    {
        if (!_hydrating && ViewMode == BotCalendarViewMode.Month) Refresh();
    }

    partial void OnSelectedStartDateChanged(DateOnly? value)
    {
        if (_hydrating || _selectedBotId is null || _selectedWorkItemId is null) return;
        var existing = FindSelectedWorkItem();
        if (existing is null) return;
        var tz = _time.LocalTimeZone;
        DateTimeOffset? nextStart = value is { } d
            ? PreserveOrDefaultTime(d, existing.StartAt, new TimeOnly(9, 0), tz)
            : null;
        if (existing.StartAt == nextStart) return;
        _bots.UpdateWorkItem(_selectedBotId, _selectedWorkItemId, startAt: nextStart, updateStartAt: true);
    }

    partial void OnSelectedDueDateChanged(DateOnly? value)
    {
        if (_hydrating || _selectedBotId is null || _selectedWorkItemId is null) return;
        var existing = FindSelectedWorkItem();
        if (existing is null) return;
        var tz = _time.LocalTimeZone;
        var oldDue = existing.DueAt;
        DateTimeOffset? nextDue = value is { } d
            ? PreserveOrDefaultTime(d, existing.DueAt, new TimeOnly(18, 0), tz)
            : null;
        if (existing.DueAt == nextDue) return;
        _bots.UpdateWorkItem(_selectedBotId, _selectedWorkItemId, dueAt: nextDue, updateDueAt: true);
        if (oldDue is { } prev && nextDue is { } updated)
        {
            SyncLinkedScheduleEndsAt(_selectedBotId, _selectedWorkItemId, prev, updated);
        }
    }

    partial void OnSelectedProgressChanged(double value)
    {
        var pct = Math.Clamp((int)Math.Round(value), 0, 100);
        SelectedProgressText = $"{pct}%";
        if (_hydrating || _selectedBotId is null || _selectedWorkItemId is null) return;
        var existing = FindSelectedWorkItem();
        if (existing is null || existing.Progress == pct) return;
        _bots.UpdateWorkItem(_selectedBotId, _selectedWorkItemId, progress: pct, updateProgress: true);
    }

    partial void OnLinkedScheduleEnabledChanged(bool value)
    {
        if (_hydrating || _selectedBotId is null || _selectedScheduleId is null) return;
        _scheduler.SetEnabled(_selectedBotId, _selectedScheduleId, value);
    }

    [RelayCommand]
    private void SetViewTimeline() => ViewMode = BotCalendarViewMode.Timeline;

    [RelayCommand]
    private void SetViewWeek() => ViewMode = BotCalendarViewMode.Week;

    [RelayCommand]
    private void SetViewMonth() => ViewMode = BotCalendarViewMode.Month;

    [RelayCommand]
    private void SetViewTasks() => ViewMode = BotCalendarViewMode.Tasks;

    [RelayCommand]
    private void SetViewRoutines() => ViewMode = BotCalendarViewMode.Routines;

    [RelayCommand]
    private void ToggleBuiltIn() => ShowBuiltIn = !ShowBuiltIn;

    [RelayCommand]
    private void ToggleShowCompleted() => ShowCompleted = !ShowCompleted;

    [RelayCommand]
    private void DismissExportNotice()
    {
        ExportNotice = null;
        HasExportNotice = false;
    }

    [RelayCommand]
    private void ClearSelection()
    {
        _selectedBotId = null;
        _selectedWorkItemId = null;
        _selectedScheduleId = null;
        RefreshInspector();
    }

    [RelayCommand]
    private void OpenLinkedRoutineInRoutines()
    {
        ViewMode = BotCalendarViewMode.Routines;
    }

    [RelayCommand]
    private async Task CreateScheduledTaskAsync()
    {
        var targetBot = ResolveTargetBotForCreate();
        if (targetBot is null) return;

        var draft = await _dialogs.AskWorkItemAsync().ConfigureAwait(true);
        if (draft is null) return;

        var now = _time.GetUtcNow();
        var startAt = draft.StartAt;
        var dueAt = draft.DueAt;
        if (!startAt.HasValue && !dueAt.HasValue)
        {
            var local = TimeZoneInfo.ConvertTime(now, _time.LocalTimeZone).Date;
            startAt = new DateTimeOffset(local.AddHours(9), _time.LocalTimeZone.GetUtcOffset(local));
            dueAt = new DateTimeOffset(local.AddDays(3).AddHours(18), _time.LocalTimeZone.GetUtcOffset(local.AddDays(3)));
        }

        var created = _bots.AddWorkItem(
            targetBot.Id,
            draft.Title,
            draft.Status,
            draft.Question,
            draft.Options,
            targetBot.HomeChatId,
            meta: null,
            startAt: startAt,
            dueAt: dueAt,
            isAllDay: draft.IsAllDay);
        if (created is null) return;

        if (draft.FollowUp is { } fu)
        {
            var prompt = string.IsNullOrWhiteSpace(fu.Prompt)
                ? $"Follow up on work item #{created.Number} \"{created.Title}\": check latest progress, update status/progress, and report blockers."
                : fu.Prompt;
            try
            {
                _scheduler.Create(
                    targetBot.Id,
                    prompt,
                    fu.Cron,
                    runAt: null,
                    title: $"Follow up: {created.Title}",
                    chatId: targetBot.HomeChatId,
                    createdBy: "user",
                    workItemId: created.Id,
                    startsAt: startAt,
                    endsAt: dueAt is { } d && d > now ? d : null,
                    stopWhenWorkItemClosed: true);
            }
            catch (ArgumentException)
            {
                // Keep the created work item even if the follow-up boundary was in the past.
            }
        }

        SelectTask(targetBot.Id, created.Id);
    }

    [RelayCommand]
    private async Task EditSelectedTaskAsync()
    {
        if (_selectedBotId is null || _selectedWorkItemId is null) return;
        var item = FindSelectedWorkItem();
        if (item is null) return;

        var draft = await _dialogs.AskWorkItemAsync(item).ConfigureAwait(true);
        if (draft is null) return;

        _bots.UpdateWorkItem(
            _selectedBotId,
            item.Id,
            title: draft.Title,
            status: draft.Status,
            question: draft.Question,
            updateQuestion: true,
            options: draft.Options,
            updateOptions: true,
            startAt: draft.StartAt,
            updateStartAt: true,
            dueAt: draft.DueAt,
            updateDueAt: true,
            isAllDay: draft.IsAllDay);
    }

    [RelayCommand]
    private void ScheduleSelectedThisWeek()
    {
        if (_selectedBotId is null || _selectedWorkItemId is null) return;
        var tz = _time.LocalTimeZone;
        var today = LocalToday;
        var start = ToLocalStartOfDay(today, tz).AddHours(9);
        var due = ToLocalStartOfDay(today.AddDays(3), tz).AddHours(18);
        _bots.UpdateWorkItem(_selectedBotId, _selectedWorkItemId, status: BotWorkItemStatus.Working, startAt: start, updateStartAt: true, dueAt: due, updateDueAt: true);
    }

    [RelayCommand]
    private void OpenSelectedChat()
    {
        if (_selectedBotId is null) return;
        var bot = _bots.Bots.FirstOrDefault(b => b.Id == _selectedBotId);
        if (bot is null) return;

        string? chatId = null;
        if (_selectedWorkItemId is not null)
        {
            chatId = bot.Items.FirstOrDefault(i => i.Id == _selectedWorkItemId)?.ChatId;
        }
        else if (_selectedScheduleId is not null)
        {
            var sch = bot.Schedules.FirstOrDefault(s => s.Id == _selectedScheduleId);
            chatId = sch is not null ? BotScheduler.ResolveTargetChatId(bot, sch) : null;
        }

        chatId ??= bot.HomeChatId ?? bot.Chats.FirstOrDefault()?.Id;
        if (!string.IsNullOrWhiteSpace(chatId))
        {
            _bots.OpenChat(bot.Id, chatId);
        }
        else
        {
            _bots.SelectBot(bot.Id);
        }
    }

    [RelayCommand]
    private void MarkSelectedDone()
    {
        if (_selectedBotId is null || _selectedWorkItemId is null) return;
        _bots.SetWorkItemStatus(_selectedBotId, _selectedWorkItemId, BotWorkItemStatus.Done);
    }

    [RelayCommand]
    private void ReopenSelected()
    {
        if (_selectedBotId is null || _selectedWorkItemId is null) return;
        _bots.SetWorkItemStatus(_selectedBotId, _selectedWorkItemId, BotWorkItemStatus.Working);
    }

    [RelayCommand]
    private void ExtendSelectedTwoDays()
    {
        if (_selectedBotId is null || _selectedWorkItemId is null) return;
        var item = FindSelectedWorkItem();
        if (item?.DueAt is not { } due) return;

        var nextDue = due.AddDays(2);
        _bots.UpdateWorkItem(_selectedBotId, item.Id, dueAt: nextDue, updateDueAt: true);
        SyncLinkedScheduleEndsAt(_selectedBotId, item.Id, due, nextDue);
    }

    [RelayCommand]
    private async Task RunLinkedScheduleNowAsync()
    {
        if (_selectedBotId is null || _selectedScheduleId is null) return;
        await _scheduler.RunNowAsync(_selectedBotId, _selectedScheduleId).ConfigureAwait(true);
    }

    [RelayCommand]
    private void AttachDefaultFollowUp()
    {
        if (_selectedBotId is null || _selectedWorkItemId is null) return;
        var bot = _bots.Bots.FirstOrDefault(b => b.Id == _selectedBotId);
        var item = bot?.Items.FirstOrDefault(i => i.Id == _selectedWorkItemId);
        if (bot is null || item is null) return;

        var now = _time.GetUtcNow();
        try
        {
            _scheduler.Create(
                bot.Id,
                $"Follow up on work item #{item.Number} \"{item.Title}\": check latest progress, update status/progress, and report blockers.",
                "0 10 * * *",
                runAt: null,
                title: $"Follow up: {item.Title}",
                chatId: item.ChatId ?? bot.HomeChatId,
                createdBy: "user",
                workItemId: item.Id,
                startsAt: item.StartAt,
                endsAt: item.DueAt is { } d && d > now ? d : null,
                stopWhenWorkItemClosed: true);
        }
        catch (ArgumentException)
        {
        }
    }

    [RelayCommand]
    private void DeleteSelectedTask()
    {
        if (_selectedBotId is null || _selectedWorkItemId is null) return;
        var botId = _selectedBotId;
        var itemId = _selectedWorkItemId;
        _selectedWorkItemId = null;
        _selectedScheduleId = null;
        _bots.DeleteWorkItem(botId, itemId);
    }

    [RelayCommand]
    private void DeleteSelectedSchedule()
    {
        if (_selectedBotId is null || _selectedScheduleId is null) return;
        var botId = _selectedBotId;
        var schId = _selectedScheduleId;
        _selectedScheduleId = null;
        _scheduler.Delete(botId, schId);
    }

    [RelayCommand]
    private void ExportIcs()
    {
        var scope = string.IsNullOrWhiteSpace(SelectedScopeBotId) ? null : SelectedScopeBotId;
        var content = BotCalendarIcsExporter.Export(_bots.Bots, scope, _time.LocalTimeZone, _time.GetUtcNow());
        var folder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var downloads = Path.Combine(folder, "Downloads");
        var targetDir = Directory.Exists(downloads) ? downloads : folder;
        var path = Path.Combine(targetDir, "octopus-bot-calendar.ics");
        try
        {
            File.WriteAllText(path, content, Encoding.UTF8);
            ExportNotice = AppLangResources.Format(AppLangResourceKind.BotCalendarExportIcsDone, path);
            HasExportNotice = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ExportNotice = ex.Message;
            HasExportNotice = true;
        }
    }

    public void SelectTask(string botId, string workItemId)
    {
        _selectedBotId = botId;
        _selectedWorkItemId = workItemId;
        var bot = _bots.Bots.FirstOrDefault(b => b.Id == botId);
        _selectedScheduleId = bot?.Schedules.FirstOrDefault(s => !s.IsBuiltIn && string.Equals(s.WorkItemId, workItemId, StringComparison.Ordinal))?.Id;
        RefreshInspector();
    }

    public void SelectSchedule(string botId, string scheduleId, string? linkedWorkItemId = null)
    {
        if (!string.IsNullOrWhiteSpace(linkedWorkItemId))
        {
            SelectTask(botId, linkedWorkItemId);
            return;
        }
        _selectedBotId = botId;
        _selectedWorkItemId = null;
        _selectedScheduleId = scheduleId;
        RefreshInspector();
    }

    // =========================================================================
    // Bidirectional Block Event Handlers (invoked from BotCalendarView.axaml.cs)
    // =========================================================================

    public void ApplyGanttTasksChanged(GanttTasksChangedEventArgs e)
    {
        if (_applyingBlockMutation || e.Tasks.Count == 0) return;
        var tz = _time.LocalTimeZone;

        _applyingBlockMutation = true;
        try
        {
            if (e.Change is { Id: { Length: > 0 } changedId } change
                && change.Kind is GanttChangeKind.Move or GanttChangeKind.Resize
                && _ganttTaskIndex.TryGetValue(changedId, out var target))
            {
                PersistGanttDates(target.BotId, target.WorkItemId, change.Start, change.End, tz);
                SelectTask(target.BotId, target.WorkItemId);
            }
            else
            {
                // Undo / Reset: reconcile every task in the reported snapshot.
                foreach (var gt in e.Tasks)
                {
                    if (_ganttTaskIndex.TryGetValue(gt.Id, out var pair))
                    {
                        PersistGanttDates(pair.BotId, pair.WorkItemId, gt.Start, gt.End, tz);
                    }
                }
            }
        }
        finally
        {
            _applyingBlockMutation = false;
        }

        // Refresh companion surfaces & inspector without pushing back into GanttTimeline (keeps its undo stack).
        Refresh(pushGantt: false);
    }

    public void OnWeekEventInvoked(WeekCalendarEvent ev)
    {
        if (ev.Tag is BotCalendarEntityRef entity)
        {
            SelectEntity(entity);
        }
    }

    public void OnWeekEventCreated(WeekCalendarEvent ev)
    {
        if (_applyingBlockMutation) return;
        var bot = ResolveBotByIdOrDefault(ev.CalendarId);
        if (bot is null) return;

        _applyingBlockMutation = true;
        try
        {
            if (ev.IsAllDay)
            {
                var startDay = DateOnly.FromDateTime(ev.Start.DateTime);
                var endExclusive = DateOnly.FromDateTime(ev.End.DateTime);
                var endInclusive = endExclusive > startDay ? endExclusive.AddDays(-1) : startDay;
                var tz = _time.LocalTimeZone;
                var created = _bots.AddWorkItem(
                    bot.Id,
                    string.IsNullOrWhiteSpace(ev.Title) ? AppLangResources.Get(AppLangResourceKind.BotCalendarNewSchedule) : ev.Title,
                    BotWorkItemStatus.Planned,
                    chatId: bot.HomeChatId,
                    meta: ev.Location,
                    startAt: ToLocalStartOfDay(startDay, tz).AddHours(9),
                    dueAt: ToLocalStartOfDay(endInclusive, tz).AddHours(18),
                    isAllDay: true);
                if (created is not null)
                {
                    ev.Tag = new BotCalendarEntityRef(bot.Id, created.Id, null);
                    SelectTask(bot.Id, created.Id);
                }
            }
            else
            {
                var title = string.IsNullOrWhiteSpace(ev.Title) ? AppLangResources.Get(AppLangResourceKind.BotCalendarNewSchedule) : ev.Title;
                var prompt = string.IsNullOrWhiteSpace(ev.Location) ? title : $"{title}\n{ev.Location}";
                try
                {
                    var sch = _scheduler.Create(
                        bot.Id,
                        prompt,
                        cron: null,
                        runAt: ev.Start,
                        title: title,
                        chatId: bot.HomeChatId,
                        createdBy: "user");
                    ev.Tag = new BotCalendarEntityRef(bot.Id, null, sch.Id);
                    SelectSchedule(bot.Id, sch.Id);
                }
                catch (ArgumentException)
                {
                    // If user dragged in the past, create a scheduled work item instead.
                    var created = _bots.AddWorkItem(
                        bot.Id,
                        title,
                        BotWorkItemStatus.Planned,
                        chatId: bot.HomeChatId,
                        meta: ev.Location,
                        startAt: ev.Start,
                        dueAt: ev.End > ev.Start ? ev.End : ev.Start.AddHours(1));
                    if (created is not null)
                    {
                        ev.Tag = new BotCalendarEntityRef(bot.Id, created.Id, null);
                        SelectTask(bot.Id, created.Id);
                    }
                }
            }
        }
        finally
        {
            _applyingBlockMutation = false;
        }
        Refresh(pushWeek: false);
    }

    public void OnWeekEventUpdated(WeekCalendarEvent ev)
    {
        if (_applyingBlockMutation || ev.Tag is not BotCalendarEntityRef entity) return;

        _applyingBlockMutation = true;
        try
        {
            if (entity.WorkItemId is { } wiId)
            {
                var tz = _time.LocalTimeZone;
                DateTimeOffset startAt;
                DateTimeOffset dueAt;
                if (ev.IsAllDay)
                {
                    var sDay = DateOnly.FromDateTime(ev.Start.DateTime);
                    var eExcl = DateOnly.FromDateTime(ev.End.DateTime);
                    var eIncl = eExcl > sDay ? eExcl.AddDays(-1) : sDay;
                    startAt = ToLocalStartOfDay(sDay, tz).AddHours(9);
                    dueAt = ToLocalStartOfDay(eIncl, tz).AddHours(18);
                }
                else
                {
                    startAt = ev.Start;
                    dueAt = ev.End > ev.Start ? ev.End : ev.Start.AddMinutes(30);
                }
                var existing = _bots.Bots.FirstOrDefault(b => b.Id == entity.BotId)?.Items.FirstOrDefault(i => i.Id == wiId);
                var oldDue = existing?.DueAt;
                _bots.UpdateWorkItem(
                    entity.BotId,
                    wiId,
                    title: StripNumberPrefix(ev.Title),
                    startAt: startAt,
                    updateStartAt: true,
                    dueAt: dueAt,
                    updateDueAt: true,
                    isAllDay: ev.IsAllDay);
                if (oldDue is { } prev)
                {
                    SyncLinkedScheduleEndsAt(entity.BotId, wiId, prev, dueAt);
                }
            }
            else if (entity.ScheduleId is { } schId && !entity.IsRecurringOccurrence)
            {
                try
                {
                    _scheduler.Update(entity.BotId, schId, title: ev.Title, runAt: ev.Start);
                }
                catch (ArgumentException)
                {
                }
            }
        }
        finally
        {
            _applyingBlockMutation = false;
        }
        Refresh(pushWeek: false);
    }

    public void OnWeekEventDeleted(WeekCalendarEvent ev)
    {
        if (_applyingBlockMutation || ev.Tag is not BotCalendarEntityRef entity) return;
        _applyingBlockMutation = true;
        try
        {
            if (entity.WorkItemId is { } wiId)
            {
                _bots.DeleteWorkItem(entity.BotId, wiId);
            }
            else if (entity.ScheduleId is { } schId && !entity.IsRecurringOccurrence)
            {
                _scheduler.Delete(entity.BotId, schId);
            }
        }
        finally
        {
            _applyingBlockMutation = false;
        }
        Refresh(pushWeek: false);
    }

    public void OnMonthEventInvoked(MonthCalendarEvent ev)
    {
        if (ev.Tag is BotCalendarEntityRef entity)
        {
            SelectEntity(entity);
        }
    }

    public void OnMonthEventCreated(MonthCalendarEvent ev)
    {
        if (_applyingBlockMutation) return;
        var bot = ResolveBotByIdOrDefault(ev.CalendarId);
        if (bot is null) return;

        var tz = _time.LocalTimeZone;
        var startAt = ToLocalDateTime(ev.StartDate, ev.StartTime ?? new TimeOnly(9, 0), tz);
        var endDate = ev.EndDate ?? ev.StartDate;
        var dueAt = ToLocalDateTime(endDate, ev.EndTime ?? (ev.StartTime is { } st ? st.AddHours(1) : new TimeOnly(18, 0)), tz);

        _applyingBlockMutation = true;
        try
        {
            var created = _bots.AddWorkItem(
                bot.Id,
                string.IsNullOrWhiteSpace(ev.Title) ? AppLangResources.Get(AppLangResourceKind.BotCalendarNewSchedule) : ev.Title,
                BotWorkItemStatus.Planned,
                chatId: bot.HomeChatId,
                meta: ev.Notes ?? ev.Location,
                startAt: startAt,
                dueAt: dueAt,
                isAllDay: ev.IsAllDay);
            if (created is not null)
            {
                ev.Tag = new BotCalendarEntityRef(bot.Id, created.Id, null);
                SelectTask(bot.Id, created.Id);
            }
        }
        finally
        {
            _applyingBlockMutation = false;
        }
        Refresh(pushMonth: false);
    }

    public void OnMonthEventChanged(MonthCalendarEvent ev)
    {
        if (_applyingBlockMutation || ev.Tag is not BotCalendarEntityRef entity) return;
        var tz = _time.LocalTimeZone;
        var startAt = ToLocalDateTime(ev.StartDate, ev.StartTime ?? new TimeOnly(9, 0), tz);
        var endDate = ev.EndDate ?? ev.StartDate;
        var dueAt = ToLocalDateTime(endDate, ev.EndTime ?? (ev.StartTime is { } st ? st.AddHours(1) : new TimeOnly(18, 0)), tz);

        _applyingBlockMutation = true;
        try
        {
            if (entity.WorkItemId is { } wiId)
            {
                var existing = _bots.Bots.FirstOrDefault(b => b.Id == entity.BotId)?.Items.FirstOrDefault(i => i.Id == wiId);
                var oldDue = existing?.DueAt;
                _bots.UpdateWorkItem(
                    entity.BotId,
                    wiId,
                    title: StripNumberPrefix(ev.Title),
                    startAt: startAt,
                    updateStartAt: true,
                    dueAt: dueAt,
                    updateDueAt: true,
                    isAllDay: ev.IsAllDay);
                if (oldDue is { } prev)
                {
                    SyncLinkedScheduleEndsAt(entity.BotId, wiId, prev, dueAt);
                }
            }
            else if (entity.ScheduleId is { } schId && !entity.IsRecurringOccurrence)
            {
                try
                {
                    _scheduler.Update(entity.BotId, schId, title: ev.Title, runAt: startAt);
                }
                catch (ArgumentException)
                {
                }
            }
        }
        finally
        {
            _applyingBlockMutation = false;
        }
        Refresh(pushMonth: false);
    }

    public void OnMonthEventDeleted(MonthCalendarEvent ev)
    {
        if (_applyingBlockMutation || ev.Tag is not BotCalendarEntityRef entity) return;
        _applyingBlockMutation = true;
        try
        {
            if (entity.WorkItemId is { } wiId)
            {
                _bots.DeleteWorkItem(entity.BotId, wiId);
            }
            else if (entity.ScheduleId is { } schId && !entity.IsRecurringOccurrence)
            {
                _scheduler.Delete(entity.BotId, schId);
            }
        }
        finally
        {
            _applyingBlockMutation = false;
        }
        Refresh(pushMonth: false);
    }

    public void OnBoardTaskOpened(AgentTaskItem item)
    {
        if (item.Id is { Length: > 0 } id && _boardTaskIndex.TryGetValue(id, out var pair))
        {
            SelectTask(pair.BotId, pair.WorkItemId);
        }
    }

    public void OnRoutineEnabledChanged(AgentRoutine routine)
    {
        if (_applyingBlockMutation) return;
        if (routine.Id is { Length: > 0 } id && _routineIndex.TryGetValue(id, out var pair))
        {
            _applyingBlockMutation = true;
            try
            {
                _scheduler.SetEnabled(pair.BotId, pair.ScheduleId, routine.IsEnabled);
            }
            finally
            {
                _applyingBlockMutation = false;
            }
            Refresh();
        }
    }

    public async Task<AgentRoutineRun> RunRoutineNowAsync(AgentRoutine routine, CancellationToken cancellationToken)
    {
        var started = _time.GetUtcNow();
        if (routine.Id is not { Length: > 0 } id || !_routineIndex.TryGetValue(id, out var pair))
        {
            return new AgentRoutineRun(started, AgentRoutineOutcome.Failed, TimeSpan.Zero, "Unknown schedule.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var ok = await _scheduler.RunNowAsync(pair.BotId, pair.ScheduleId).ConfigureAwait(true);
        var elapsed = _time.GetUtcNow() - started;
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;

        var bot = _bots.Bots.FirstOrDefault(b => b.Id == pair.BotId);
        var sch = bot?.Schedules.FirstOrDefault(s => s.Id == pair.ScheduleId);
        var latest = sch?.RecentRuns.LastOrDefault();
        var summary = !string.IsNullOrWhiteSpace(latest?.Summary)
            ? latest.Summary!
            : !string.IsNullOrWhiteSpace(latest?.Error)
                ? latest.Error!
                : (ok
                    ? (IsZh ? "已投递至 Bot 对话开始执行" : "Delivered to bot chat")
                    : (IsZh ? "投递失败，请检查 Bot 会话状态" : "Delivery failed"));
        return new AgentRoutineRun(
            started,
            ok ? AgentRoutineOutcome.Succeeded : AgentRoutineOutcome.Failed,
            elapsed,
            summary);
    }

    // =========================================================================
    // Projection & Refresh Pipeline
    // =========================================================================

    public void Refresh() => Refresh(pushGantt: true, pushWeek: true, pushMonth: true);

    private void Refresh(bool pushGantt = true, bool pushWeek = true, bool pushMonth = true)
    {
        if (_disposed) return;

        var now = _time.GetUtcNow();
        var tz = _time.LocalTimeZone;
        var today = LocalToday;
        GanttToday = today;

        RefreshScopeOptions();

        var scopeBotId = string.IsNullOrWhiteSpace(SelectedScopeBotId) ? null : SelectedScopeBotId;
        var scopedBot = scopeBotId is not null ? _bots.Bots.FirstOrDefault(b => b.Id == scopeBotId) : null;
        GanttTitle = scopedBot is not null
            ? scopedBot.Name
            : AppLangResources.Get(AppLangResourceKind.BotCalendarTitle);
        MonthWorkspaceName = GanttTitle;

        // Wide window covering +/- 60 days around active month/week so Gantt, Week, and Month stay rich and responsive.
        var anchor = ViewMode == BotCalendarViewMode.Month ? MonthDate : WeekDate;
        var windowStart = ToLocalStartOfDay(anchor.AddDays(-45), tz);
        var windowEnd = ToLocalStartOfDay(anchor.AddDays(60), tz).AddTicks(-1);

        var snapshot = BotCalendarProjector.Project(
            _bots.Bots,
            new BotCalendarQuery(
                windowStart,
                windowEnd,
                tz,
                ScopeBotId: scopeBotId,
                IncludeCompleted: ShowCompleted,
                IncludeBuiltIn: ShowBuiltIn),
            now);

        HasScheduledTasks = snapshot.ScheduledTasks.Count > 0;
        HasUnscheduledTasks = snapshot.UnscheduledTasks.Count > 0;
        SummaryTodayCount = snapshot.TotalActiveToday;
        SummaryOverdueCount = snapshot.TotalOverdue;
        SummaryNeedsYouCount = snapshot.TotalNeedsYou;

        var urgentTotal = snapshot.TotalNeedsYou + snapshot.TotalOverdue;
        TasksUrgentBadge = urgentTotal > 0 ? urgentTotal.ToString(CultureInfo.InvariantCulture) : null;

        if (pushGantt)
        {
            BuildGanttData(snapshot, tz);
            GanttDataUpdated?.Invoke(this, EventArgs.Empty);
        }
        if (pushWeek)
        {
            BuildWeekData(snapshot, tz);
            WeekDataUpdated?.Invoke(this, EventArgs.Empty);
        }
        if (pushMonth)
        {
            BuildMonthData(snapshot, tz);
            MonthDataUpdated?.Invoke(this, EventArgs.Empty);
        }

        BuildTasksBoard(scopeBotId, now, tz);
        BuildRoutines(scopeBotId);
        RefreshOverviewLists(snapshot, now, tz);
        RefreshInspector();
    }

    private void BuildGanttData(BotCalendarSnapshot snapshot, TimeZoneInfo tz)
    {
        _ganttTaskIndex.Clear();
        var groups = new List<GanttGroup>();
        var tasks = new List<GanttTask>();

        var grouped = snapshot.ScheduledTasks.GroupBy(t => t.BotId, StringComparer.Ordinal).ToList();
        foreach (var group in grouped)
        {
            var first = group.First();
            groups.Add(new GanttGroup(first.BotId, first.BotName));
            var botInitial = string.IsNullOrWhiteSpace(first.BotName) ? "B" : first.BotName[..1].ToUpperInvariant();
            var person = new ProjectPerson(first.BotId, first.BotName)
            {
                Initials = botInitial,
            };

            var visibleIdsInBot = group.Select(b => b.Item.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var bar in group)
            {
                var key = MakeCompositeKey(bar.BotId, bar.Item.Id);
                _ganttTaskIndex[key] = (bar.BotId, bar.Item.Id);

                var startDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(bar.EffectiveStart, tz).DateTime);
                var endDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(bar.EffectiveEnd, tz).DateTime);
                if (endDay < startDay) endDay = startDay;

                var isMilestone = bar.HasExplicitDue && !bar.HasExplicitStart;
                var prefix = bar.IsOverdue
                    ? "! "
                    : bar.Item.Status == BotWorkItemStatus.NeedsYou
                        ? "⚠ "
                        : "";
                var progress = bar.Item.Progress is { } p
                    ? Math.Clamp(p / 100.0, 0.0, 1.0)
                    : (bar.Item.Status == BotWorkItemStatus.Done ? 1.0 : 0.0);

                var deps = bar.Item.DependsOn
                    .Where(visibleIdsInBot.Contains)
                    .Select(depId => MakeCompositeKey(bar.BotId, depId))
                    .ToArray();

                tasks.Add(new GanttTask
                {
                    Id = key,
                    Name = $"{prefix}#{bar.Item.Number} {bar.Item.Title}",
                    GroupId = bar.BotId,
                    Start = isMilestone ? endDay : startDay,
                    End = endDay,
                    Progress = progress,
                    Assignee = person,
                    DependsOn = deps,
                    IsMilestone = isMilestone,
                });
            }
        }

        GanttGroups = groups;
        GanttTasks = tasks;
        IsGanttEmpty = tasks.Count == 0;
    }

    private void BuildWeekData(BotCalendarSnapshot snapshot, TimeZoneInfo tz)
    {
        var bots = GetScopedBots();
        var calendars = new List<WeekCalendarSource>(bots.Count);
        foreach (var bot in bots)
        {
            calendars.Add(new WeekCalendarSource
            {
                Id = bot.Id,
                Name = bot.Name,
                Color = WeekCalendarColor.Custom,
                CustomColor = ParseColor(bot.Color),
                IsVisible = true,
            });
        }

        var events = new List<WeekCalendarEvent>();

        // 1. Scheduled work items -> All-day spanning bars (or timed block when single-day non-all-day).
        foreach (var bar in snapshot.ScheduledTasks)
        {
            var startLocal = TimeZoneInfo.ConvertTime(bar.EffectiveStart, tz);
            var endLocal = TimeZoneInfo.ConvertTime(bar.EffectiveEnd, tz);
            var isSpan = bar.Item.IsAllDay || DateOnly.FromDateTime(endLocal.DateTime) > DateOnly.FromDateTime(startLocal.DateTime);

            DateTimeOffset evStart;
            DateTimeOffset evEnd;
            if (isSpan)
            {
                var sDay = DateOnly.FromDateTime(startLocal.DateTime);
                var eDay = DateOnly.FromDateTime(endLocal.DateTime);
                evStart = ToLocalStartOfDay(sDay, tz);
                evEnd = ToLocalStartOfDay(eDay.AddDays(1), tz); // Exclusive end midnight for WeekCalendar all-day bars.
            }
            else
            {
                evStart = bar.EffectiveStart;
                evEnd = bar.EffectiveEnd > bar.EffectiveStart.AddMinutes(15)
                    ? bar.EffectiveEnd
                    : bar.EffectiveStart.AddMinutes(45);
            }

            events.Add(new WeekCalendarEvent
            {
                Id = $"wi:{bar.BotId}:{bar.Item.Id}",
                Title = $"#{bar.Item.Number} {bar.Item.Title}",
                Start = evStart,
                End = evEnd,
                CalendarId = bar.BotId,
                IsAllDay = isSpan,
                Location = bar.Item.Meta,
                Tag = new BotCalendarEntityRef(bar.BotId, bar.Item.Id, null),
            });

            // Linked follow-up checkpoints (folded if high-frequency > 3/day).
            AddCheckpointsAsWeekEvents(bar.Checkpoints, tz, events, $"#{bar.Item.Number}");
        }

        // 2. Standalone checkpoints.
        AddCheckpointsAsWeekEvents(snapshot.StandaloneCheckpoints, tz, events, linkedPrefix: null);

        WeekCalendars = calendars;
        WeekEvents = events;
    }

    private static void AddCheckpointsAsWeekEvents(
        IReadOnlyList<BotCalendarCheckpoint> checkpoints,
        TimeZoneInfo tz,
        List<WeekCalendarEvent> target,
        string? linkedPrefix)
    {
        var grouped = checkpoints.GroupBy(cp => (
            cp.BotId,
            cp.ScheduleId,
            Day: DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(cp.At, tz).DateTime)));

        foreach (var g in grouped)
        {
            var list = g.ToList();
            if (list.Count > HighFrequencyFoldThreshold)
            {
                var first = list[0];
                target.Add(new WeekCalendarEvent
                {
                    Id = $"cp-fold:{first.BotId}:{first.ScheduleId}:{g.Key:yyyyMMdd}",
                    Title = $"{first.Title} (×{list.Count})",
                    Start = first.At,
                    End = first.At.AddMinutes(30),
                    CalendarId = first.BotId,
                    IsAllDay = false,
                    Location = linkedPrefix,
                    Tag = new BotCalendarEntityRef(first.BotId, first.WorkItemId, first.ScheduleId, IsRecurringOccurrence: true),
                });
                continue;
            }

            foreach (var cp in list)
            {
                var loc = !string.IsNullOrWhiteSpace(cp.Summary)
                    ? cp.Summary
                    : linkedPrefix;
                target.Add(new WeekCalendarEvent
                {
                    Id = $"cp:{cp.BotId}:{cp.ScheduleId}:{cp.At.ToUnixTimeSeconds()}",
                    Title = cp.Title,
                    Start = cp.At,
                    End = cp.At.AddMinutes(30),
                    CalendarId = cp.BotId,
                    IsAllDay = false,
                    Location = loc,
                    Tag = new BotCalendarEntityRef(cp.BotId, cp.WorkItemId, cp.ScheduleId, IsRecurringOccurrence: true),
                });
            }
        }
    }

    private void BuildMonthData(BotCalendarSnapshot snapshot, TimeZoneInfo tz)
    {
        var bots = GetScopedBots();
        var calendars = new List<MonthCalendarSource>(bots.Count);
        foreach (var bot in bots)
        {
            calendars.Add(new MonthCalendarSource
            {
                Id = bot.Id,
                Name = bot.Name,
                Tone = MonthCalendarTone.Custom,
                CustomColor = ParseColor(bot.Color),
                IsShown = true,
            });
        }

        var events = new List<MonthCalendarEvent>();
        foreach (var bar in snapshot.ScheduledTasks)
        {
            var startLocal = TimeZoneInfo.ConvertTime(bar.EffectiveStart, tz);
            var endLocal = TimeZoneInfo.ConvertTime(bar.EffectiveEnd, tz);
            var sDay = DateOnly.FromDateTime(startLocal.DateTime);
            var eDay = DateOnly.FromDateTime(endLocal.DateTime);
            var isAllDay = bar.Item.IsAllDay || eDay > sDay;

            events.Add(new MonthCalendarEvent
            {
                Id = $"mwi:{bar.BotId}:{bar.Item.Id}",
                Title = $"#{bar.Item.Number} {bar.Item.Title}",
                CalendarId = bar.BotId,
                StartDate = sDay,
                EndDate = eDay > sDay ? eDay : null,
                StartTime = isAllDay ? null : TimeOnly.FromDateTime(startLocal.DateTime),
                EndTime = isAllDay ? null : TimeOnly.FromDateTime(endLocal.DateTime),
                Notes = bar.Item.Question ?? bar.Item.Meta,
                Tag = new BotCalendarEntityRef(bar.BotId, bar.Item.Id, null),
            });
        }

        var standaloneGrouped = snapshot.StandaloneCheckpoints.GroupBy(cp => (
            cp.BotId,
            cp.ScheduleId,
            Day: DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(cp.At, tz).DateTime)));

        foreach (var g in standaloneGrouped)
        {
            var list = g.ToList();
            if (list.Count > HighFrequencyFoldThreshold)
            {
                var first = list[0];
                var t = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(first.At, tz).DateTime);
                events.Add(new MonthCalendarEvent
                {
                    Id = $"mcp-fold:{first.BotId}:{first.ScheduleId}:{g.Key.Day:yyyyMMdd}",
                    Title = $"{first.Title} (×{list.Count})",
                    CalendarId = first.BotId,
                    StartDate = g.Key.Day,
                    StartTime = t,
                    EndTime = t.AddMinutes(30),
                    Tag = new BotCalendarEntityRef(first.BotId, first.WorkItemId, first.ScheduleId, IsRecurringOccurrence: true),
                });
                continue;
            }

            foreach (var cp in list)
            {
                var local = TimeZoneInfo.ConvertTime(cp.At, tz);
                var t = TimeOnly.FromDateTime(local.DateTime);
                events.Add(new MonthCalendarEvent
                {
                    Id = $"mcp:{cp.BotId}:{cp.ScheduleId}:{cp.At.ToUnixTimeSeconds()}",
                    Title = cp.Title,
                    CalendarId = cp.BotId,
                    StartDate = DateOnly.FromDateTime(local.DateTime),
                    StartTime = t,
                    EndTime = t.AddMinutes(30),
                    Notes = cp.Summary ?? cp.Error,
                    Tag = new BotCalendarEntityRef(cp.BotId, cp.WorkItemId, cp.ScheduleId, IsRecurringOccurrence: true),
                });
            }
        }

        MonthCalendars = calendars;
        MonthEvents = events;
    }

    private void BuildTasksBoard(string? scopeBotId, DateTimeOffset now, TimeZoneInfo tz)
    {
        _boardTaskIndex.Clear();
        BoardTasks.Clear();

        foreach (var bot in _bots.Bots)
        {
            if (scopeBotId is not null && !string.Equals(bot.Id, scopeBotId, StringComparison.Ordinal))
            {
                continue;
            }
            foreach (var item in bot.Items)
            {
                if (!ShowCompleted && item.IsClosed) continue;
                var overdue = BotCalendarProjector.IsOverdue(item, now);
                var status = item.Status switch
                {
                    BotWorkItemStatus.Planned => AgentTaskStatus.Queued,
                    BotWorkItemStatus.Working => overdue ? AgentTaskStatus.Failed : AgentTaskStatus.Running,
                    BotWorkItemStatus.NeedsYou => AgentTaskStatus.NeedsInput,
                    BotWorkItemStatus.Done or BotWorkItemStatus.Canceled => AgentTaskStatus.Done,
                    _ => AgentTaskStatus.Queued,
                };

                var key = MakeCompositeKey(bot.Id, item.Id);
                _boardTaskIndex[key] = (bot.Id, item.Id);

                var note = BuildBoardNote(item, overdue, tz);
                BoardTasks.Add(new AgentTaskItem
                {
                    Id = key,
                    Title = $"#{item.Number} {item.Title}",
                    Agent = bot.Name,
                    Status = status,
                    Progress = item.Progress is { } p ? Math.Clamp(p / 100.0, 0.0, 1.0) : (item.Status == BotWorkItemStatus.Done ? 1.0 : 0.0),
                    Note = note,
                    Updated = item.UpdatedAt,
                });
            }
        }

        HasBoardTasks = BoardTasks.Count > 0;
    }

    private void BuildRoutines(string? scopeBotId)
    {
        _routineIndex.Clear();
        RoutineItems.Clear();

        var activeCount = 0;
        foreach (var bot in _bots.Bots)
        {
            if (scopeBotId is not null && !string.Equals(bot.Id, scopeBotId, StringComparison.Ordinal))
            {
                continue;
            }
            var itemsById = bot.Items.ToDictionary(i => i.Id, StringComparer.Ordinal);
            foreach (var sch in bot.Schedules)
            {
                if (!ShowBuiltIn && sch.IsBuiltIn) continue;
                if (!ShowCompleted && sch.IsCompleted) continue;

                var key = MakeCompositeKey(bot.Id, sch.Id);
                _routineIndex[key] = (bot.Id, sch.Id);

                var name = !string.IsNullOrWhiteSpace(sch.Title)
                    ? sch.Title!
                    : FirstLine(sch.Prompt);
                if (!string.IsNullOrWhiteSpace(sch.WorkItemId) && itemsById.TryGetValue(sch.WorkItemId, out var linkedItem))
                {
                    name = $"{name} · #{linkedItem.Number}";
                }

                var runs = sch.RecentRuns
                    .AsEnumerable()
                    .Reverse()
                    .Select(r => new AgentRoutineRun(
                        r.ExecutedAt != default ? r.ExecutedAt : r.ScheduledAt,
                        r.Status switch
                        {
                            BotScheduleRunStatus.Failed => AgentRoutineOutcome.Failed,
                            BotScheduleRunStatus.Missed => AgentRoutineOutcome.Skipped,
                            _ => AgentRoutineOutcome.Succeeded,
                        },
                        r.DurationMs is { } ms ? TimeSpan.FromMilliseconds(ms) : TimeSpan.Zero,
                        !string.IsNullOrWhiteSpace(r.Summary)
                            ? r.Summary!
                            : (!string.IsNullOrWhiteSpace(r.Error) ? r.Error! : r.Status)))
                    .ToList();

                var isEnabled = sch.Enabled && !sch.IsCompleted && !bot.IsPaused;
                if (isEnabled) activeCount++;

                RoutineItems.Add(new AgentRoutine
                {
                    Id = key,
                    Name = name,
                    Agent = bot.Name,
                    Schedule = sch.Cron,
                    Instructions = sch.Prompt,
                    IsEnabled = isEnabled,
                    Runs = runs,
                });
            }
        }

        HasRoutineItems = RoutineItems.Count > 0;
        RoutinesActiveBadge = activeCount > 0 ? activeCount.ToString(CultureInfo.InvariantCulture) : null;
    }

    private void RefreshOverviewLists(BotCalendarSnapshot snapshot, DateTimeOffset now, TimeZoneInfo tz)
    {
        UrgentOverviewItems.Clear();
        QuickPickTasks.Clear();

        foreach (var bar in snapshot.ScheduledTasks)
        {
            var initial = string.IsNullOrWhiteSpace(bar.BotName) ? "B" : bar.BotName[..1].ToUpperInvariant();
            var brush = ParseBrush(bar.BotColor);

            if (bar.IsOverdue || bar.Item.Status == BotWorkItemStatus.NeedsYou)
            {
                var badge = bar.IsOverdue
                    ? AppLangResources.Get(AppLangResourceKind.BotCalendarFilterOverdue)
                    : AppLangResources.Get(AppLangResourceKind.BotCalendarFilterNeedsYou);
                UrgentOverviewItems.Add(new BotCalendarUrgentItemVm(
                    bar.BotId,
                    bar.BotName,
                    initial,
                    brush,
                    bar.Item.Id,
                    bar.Item.Number,
                    bar.Item.Title,
                    bar.IsOverdue,
                    badge,
                    () => SelectTask(bar.BotId, bar.Item.Id)));
            }

            if (QuickPickTasks.Count < 16)
            {
                var s = TimeZoneInfo.ConvertTime(bar.EffectiveStart, tz).ToString("MM/dd", CultureInfo.InvariantCulture);
                var e = TimeZoneInfo.ConvertTime(bar.EffectiveEnd, tz).ToString("MM/dd", CultureInfo.InvariantCulture);
                QuickPickTasks.Add(new BotCalendarQuickPickVm(
                    bar.BotName,
                    initial,
                    brush,
                    bar.Item.Number,
                    bar.Item.Title,
                    s == e ? s : $"{s} → {e}",
                    bar.IsOverdue,
                    !bar.IsOverdue && bar.Item.Status == BotWorkItemStatus.NeedsYou,
                    bar.Item.Status == BotWorkItemStatus.Done,
                    () => SelectTask(bar.BotId, bar.Item.Id)));
            }
        }

        foreach (var un in snapshot.UnscheduledTasks.Where(u => u.Item.Status == BotWorkItemStatus.NeedsYou))
        {
            var initial = string.IsNullOrWhiteSpace(un.BotName) ? "B" : un.BotName[..1].ToUpperInvariant();
            UrgentOverviewItems.Add(new BotCalendarUrgentItemVm(
                un.BotId,
                un.BotName,
                initial,
                ParseBrush(un.BotColor),
                un.Item.Id,
                un.Item.Number,
                un.Item.Title,
                isOverdue: false,
                AppLangResources.Get(AppLangResourceKind.BotCalendarFilterNeedsYou),
                () => SelectTask(un.BotId, un.Item.Id)));
        }

        HasUrgentOverviewItems = UrgentOverviewItems.Count > 0;
        HasQuickPickTasks = QuickPickTasks.Count > 0;
    }

    private void RefreshInspector()
    {
        var wasHydrating = _hydrating;
        _hydrating = true;
        try
        {
            SelectedOptions.Clear();
            SelectedRunTimeline.Clear();
            SelectedDependencies.Clear();
            AvailableDependencies.Clear();

            var now = _time.GetUtcNow();
            var tz = _time.LocalTimeZone;

            if (_selectedBotId is not null && _selectedWorkItemId is not null)
            {
                var bot = _bots.Bots.FirstOrDefault(b => b.Id == _selectedBotId);
                var item = bot?.Items.FirstOrDefault(i => i.Id == _selectedWorkItemId);
                if (bot is not null && item is not null)
                {
                    HasSelectedTask = true;
                    HasSelectedStandaloneSchedule = false;
                    SelectedBotName = bot.Name;
                    SelectedBotInitial = string.IsNullOrWhiteSpace(bot.Name) ? "B" : bot.Name[..1].ToUpperInvariant();
                    SelectedBotBrush = ParseBrush(bot.Color);
                    SelectedNumberText = $"#{item.Number}";
                    SelectedTitle = item.Title;
                    SelectedIsOverdue = BotCalendarProjector.IsOverdue(item, now);
                    SelectedIsClosed = item.IsClosed;
                    SelectedIsUnscheduled = !item.HasScheduleDates;
                    SelectedStatusLabel = SelectedIsOverdue
                        ? AppLangResources.Get(AppLangResourceKind.BotCalendarFilterOverdue)
                        : item.Status switch
                        {
                            BotWorkItemStatus.Working => AppLangResources.Get(AppLangResourceKind.BotWorkItemStatusWorking),
                            BotWorkItemStatus.NeedsYou => AppLangResources.Get(AppLangResourceKind.BotWorkItemStatusNeedsYou),
                            BotWorkItemStatus.Done => AppLangResources.Get(AppLangResourceKind.BotWorkItemStatusDone),
                            BotWorkItemStatus.Canceled => AppLangResources.Get(AppLangResourceKind.BotWorkItemStatusCanceled),
                            _ => AppLangResources.Get(AppLangResourceKind.BotWorkItemStatusPlanned),
                        };
                    SelectedQuestion = item.Question;
                    HasSelectedQuestion = !string.IsNullOrWhiteSpace(item.Question);
                    SelectedMeta = item.Meta;
                    HasSelectedMeta = !string.IsNullOrWhiteSpace(item.Meta);

                    if (item.Status == BotWorkItemStatus.NeedsYou && item.Options.Count > 0)
                    {
                        foreach (var opt in item.Options)
                        {
                            var chosen = opt;
                            SelectedOptions.Add(new BotCalendarInspectorOptionVm(chosen, () => _bots.ResolveWorkItem(bot.Id, item.Id, chosen)));
                        }
                    }
                    ShowSelectedOptions = SelectedOptions.Count > 0;

                    SelectedStartDate = item.StartAt is { } s ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(s, tz).DateTime) : null;
                    SelectedDueDate = item.DueAt is { } d ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(d, tz).DateTime) : null;
                    CanExtendSelected = item.DueAt.HasValue && !item.IsClosed;
                    var pct = item.Progress ?? (item.Status == BotWorkItemStatus.Done ? 100 : 0);
                    SelectedProgress = pct;
                    SelectedProgressText = $"{pct}%";

                    // Dependencies
                    var itemsById = bot.Items.ToDictionary(i => i.Id, StringComparer.Ordinal);
                    var currentDepSet = item.DependsOn.ToHashSet(StringComparer.Ordinal);
                    foreach (var depId in item.DependsOn)
                    {
                        if (itemsById.TryGetValue(depId, out var depItem))
                        {
                            var idToRemove = depId;
                            SelectedDependencies.Add(new BotCalendarDependencyChipVm(depItem.Id, depItem.Number, depItem.Title, () =>
                            {
                                var next = item.DependsOn.Where(x => !string.Equals(x, idToRemove, StringComparison.Ordinal)).ToList();
                                _bots.UpdateWorkItem(bot.Id, item.Id, dependsOn: next, updateDependsOn: true);
                            }));
                        }
                    }
                    foreach (var candidate in bot.Items.Where(i => i.Id != item.Id && !currentDepSet.Contains(i.Id)).OrderBy(i => i.Number))
                    {
                        var idToAdd = candidate.Id;
                        AvailableDependencies.Add(new BotCalendarDependencyChoiceVm(candidate.Id, candidate.Number, candidate.Title, () =>
                        {
                            var next = new List<string>(item.DependsOn) { idToAdd };
                            _bots.UpdateWorkItem(bot.Id, item.Id, dependsOn: next, updateDependsOn: true);
                        }));
                    }
                    HasSelectedDependencies = SelectedDependencies.Count > 0;
                    HasAvailableDependencies = AvailableDependencies.Count > 0;

                    var linked = bot.Schedules.FirstOrDefault(s => !s.IsBuiltIn && string.Equals(s.WorkItemId, item.Id, StringComparison.Ordinal));
                    _selectedScheduleId = linked?.Id;
                    PopulateScheduleSection(bot, linked, now, tz);
                    return;
                }
            }

            if (_selectedBotId is not null && _selectedScheduleId is not null)
            {
                var bot = _bots.Bots.FirstOrDefault(b => b.Id == _selectedBotId);
                var sch = bot?.Schedules.FirstOrDefault(s => s.Id == _selectedScheduleId);
                if (bot is not null && sch is not null)
                {
                    HasSelectedTask = false;
                    HasSelectedStandaloneSchedule = true;
                    SelectedBotName = bot.Name;
                    SelectedBotInitial = string.IsNullOrWhiteSpace(bot.Name) ? "B" : bot.Name[..1].ToUpperInvariant();
                    SelectedBotBrush = ParseBrush(bot.Color);
                    SelectedTitle = !string.IsNullOrWhiteSpace(sch.Title) ? sch.Title! : FirstLine(sch.Prompt);
                    SelectedQuestion = sch.Prompt;
                    HasSelectedQuestion = !string.IsNullOrWhiteSpace(sch.Prompt);
                    PopulateScheduleSection(bot, sch, now, tz);
                    return;
                }
            }

            HasSelectedTask = false;
            HasSelectedStandaloneSchedule = false;
            HasLinkedSchedule = false;
            HasRunHistory = false;
        }
        finally
        {
            _hydrating = wasHydrating;
        }
    }

    private void PopulateScheduleSection(BotDefinition bot, BotSchedule? sch, DateTimeOffset now, TimeZoneInfo tz)
    {
        if (sch is null)
        {
            HasLinkedSchedule = false;
            HasRunHistory = false;
            return;
        }

        HasLinkedSchedule = true;
        LinkedScheduleTitle = !string.IsNullOrWhiteSpace(sch.Title) ? sch.Title! : sch.Prompt;
        LinkedScheduleRuleText = BotScheduleFormatter.Describe(sch, now);
        var startStr = sch.StartsAt is { } s ? TimeZoneInfo.ConvertTime(s, tz).ToString("MM/dd HH:mm", CultureInfo.InvariantCulture) : "—";
        var endStr = sch.EndsAt is { } e ? TimeZoneInfo.ConvertTime(e, tz).ToString("MM/dd HH:mm", CultureInfo.InvariantCulture) : "—";
        LinkedScheduleWindowText = $"{startStr} → {endStr}";
        LinkedSchedulePolicyText = AppLangResources.Get(sch.StopWhenWorkItemClosed
            ? AppLangResourceKind.BotCalendarInspectorStopOnClose
            : AppLangResourceKind.BotCalendarInspectorManualStop);
        LinkedScheduleEnabled = sch.Enabled;

        var idx = 0;
        foreach (var run in sch.RecentRuns.AsEnumerable().Reverse())
        {
            var at = run.ExecutedAt != default ? run.ExecutedAt : run.ScheduledAt;
            var tone = run.Status switch
            {
                BotScheduleRunStatus.Sent => TimelineTone.Success,
                BotScheduleRunStatus.Failed => TimelineTone.Danger,
                _ => TimelineTone.Neutral,
            };
            var statusWord = run.Status switch
            {
                BotScheduleRunStatus.Sent => IsZh ? "执行成功" : "Succeeded",
                BotScheduleRunStatus.Failed => IsZh ? "执行失败" : "Failed",
                BotScheduleRunStatus.Missed => IsZh ? "已跳过" : "Missed",
                _ => run.Status,
            };
            var detail = !string.IsNullOrWhiteSpace(run.Summary) ? run.Summary : run.Error;
            var meta = run.DurationMs is { } ms && ms > 0 ? $"{Math.Max(1, ms / 1000)}s" : null;
            SelectedRunTimeline.Add(new TimelineEvent($"run-{sch.Id}-{idx++}", at, bot.Name, statusWord)
            {
                Tone = tone,
                Meta = meta,
                Detail = detail,
            });
        }
        HasRunHistory = SelectedRunTimeline.Count > 0;
    }

    private void RefreshScopeOptions()
    {
        var previous = SelectedScopeBotId;
        var next = new List<SelectOption>
        {
            new(AppLangResources.Get(AppLangResourceKind.BotCalendarScopeAllBots), ""),
        };
        foreach (var bot in _bots.Bots)
        {
            next.Add(new SelectOption(bot.Name, bot.Id));
        }

        var unchanged = ScopeOptions.Count == next.Count
            && ScopeOptions.Zip(next, (a, b) => string.Equals(a.Label, b.Label, StringComparison.Ordinal) && Equals(a.Value, b.Value)).All(x => x);
        if (!unchanged)
        {
            _hydrating = true;
            ScopeOptions.Clear();
            foreach (var opt in next) ScopeOptions.Add(opt);
            SelectedScopeBotId = next.Any(o => string.Equals(o.Value?.ToString(), previous, StringComparison.Ordinal))
                ? previous
                : "";
            _hydrating = false;
        }
    }

    private void ApplyLocalizedLabels()
    {
        CalendarCulture = BotCalendarArcLabels.GetCulture();
        WeekLabels = BotCalendarArcLabels.CreateWeekLabels();
        MonthLabels = BotCalendarArcLabels.CreateMonthLabels();
        TasksLabels = BotCalendarArcLabels.CreateTasksLabels();
        RoutinesLabels = BotCalendarArcLabels.CreateRoutinesLabels();
    }

    private void PersistGanttDates(string botId, string workItemId, DateOnly startDay, DateOnly endDay, TimeZoneInfo tz)
    {
        var bot = _bots.Bots.FirstOrDefault(b => b.Id == botId);
        var item = bot?.Items.FirstOrDefault(i => i.Id == workItemId);
        if (item is null) return;

        var isMilestone = item.DueAt.HasValue && !item.StartAt.HasValue;
        var oldDue = item.DueAt;
        var nextStart = isMilestone ? (DateTimeOffset?)null : PreserveOrDefaultTime(startDay, item.StartAt, new TimeOnly(9, 0), tz);
        var nextDue = PreserveOrDefaultTime(endDay, item.DueAt, new TimeOnly(18, 0), tz);
        if (item.StartAt == nextStart && item.DueAt == nextDue) return;

        _bots.UpdateWorkItem(
            botId,
            workItemId,
            startAt: nextStart,
            updateStartAt: !isMilestone,
            dueAt: nextDue,
            updateDueAt: true);

        if (oldDue is { } prev)
        {
            SyncLinkedScheduleEndsAt(botId, workItemId, prev, nextDue);
        }
    }

    private void SyncLinkedScheduleEndsAt(string botId, string workItemId, DateTimeOffset oldDue, DateTimeOffset newDue)
    {
        var bot = _bots.Bots.FirstOrDefault(b => b.Id == botId);
        if (bot is null) return;
        var tz = _time.LocalTimeZone;
        var oldDueDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(oldDue, tz).DateTime);
        var delta = newDue - oldDue;
        if (delta == TimeSpan.Zero) return;

        foreach (var sch in bot.Schedules.Where(s => !s.IsBuiltIn && string.Equals(s.WorkItemId, workItemId, StringComparison.Ordinal)).ToList())
        {
            if (sch.EndsAt is not { } end) continue;
            var endDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(end, tz).DateTime);
            if (endDay != oldDueDay) continue;
            try
            {
                _scheduler.Update(botId, sch.Id, endsAt: end + delta, updateEndsAt: true);
            }
            catch (ArgumentException)
            {
            }
        }
    }

    private void SelectEntity(BotCalendarEntityRef entity)
    {
        if (!string.IsNullOrWhiteSpace(entity.WorkItemId))
        {
            SelectTask(entity.BotId, entity.WorkItemId);
        }
        else if (!string.IsNullOrWhiteSpace(entity.ScheduleId))
        {
            SelectSchedule(entity.BotId, entity.ScheduleId);
        }
    }

    private IReadOnlyList<BotDefinition> GetScopedBots()
    {
        if (string.IsNullOrWhiteSpace(SelectedScopeBotId)) return _bots.Bots;
        var match = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, SelectedScopeBotId, StringComparison.Ordinal));
        return match is not null ? [match] : _bots.Bots;
    }

    private BotDefinition? ResolveBotByIdOrDefault(string? botId) =>
        (!string.IsNullOrWhiteSpace(botId) ? _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal)) : null)
        ?? ResolveTargetBotForCreate();

    private BotDefinition? ResolveTargetBotForCreate()
    {
        if (!string.IsNullOrWhiteSpace(SelectedScopeBotId)
            && _bots.Bots.FirstOrDefault(b => b.Id == SelectedScopeBotId) is { } scoped)
        {
            return scoped;
        }
        return _bots.CurrentBot ?? _bots.Bots.FirstOrDefault();
    }

    private BotWorkItem? FindSelectedWorkItem() =>
        _selectedBotId is null || _selectedWorkItemId is null
            ? null
            : _bots.Bots.FirstOrDefault(b => b.Id == _selectedBotId)?.Items.FirstOrDefault(i => i.Id == _selectedWorkItemId);

    private void OnBotsChanged(object? sender, BotChangedEventArgs e) => UiContext.Run(() =>
    {
        if (_disposed || _applyingBlockMutation) return;
        if (e.Kind == BotChangeKind.Calendar && _bots.IsCalendarActive)
        {
            _hydrating = true;
            SelectedScopeBotId = _bots.CalendarScopeBotId ?? "";
            var scoped = string.IsNullOrWhiteSpace(SelectedScopeBotId)
                ? null
                : _bots.Bots.FirstOrDefault(b => b.Id == SelectedScopeBotId);
            BoardAgentFilter = scoped?.Name;
            _hydrating = false;
            Refresh();
            return;
        }
        if (e.Kind is BotChangeKind.Bots or BotChangeKind.Items or BotChangeKind.Schedules or BotChangeKind.Mode)
        {
            Refresh();
        }
    });

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e) => UiContext.Run(() =>
    {
        ApplyLocalizedLabels();
        Refresh();
    });

    private static string MakeCompositeKey(string botId, string entityId) => $"{botId}:{entityId}";

    private static string BuildBoardNote(BotWorkItem item, bool isOverdue, TimeZoneInfo tz)
    {
        if (item.Status == BotWorkItemStatus.NeedsYou && !string.IsNullOrWhiteSpace(item.Question))
        {
            return item.Question!;
        }
        if (item.HasScheduleDates)
        {
            var s = item.StartAt is { } start ? TimeZoneInfo.ConvertTime(start, tz).ToString("MM/dd", CultureInfo.InvariantCulture) : "—";
            var d = item.DueAt is { } due ? TimeZoneInfo.ConvertTime(due, tz).ToString("MM/dd", CultureInfo.InvariantCulture) : "—";
            var span = $"{s} → {d}";
            if (isOverdue)
            {
                return IsZh ? $"{span} · 已逾期" : $"{span} · Overdue";
            }
            return string.IsNullOrWhiteSpace(item.Meta) ? span : $"{span} · {item.Meta}";
        }
        if (!string.IsNullOrWhiteSpace(item.Meta)) return item.Meta!;
        return IsZh ? "未排期 · 点击设置日期" : "Unscheduled · open to set dates";
    }

    private static string StripNumberPrefix(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return "";
        var trimmed = title.Trim();
        if (trimmed.StartsWith('#'))
        {
            var space = trimmed.IndexOf(' ');
            if (space > 1 && int.TryParse(trimmed.AsSpan(1, space - 1), CultureInfo.InvariantCulture, out _))
            {
                return trimmed[(space + 1)..].Trim();
            }
        }
        return trimmed;
    }

    private static DateTimeOffset PreserveOrDefaultTime(DateOnly date, DateTimeOffset? existing, TimeOnly fallbackTime, TimeZoneInfo tz)
    {
        var time = existing is { } ex
            ? TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(ex, tz).DateTime)
            : fallbackTime;
        return ToLocalDateTime(date, time, tz);
    }

    private static DateTimeOffset ToLocalDateTime(DateOnly date, TimeOnly time, TimeZoneInfo tz)
    {
        var dt = date.ToDateTime(time);
        var unspecified = DateTime.SpecifyKind(dt, DateTimeKind.Unspecified);
        return new DateTimeOffset(unspecified, tz.GetUtcOffset(unspecified));
    }

    private static DateTimeOffset ToLocalStartOfDay(DateOnly date, TimeZoneInfo tz) =>
        ToLocalDateTime(date, TimeOnly.MinValue, tz);

    private static string FirstLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var line = text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? "";
        return line.Length > 80 ? line[..80] + "…" : line;
    }

    private static Color ParseColor(string? hex) =>
        !string.IsNullOrWhiteSpace(hex) && Color.TryParse(hex, out var color)
            ? color
            : Color.Parse("#5b5bd6");

    private static IBrush ParseBrush(string? hex) => new SolidColorBrush(ParseColor(hex));

    public void Dispose()
    {
        _disposed = true;
        _bots.Changed -= OnBotsChanged;
        ArcLanguage.Changed -= OnLanguageChanged;
    }
}
