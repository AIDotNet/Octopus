using System.Globalization;
using Octopus.Core.Bots;
using TKCode.Arc;
using TKCode.Arc.Localization;

namespace Octopus.App.Bots.Calendar;

/// <summary>
/// Builds localized <c>*Labels</c> instances and <see cref="CultureInfo"/> for TKCode.Arc calendar and AI blocks
/// (<see cref="WeekCalendar"/>, <see cref="MonthCalendar"/>, <see cref="AgentTasks"/>, <see cref="AgentRoutines"/>).
/// </summary>
internal static class BotCalendarArcLabels
{
    public static bool IsZh => ArcLanguage.Current.ToString().StartsWith("zh", StringComparison.OrdinalIgnoreCase);

    public static CultureInfo GetCulture() =>
        CultureInfo.GetCultureInfo(IsZh ? "zh-CN" : "en-US");

    public static WeekCalendarLabels CreateWeekLabels() => IsZh
        ? new WeekCalendarLabels
        {
            Today = "今天",
            WeekView = "周",
            WorkWeekView = "工作日",
            DayView = "日",
            ThreeDayView = "三天",
            AgendaView = "议程",
            ViewSwitch = "切换周视图",
            NewEvent = "新建提醒",
            Calendars = "Bot 日历",
            Sidebar = "日历导航",
            PreviousMonth = "上个月",
            NextMonth = "下个月",
            AllDay = "全天",
            ShowAllDayEvents = "展开全天任务",
            ShowFewerAllDayEvents = "收起全天任务",
            MoreEvents = n => $"另有 {n} 项",
            NothingPlanned = "暂无排期",
            TodayTag = "今天",
            AllDayTime = "全天",
            Untitled = "未命名排期",
            DraftTitle = "新建排期",
            TitlePlaceholder = "输入提醒或任务标题",
            TitleLabel = "标题",
            LocationLabel = "备注 / 关联",
            Save = "保存",
            Cancel = "取消",
            Done = "完成",
            Delete = "删除",
            CloseDetails = "关闭详情",
            CalendarChoice = "归属 Bot",
            DateLabel = "日期",
            StartLabel = "开始",
            EndLabel = "结束",
            Undo = "撤销",
            Dismiss = "关闭",
        }
        : new WeekCalendarLabels
        {
            Calendars = "Bots",
            NewEvent = "New reminder",
            CalendarChoice = "Bot",
        };

    public static MonthCalendarLabels CreateMonthLabels() => IsZh
        ? new MonthCalendarLabels
        {
            SidebarName = "Bot 日历导航",
            Search = "搜索 Bot 或任务",
            NoMatches = "无匹配排期",
            Calendar = "月历",
            Upcoming = "即将到来",
            Invitations = "待响应",
            NoInvitations = "暂无待响应事项",
            MyCalendars = "Bot 日历",
            TeamCalendars = "关联 Bot",
            Only = "仅看此项",
            All = "全部显示",
            CollapseSidebar = "收起侧栏",
            ExpandSidebar = "展开侧栏",
            StartWeeksOnMonday = "周一作为每周开始",
            ShowWeekends = "显示周末",
            KeyboardShortcuts = "快捷键",
            FilterEvents = "过滤本月排期…",
            Today = "今天",
            PreviousMonth = "上个月",
            NextMonth = "下个月",
            NewEvent = "新建排期",
            HideDay = "收起日面板",
            ShowDay = "展开日面板",
            DayPanel = "当日详情",
            CloseDay = "关闭日面板",
            TodayBadge = "今天",
            AllDay = "全天任务",
            Schedule = "定时跟进",
            FreeGap = "可用空档",
            BlockFocusTime = "安排排期",
            FocusTime = "新排期",
            NothingPlanned = "当日暂无排期",
            Notes = "说明",
            CalendarField = "归属 Bot",
            DeleteEvent = "删除排期",
            Title = "标题",
            AddTitle = "添加标题",
            AllDayCheckbox = "全天",
            Starts = "开始",
            Ends = "结束",
            Location = "备注",
            LocationPlaceholder = "补充关联说明",
            Cancel = "取消",
            SaveEvent = "保存排期",
            EndBeforeStart = "结束时间不能早于开始时间",
            Undo = "撤销",
            View = "查看",
            Dismiss = "关闭",
            More = "+{0} 更多",
        }
        : new MonthCalendarLabels
        {
            MyCalendars = "Bots",
            CalendarField = "Bot",
            FilterEvents = "Filter schedule…",
            NewEvent = "New schedule",
        };

