using Avalonia.Controls;
using TKCode.Arc;

namespace Octopus.App.Bots.Calendar;

public sealed partial class BotCalendarView : UserControl
{
    private BotCalendarViewModel? _vm;

    public BotCalendarView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        DetachedFromVisualTree += (_, _) => DetachVm();
        AttachedToVisualTree += (_, _) => AttachVm(DataContext as BotCalendarViewModel);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        DetachVm();
        AttachVm(DataContext as BotCalendarViewModel);
    }

    private void AttachVm(BotCalendarViewModel? vm)
    {
        if (vm is null || ReferenceEquals(_vm, vm)) return;
        _vm = vm;
        _vm.GanttDataUpdated += OnGanttDataUpdated;
        _vm.WeekDataUpdated += OnWeekDataUpdated;
        _vm.MonthDataUpdated += OnMonthDataUpdated;
        RoutinesList.RunHandler = _vm.RunRoutineNowAsync;
        SyncGantt();
        SyncWeek();
        SyncMonth();
    }

    private void DetachVm()
    {
        if (_vm is null) return;
        _vm.GanttDataUpdated -= OnGanttDataUpdated;
        _vm.WeekDataUpdated -= OnWeekDataUpdated;
        _vm.MonthDataUpdated -= OnMonthDataUpdated;
        RoutinesList.RunHandler = null;
        _vm = null;
    }

    private void OnGanttDataUpdated(object? sender, EventArgs e) => SyncGantt();
    private void OnWeekDataUpdated(object? sender, EventArgs e) => SyncWeek();
    private void OnMonthDataUpdated(object? sender, EventArgs e) => SyncMonth();

    private void SyncGantt()
    {
        if (_vm is null) return;
        Gantt.Groups.Clear();
        Gantt.Groups.AddRange(_vm.GanttGroups);
        Gantt.Tasks.Clear();
        Gantt.Tasks.AddRange(_vm.GanttTasks);
    }

    private void SyncWeek()
    {
        if (_vm is null) return;
        WeekCal.Calendars.Clear();
        WeekCal.Calendars.AddRange(_vm.WeekCalendars);
        WeekCal.Events.Clear();
        WeekCal.Events.AddRange(_vm.WeekEvents);
    }

    private void SyncMonth()
    {
        if (_vm is null) return;
        MonthCal.Calendars.Clear();
        MonthCal.Calendars.AddRange(_vm.MonthCalendars);
        MonthCal.Events.Clear();
        MonthCal.Events.AddRange(_vm.MonthEvents);
    }

    private void OnGanttTasksChanged(object? sender, GanttTasksChangedEventArgs e) =>
        _vm?.ApplyGanttTasksChanged(e);

    private void OnWeekEventInvoked(object? sender, WeekCalendarEventEventArgs e) =>
        _vm?.OnWeekEventInvoked(e.Event);

    private void OnWeekEventCreated(object? sender, WeekCalendarEventEventArgs e) =>
        _vm?.OnWeekEventCreated(e.Event);

    private void OnWeekEventUpdated(object? sender, WeekCalendarEventUpdatedEventArgs e) =>
        _vm?.OnWeekEventUpdated(e.Event);

    private void OnWeekEventDeleted(object? sender, WeekCalendarEventEventArgs e) =>
        _vm?.OnWeekEventDeleted(e.Event);

    private void OnMonthEventInvoked(object? sender, MonthCalendarEventEventArgs e) =>
        _vm?.OnMonthEventInvoked(e.Event);

    private void OnMonthEventCreated(object? sender, MonthCalendarEventEventArgs e) =>
        _vm?.OnMonthEventCreated(e.Event);

    private void OnMonthEventChanged(object? sender, MonthCalendarEventChangedEventArgs e) =>
        _vm?.OnMonthEventChanged(e.Event);

    private void OnMonthEventDeleted(object? sender, MonthCalendarEventEventArgs e) =>
        _vm?.OnMonthEventDeleted(e.Event);

    private void OnBoardTaskOpened(object? sender, AgentTaskEventArgs e) =>
        _vm?.OnBoardTaskOpened(e.Task);

    private void OnRoutineEnabledChanged(object? sender, AgentRoutineEventArgs e) =>
        _vm?.OnRoutineEnabledChanged(e.Routine);
}
