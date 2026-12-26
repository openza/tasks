using System.Globalization;
using System.Text;

namespace Openza.Tasks.Core.Models;

public enum RepeatFrequency
{
    Daily,
    Weekly,
    Monthly,
    Yearly,
}

public enum RepeatMode
{
    /// <summary>The next date follows the pattern; finishing late skips missed dates.</summary>
    OnSchedule,
    /// <summary>The next date is counted from the day the task was finished.</summary>
    AfterCompletion,
}

/// <summary>
/// Openza's own repeat definition, stored in <see cref="TaskItem.RecurrenceRule"/> as a versioned
/// string. Values without the version prefix stay opaque provider or legacy text and never parse.
/// Rules work on calendar days only.
/// </summary>
public sealed record RepeatRule
{
    public const string Prefix = "openza-repeat/1;";
    public const int MaxInterval = 999;
    public const int MaxCount = 999;
    public const int LastWeekOfMonth = -1;

    private static readonly DayOfWeek[] MondayFirst =
    [
        DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday,
        DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday,
    ];

    private static readonly string[] DayCodes = ["SU", "MO", "TU", "WE", "TH", "FR", "SA"];
    private static readonly string[] DayNamesShort = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];
    private static readonly string[] DayNames = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];

    private RepeatRule() { }

    public RepeatFrequency Frequency { get; private init; }
    public int Interval { get; private init; } = 1;
    public RepeatMode Mode { get; private init; } = RepeatMode.OnSchedule;

    /// <summary>Weekly: the chosen weekdays, Monday first. Monthly by weekday: the single weekday.</summary>
    public IReadOnlyList<DayOfWeek> Weekdays { get; private init; } = [];

    /// <summary>Monthly or yearly: day of the month, 1 to 31. Short months use their last day.</summary>
    public int? MonthDay { get; private init; }

    /// <summary>Monthly by weekday: 1 to 4, or <see cref="LastWeekOfMonth"/>.</summary>
    public int? WeekOfMonth { get; private init; }

    /// <summary>Yearly: month, 1 to 12.</summary>
    public int? Month { get; private init; }

    /// <summary>No date after this day.</summary>
    public DateOnly? Until { get; private init; }

    /// <summary>Rounds left, including the current one. Null repeats without a count.</summary>
    public int? Count { get; private init; }

    public bool IsLastRound => Count == 1;

    public static RepeatRule Daily(int interval = 1) =>
        Validated(new RepeatRule { Frequency = RepeatFrequency.Daily, Interval = interval });

    public static RepeatRule Weekly(IEnumerable<DayOfWeek> weekdays, int interval = 1) =>
        Validated(new RepeatRule { Frequency = RepeatFrequency.Weekly, Interval = interval, Weekdays = Sort(weekdays) });

    public static RepeatRule EveryWeekday() =>
        Weekly([DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday]);

    public static RepeatRule MonthlyOnDay(int monthDay, int interval = 1) =>
        Validated(new RepeatRule { Frequency = RepeatFrequency.Monthly, Interval = interval, MonthDay = monthDay });

    public static RepeatRule MonthlyOnWeekday(int weekOfMonth, DayOfWeek weekday, int interval = 1) =>
        Validated(new RepeatRule
        {
            Frequency = RepeatFrequency.Monthly,
            Interval = interval,
            WeekOfMonth = weekOfMonth,
            Weekdays = [weekday],
        });

    public static RepeatRule Yearly(int month, int monthDay, int interval = 1) =>
        Validated(new RepeatRule { Frequency = RepeatFrequency.Yearly, Interval = interval, Month = month, MonthDay = monthDay });

    public static RepeatRule AfterCompletion(RepeatFrequency frequency, int interval = 1) =>
        Validated(new RepeatRule { Frequency = frequency, Interval = interval, Mode = RepeatMode.AfterCompletion });

    public RepeatRule WithUntil(DateOnly? until) => Validated(this with { Until = until, Count = until is null ? Count : null });

    public RepeatRule WithCount(int? count) => Validated(this with { Count = count, Until = count is null ? Until : null });

    /// <summary>The rule the next round carries: one fewer round left when counted.</summary>
    public RepeatRule ForNextRound() => Count is int count && count > 1 ? this with { Count = count - 1 } : this;

    public static bool IsOpenzaRule(string? value) =>
        value is not null && value.StartsWith(Prefix, StringComparison.Ordinal);

    public static bool TryParse(string? value, out RepeatRule rule)
    {
        rule = null!;
        if (!IsOpenzaRule(value)) return false;
        var parts = value![Prefix.Length..].Split(';');
        var seen = new HashSet<string>(StringComparer.Ordinal);
        RepeatFrequency? frequency = null;
        var interval = 1;
        var mode = RepeatMode.OnSchedule;
        IReadOnlyList<DayOfWeek> weekdays = [];
        int? monthDay = null, weekOfMonth = null, month = null, count = null;
        DateOnly? until = null;

        foreach (var part in parts)
        {
            var separator = part.IndexOf('=');
            if (separator <= 0 || separator == part.Length - 1) return false;
            var key = part[..separator];
            var text = part[(separator + 1)..];
            if (!seen.Add(key)) return false;
            switch (key)
            {
                case "FREQ":
                    frequency = text switch
                    {
                        "DAILY" => RepeatFrequency.Daily,
                        "WEEKLY" => RepeatFrequency.Weekly,
                        "MONTHLY" => RepeatFrequency.Monthly,
                        "YEARLY" => RepeatFrequency.Yearly,
                        _ => null,
                    };
                    if (frequency is null) return false;
                    break;
                case "INTERVAL":
                    if (!TryInt(text, out interval)) return false;
                    break;
                case "MODE":
                    if (text == "SCHEDULE") mode = RepeatMode.OnSchedule;
                    else if (text == "AFTER") mode = RepeatMode.AfterCompletion;
                    else return false;
                    break;
                case "BYDAY":
                    var days = new List<DayOfWeek>();
                    foreach (var code in text.Split(','))
                    {
                        var index = Array.IndexOf(DayCodes, code);
                        if (index < 0) return false;
                        days.Add((DayOfWeek)index);
                    }
                    if (days.Distinct().Count() != days.Count) return false;
                    weekdays = Sort(days);
                    break;
                case "BYMONTHDAY":
                    if (!TryInt(text, out var day)) return false;
                    monthDay = day;
                    break;
                case "BYSETPOS":
                    if (!TryInt(text, out var position, allowNegative: true)) return false;
                    weekOfMonth = position;
                    break;
                case "BYMONTH":
                    if (!TryInt(text, out var monthValue)) return false;
                    month = monthValue;
                    break;
                case "UNTIL":
                    if (!DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var untilValue)) return false;
                    until = untilValue;
                    break;
                case "COUNT":
                    if (!TryInt(text, out var countValue)) return false;
                    count = countValue;
                    break;
                default:
                    return false;
            }
        }

        if (frequency is null) return false;
        var candidate = new RepeatRule
        {
            Frequency = frequency.Value,
            Interval = interval,
            Mode = mode,
            Weekdays = weekdays,
            MonthDay = monthDay,
            WeekOfMonth = weekOfMonth,
            Month = month,
            Until = until,
            Count = count,
        };
        if (Problem(candidate) is not null) return false;
        rule = candidate;
        return true;
    }

    public static RepeatRule Parse(string value) =>
        TryParse(value, out var rule) ? rule : throw new FormatException("Not a valid Openza repeat.");

    public override string ToString()
    {
        var builder = new StringBuilder(Prefix);
        builder.Append("FREQ=").Append(Frequency switch
        {
            RepeatFrequency.Daily => "DAILY",
            RepeatFrequency.Weekly => "WEEKLY",
            RepeatFrequency.Monthly => "MONTHLY",
            _ => "YEARLY",
        });
        if (Interval != 1) builder.Append(";INTERVAL=").Append(Interval.ToString(CultureInfo.InvariantCulture));
        if (Mode == RepeatMode.AfterCompletion) builder.Append(";MODE=AFTER");
        if (Weekdays.Count > 0) builder.Append(";BYDAY=").Append(string.Join(',', Weekdays.Select(day => DayCodes[(int)day])));
        if (WeekOfMonth is int week) builder.Append(";BYSETPOS=").Append(week.ToString(CultureInfo.InvariantCulture));
        if (Month is int month) builder.Append(";BYMONTH=").Append(month.ToString(CultureInfo.InvariantCulture));
        if (MonthDay is int day) builder.Append(";BYMONTHDAY=").Append(day.ToString(CultureInfo.InvariantCulture));
        if (Until is DateOnly until) builder.Append(";UNTIL=").Append(until.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        if (Count is int count) builder.Append(";COUNT=").Append(count.ToString(CultureInfo.InvariantCulture));
        return builder.ToString();
    }

    /// <summary>
    /// The first matching day on or after <paramref name="day"/>. Used when a repeat is set on a
    /// task without a date.
    /// </summary>
    public DateOnly FirstOnOrAfter(DateOnly day)
    {
        if (Mode == RepeatMode.AfterCompletion || Frequency == RepeatFrequency.Daily) return day;
        return Matches(day) ? day : StepAfter(day, allowSamePeriod: true);
    }

    /// <summary>
    /// The date of the round after the one dated <paramref name="current"/>, finished on
    /// <paramref name="finishedOn"/>. On a schedule the result is always after both days, so
    /// finishing late gives one next round instead of a backlog. Returns null when the repeat
    /// has ended by its end date or count.
    /// </summary>
    public DateOnly? NextDate(DateOnly? current, DateOnly finishedOn)
    {
        if (IsLastRound) return null;
        DateOnly next;
        if (Mode == RepeatMode.AfterCompletion)
        {
            next = Add(finishedOn, Interval);
        }
        else
        {
            var from = current ?? finishedOn;
            // A round moved earlier than its usual day still counts for its own week, month or
            // year, so the next round follows in the next one. Weekly repeats on several days
            // continue with the next chosen day.
            next = StepAfter(from, allowSamePeriod: Frequency == RepeatFrequency.Weekly && Weekdays.Count > 1);
            var limit = finishedOn > from ? finishedOn : from;
            for (var steps = 0; next <= limit; steps++)
            {
                if (steps > 100_000) return null;
                next = StepAfter(next, allowSamePeriod: true);
            }
        }
        return Until is DateOnly until && next > until ? null : next;
    }

    /// <summary>A short everyday description, such as "Every weekday" or "Every month on the 31st".</summary>
    /// <summary>A connected app's repeat in words, or null when the task has none.</summary>
    public static string? DescribeSource(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null
        : TryParse(value, out var rule) ? rule.Describe()
        // Microsoft To Do pattern names that Openza cannot run; other apps already send words.
        : value is "daily" or "weekly" or "absoluteMonthly" or "relativeMonthly" or "absoluteYearly" or "relativeYearly"
            ? "Repeats in Microsoft To Do"
            : value;

    public string Describe()
    {
        var text = Mode == RepeatMode.AfterCompletion ? DescribeAfterCompletion() : DescribeSchedule();
        if (Until is DateOnly until)
            text += ", until " + until.ToString("d MMM yyyy", CultureInfo.InvariantCulture);
        if (Count is int count)
            text += count == 1 ? ", last time" : $", {count} times left";
        return text;
    }

    private string DescribeSchedule()
    {
        switch (Frequency)
        {
            case RepeatFrequency.Daily:
                return Interval == 1 ? "Every day" : $"Every {Interval} days";
            case RepeatFrequency.Weekly:
                if (Interval == 1 && Weekdays.Count == 5 && !Weekdays.Contains(DayOfWeek.Saturday) && !Weekdays.Contains(DayOfWeek.Sunday))
                    return "Every weekday";
                if (Interval == 1 && Weekdays.Count == 7)
                    return "Every day";
                var days = Weekdays.Count == 1
                    ? DayNames[(int)Weekdays[0]]
                    : string.Join(", ", Weekdays.Select(day => DayNamesShort[(int)day]));
                return Interval == 1 ? $"Every {days}" : $"Every {Interval} weeks on {days}";
            case RepeatFrequency.Monthly:
                var every = Interval == 1 ? "Every month" : $"Every {Interval} months";
                return WeekOfMonth is int week
                    ? $"{every} on the {WeekName(week)} {DayNames[(int)Weekdays[0]]}"
                    : $"{every} on the {Ordinal(MonthDay!.Value)}";
            default:
                var date = $"{MonthDay} {CultureInfo.InvariantCulture.DateTimeFormat.GetMonthName(Month!.Value)}";
                return Interval == 1 ? $"Every year on {date}" : $"Every {Interval} years on {date}";
        }
    }

    private string DescribeAfterCompletion()
    {
        var unit = Frequency switch
        {
            RepeatFrequency.Daily => "day",
            RepeatFrequency.Weekly => "week",
            RepeatFrequency.Monthly => "month",
            _ => "year",
        };
        var span = Interval == 1 ? $"1 {unit}" : $"{Interval} {unit}s";
        return $"{span} after finishing";
    }

    private bool Matches(DateOnly day) => Frequency switch
    {
        RepeatFrequency.Daily => true,
        RepeatFrequency.Weekly => Weekdays.Contains(day.DayOfWeek),
        RepeatFrequency.Monthly => day == InMonth(day.Year, day.Month),
        _ => day.Month == Month && day == InMonth(day.Year, day.Month),
    };

    private DateOnly StepAfter(DateOnly day, bool allowSamePeriod)
    {
        switch (Frequency)
        {
            case RepeatFrequency.Daily:
                return day.AddDays(Interval);
            case RepeatFrequency.Weekly:
                var weekStart = day.AddDays(-MondayIndex(day.DayOfWeek));
                if (allowSamePeriod)
                {
                    foreach (var weekday in Weekdays)
                    {
                        var candidate = weekStart.AddDays(MondayIndex(weekday));
                        if (candidate > day) return candidate;
                    }
                }
                return weekStart.AddDays(7 * Interval + MondayIndex(Weekdays[0]));
            case RepeatFrequency.Monthly:
                var sameMonth = InMonth(day.Year, day.Month);
                if (allowSamePeriod && sameMonth > day) return sameMonth;
                var nextMonth = new DateOnly(day.Year, day.Month, 1).AddMonths(Interval);
                return InMonth(nextMonth.Year, nextMonth.Month);
            default:
                var sameYear = InMonth(day.Year, Month!.Value);
                if (allowSamePeriod && sameYear > day) return sameYear;
                return InMonth(day.Year + Interval, Month.Value);
        }
    }

    private DateOnly InMonth(int year, int month)
    {
        if (WeekOfMonth is int week)
        {
            var weekday = Weekdays[0];
            if (week == LastWeekOfMonth)
            {
                var last = new DateOnly(year, month, DateTime.DaysInMonth(year, month));
                return last.AddDays(-(((int)last.DayOfWeek - (int)weekday + 7) % 7));
            }
            var first = new DateOnly(year, month, 1);
            return first.AddDays(((int)weekday - (int)first.DayOfWeek + 7) % 7 + 7 * (week - 1));
        }
        return new DateOnly(year, month, Math.Min(MonthDay!.Value, DateTime.DaysInMonth(year, month)));
    }

    private DateOnly Add(DateOnly day, int amount) => Frequency switch
    {
        RepeatFrequency.Daily => day.AddDays(amount),
        RepeatFrequency.Weekly => day.AddDays(7 * amount),
        RepeatFrequency.Monthly => day.AddMonths(amount),
        _ => day.AddYears(amount),
    };

    private static RepeatRule Validated(RepeatRule rule) =>
        Problem(rule) is string problem ? throw new ArgumentException(problem) : rule;

    private static string? Problem(RepeatRule rule)
    {
        if (rule.Interval is < 1 or > MaxInterval) return $"Repeat every 1 to {MaxInterval}.";
        if (rule.Count is < 1 or > MaxCount) return $"Repeat count must be 1 to {MaxCount}.";
        if (rule.Count is not null && rule.Until is not null) return "Choose an end date or a count, not both.";
        if (rule.Until is DateOnly until && (until.Year < 2000 || until.Year > 9000)) return "End date is out of range.";
        if (rule.Mode == RepeatMode.AfterCompletion)
        {
            return rule.Weekdays.Count > 0 || rule.MonthDay is not null || rule.WeekOfMonth is not null || rule.Month is not null
                ? "A repeat after finishing has no weekdays or days of the month."
                : null;
        }
        return rule.Frequency switch
        {
            RepeatFrequency.Daily when rule.Weekdays.Count > 0 || rule.MonthDay is not null || rule.WeekOfMonth is not null || rule.Month is not null
                => "A daily repeat has no weekdays or days of the month.",
            RepeatFrequency.Weekly when rule.Weekdays.Count == 0
                => "Choose at least one weekday.",
            RepeatFrequency.Weekly when rule.MonthDay is not null || rule.WeekOfMonth is not null || rule.Month is not null
                => "A weekly repeat has no days of the month.",
            RepeatFrequency.Monthly when rule.Month is not null
                => "A monthly repeat has no month.",
            RepeatFrequency.Monthly when rule.WeekOfMonth is null && (rule.MonthDay is not (>= 1 and <= 31) || rule.Weekdays.Count > 0)
                => "Choose a day of the month from 1 to 31.",
            RepeatFrequency.Monthly when rule.WeekOfMonth is not null && (rule.MonthDay is not null || rule.Weekdays.Count != 1 || rule.WeekOfMonth is not ((>= 1 and <= 4) or LastWeekOfMonth))
                => "Choose the first to fourth or last weekday of the month.",
            RepeatFrequency.Yearly when rule.Weekdays.Count > 0 || rule.WeekOfMonth is not null || rule.Month is not (>= 1 and <= 12) || rule.MonthDay is not int day || day < 1 || day > DateTime.DaysInMonth(2024, rule.Month.Value)
                => "Choose a valid day of the year.",
            _ => null,
        };
    }

    private static IReadOnlyList<DayOfWeek> Sort(IEnumerable<DayOfWeek> days) =>
        days.Distinct().OrderBy(MondayIndex).ToArray();

    private static int MondayIndex(DayOfWeek day) => Array.IndexOf(MondayFirst, day);

    private static bool TryInt(string text, out int value, bool allowNegative = false)
    {
        var style = allowNegative ? NumberStyles.AllowLeadingSign : NumberStyles.None;
        return int.TryParse(text, style, CultureInfo.InvariantCulture, out value)
            && value.ToString(CultureInfo.InvariantCulture) == text;
    }

    private static string WeekName(int week) => week switch
    {
        1 => "first",
        2 => "second",
        3 => "third",
        4 => "fourth",
        _ => "last",
    };

    private static string Ordinal(int day)
    {
        var suffix = (day % 100) is 11 or 12 or 13 ? "th" : (day % 10) switch { 1 => "st", 2 => "nd", 3 => "rd", _ => "th" };
        return day.ToString(CultureInfo.InvariantCulture) + suffix;
    }
}