    public static AgentTasksLabels CreateTasksLabels() => IsZh
        ? new AgentTasksLabels
        {
            Title = "Bot 任务看板",
            AllAgents = "全部 Bot",
            Filter = "按 Bot 筛选",
            EmptyColumn = "暂无任务",
            OpenHint = "点击在右侧检查器查看详情、快速排期或响应决策",
            Column = status => status switch
            {
                AgentTaskStatus.Queued => "待开始",
                AgentTaskStatus.Running => "进行中",
                AgentTaskStatus.NeedsInput or AgentTaskStatus.Failed => "待你决策",
                AgentTaskStatus.Done => "已完成",
                _ => "任务",
            },
            Status = status => status switch
            {
                AgentTaskStatus.Queued => "待开始",
                AgentTaskStatus.Running => "进行中",
                AgentTaskStatus.NeedsInput => "待决策",
                AgentTaskStatus.Failed => "已逾期",
                AgentTaskStatus.Done => "已完成",
                _ => "",
            },
            Summary = (running, waiting) => $"进行中 {running} · 待处理 {waiting}",
            Updated = FormatRelativeTimeZh,
        }
        : new AgentTasksLabels
        {
            Title = "Bot tasks",
            AllAgents = "All bots",
            Filter = "Filter by bot",
            EmptyColumn = "No tasks here",
            OpenHint = "Open in inspector to schedule or respond",
        };

    public static AgentRoutinesLabels CreateRoutinesLabels() => IsZh
        ? new AgentRoutinesLabels
        {
            Title = "周期例程与自动跟进",
            Summary = (active, total) => $"{active} / {total} 条调度运行中",
            Schedule = DescribeCronZh,
            Next = rel => $"下次 {rel}",
            Paused = "已暂停",
            Running = "正在运行…",
            Time = FormatRelativeTimeZh,
            Duration = FormatDurationZh,
            Outcome = outcome => outcome switch
            {
                AgentRoutineOutcome.Succeeded => "成功",
                AgentRoutineOutcome.Failed => "失败",
                AgentRoutineOutcome.Skipped => "跳过",
                _ => "",
            },
            History = (ok, total) => $"最近 {total} 次运行中成功 {ok} 次",
            Instructions = "Agent 指令",
            RecentRuns = "最近执行记录",
            NoRuns = "暂无执行记录",
            RunNow = "立即运行",
            ManualRun = "已手动触发并投递至 Bot 对话",
        }
        : new AgentRoutinesLabels
        {
            Title = "Routines & follow-ups",
            Summary = (active, total) => $"{active} of {total} active",
            RunNow = "Run now",
        };

    private static string DescribeCronZh(string? cron)
    {
        if (string.IsNullOrWhiteSpace(cron)) return "一次性提醒";
        return BotScheduleFormatter.Describe(
            new BotSchedule { Cron = cron, Enabled = true },
            DateTimeOffset.Now);
    }

    private static string FormatRelativeTimeZh(DateTimeOffset at, DateTimeOffset now)
    {
        var delta = at - now;
        var abs = delta.Duration();
        if (abs < TimeSpan.FromMinutes(1)) return "刚刚";
        var suffix = delta >= TimeSpan.Zero ? "后" : "前";
        if (abs < TimeSpan.FromHours(1)) return $"{(int)abs.TotalMinutes} 分钟{suffix}";
        if (abs < TimeSpan.FromDays(1)) return $"{(int)abs.TotalHours} 小时{suffix}";
        return $"{(int)abs.TotalDays} 天{suffix}";
    }

    private static string FormatDurationZh(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero) return "<1秒";
        if (duration < TimeSpan.FromMinutes(1)) return $"{Math.Max(1, (int)Math.Round(duration.TotalSeconds))}秒";
        return $"{(int)duration.TotalMinutes}分{duration.Seconds}秒";
    }
}
