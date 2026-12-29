using System.Globalization;
using AwA.Arc;
using Octopus.App.Localization;
using Octopus.Core.Bots;
using static Octopus.App.Bots.AwBotUiHelpers;

namespace Octopus.App.Bots;

// Common choices are edited as local wall time. Preserve arbitrary five-field expressions verbatim.
public sealed record AwBotTaskTiming(string Frequency, string LocalTime, string CustomCron)
{
    public const string Hourly = "hourly";
    public const string Custom = "custom";

    private static readonly int[] LookAroundHours = [1, 2, 4, 8, 12, 24];

    public static IReadOnlyList<SelectOption> LookAroundOptions() =>
        [.. LookAroundHours.Select(hours => new SelectOption(
            hours.ToString(CultureInfo.InvariantCulture), Format(AppLangResourceKind.BotStarterInterval, hours)))];

    public static string DescribeSchedule(BotSchedule schedule, int lookAroundHours)
    {
        if (schedule.Kind == BotScheduleKinds.LookAround) return Format(AppLangResourceKind.BotStarterInterval, lookAroundHours);
        if (!string.IsNullOrWhiteSpace(schedule.Cron)) return FromCron(schedule.Cron).Describe();
        return schedule.RunAt is { } runAt
            ? Format(AppLangResourceKind.BotScheduleOnce, runAt.LocalDateTime.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture))
            : L(AppLangResourceKind.SchedulesKindOnce);
    }

    public AwBotTaskTiming SelectFrequency(string frequency) =>
        this with { Frequency = frequency, CustomCron = frequency == Custom && CustomCron.Length == 0 ? Cron : CustomCron };

    public DateTimeOffset? NextRun(TimeProvider clock) =>
        CronExpression.TryParse(Cron, out var expression) ? expression?.Next(clock.GetUtcNow(), clock.LocalTimeZone) : null;

    public string? ValidationError(TimeProvider clock)
    {
        if (Frequency != Custom && Cron.Length == 0) return L(AppLangResourceKind.SchedulesErrTimeInvalid);
        return NextRun(clock) is null ? L(AppLangResourceKind.BotStarterInvalidCron) : null;
    }

    public string Cron => Frequency switch
    {
        Custom => CustomCron.Trim(),
        Hourly => "0 * * * *",
        _ when TimeOnly.TryParseExact(LocalTime.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            => FormattableString.Invariant($"{time.Minute} {time.Hour} * * {Frequency}"),
        _ => "",
    };

    public static AwBotTaskTiming FromCron(string cron)
    {
        if (cron == "0 * * * *") return new(Hourly, "09:00", "");
        if (CronExpression.TryParse(cron, out var expression)
            && expression?.Fields is [var minute, var hour, "*", "*", var day]
            && IsCommonDay(day)
            && int.TryParse(hour, CultureInfo.InvariantCulture, out var h)
            && int.TryParse(minute, CultureInfo.InvariantCulture, out var m))
        {
            return new(day, FormattableString.Invariant($"{h:00}:{m:00}"), "");
        }

        return new(Custom, "09:00", cron);
    }

    public string Describe() => Frequency switch
    {
        Hourly => Format(AppLangResourceKind.BotScheduleHourly, "00"),
        Custom => CustomCron,
        "*" => Format(AppLangResourceKind.BotScheduleDaily, LocalTime),
        "1-5" => Format(AppLangResourceKind.BotScheduleWeekdays, LocalTime),
        _ => Format(AppLangResourceKind.BotScheduleWeekly, DayName(Frequency[0] - '0'), LocalTime),
    };

    public static IReadOnlyList<SelectOption> Options()
    {
        var options = new List<SelectOption>
        {
            new("1-5", L(AppLangResourceKind.BotStarterWeekdays)),
            new("*", L(AppLangResourceKind.SchedulesKindDaily)),
            new(Hourly, Format(AppLangResourceKind.BotScheduleHourly, "00")),
        };
        for (var i = 1; i <= 7; i++)
        {
            var day = i % 7;
            options.Add(new(day.ToString(CultureInfo.InvariantCulture), Format(AppLangResourceKind.BotStarterWeekly, DayName(day))));
        }

        options.Add(new(Custom, L(AppLangResourceKind.SchedulesKindCron)));
        return options;
    }

    private static bool IsCommonDay(string day) => day is "*" or "1-5" || day is [>= '0' and <= '6'];

    private static string DayName(int day) =>
        CultureInfo.GetCultureInfo(AppLangResources.CurrentLanguage).DateTimeFormat.GetAbbreviatedDayName((DayOfWeek)day);
}
