using System.Globalization;
using System.Text.RegularExpressions;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Core.Sync;

/// <summary>
/// Reads the repeat text Todoist keeps on a task, such as "every week" or "every 3rd friday",
/// as an Openza repeat. Used when the user keeps a task that Todoist no longer has. Only the
/// common English forms are read; anything else returns false so that nothing is guessed.
/// Times of day are left out because Openza repeats work on dates only.
/// </summary>
public static partial class TodoistRepeatTranslator
{
    private static readonly Dictionary<string, DayOfWeek> Days = new(StringComparer.Ordinal)
    {
        ["mon"] = DayOfWeek.Monday, ["monday"] = DayOfWeek.Monday,
        ["tue"] = DayOfWeek.Tuesday, ["tues"] = DayOfWeek.Tuesday, ["tuesday"] = DayOfWeek.Tuesday,
        ["wed"] = DayOfWeek.Wednesday, ["wednesday"] = DayOfWeek.Wednesday,
        ["thu"] = DayOfWeek.Thursday, ["thur"] = DayOfWeek.Thursday, ["thurs"] = DayOfWeek.Thursday, ["thursday"] = DayOfWeek.Thursday,
        ["fri"] = DayOfWeek.Friday, ["friday"] = DayOfWeek.Friday,
        ["sat"] = DayOfWeek.Saturday, ["saturday"] = DayOfWeek.Saturday,
        ["sun"] = DayOfWeek.Sunday, ["sunday"] = DayOfWeek.Sunday,
    };

    private static readonly Dictionary<string, int> Months = new(StringComparer.Ordinal)
    {
        ["jan"] = 1, ["january"] = 1, ["feb"] = 2, ["february"] = 2, ["mar"] = 3, ["march"] = 3,
        ["apr"] = 4, ["april"] = 4, ["may"] = 5, ["jun"] = 6, ["june"] = 6, ["jul"] = 7, ["july"] = 7,
        ["aug"] = 8, ["august"] = 8, ["sep"] = 9, ["sept"] = 9, ["september"] = 9, ["oct"] = 10, ["october"] = 10,
        ["nov"] = 11, ["november"] = 11, ["dec"] = 12, ["december"] = 12,
    };

    private static readonly Dictionary<string, int> WeekOrdinals = new(StringComparer.Ordinal)
    {
        ["1st"] = 1, ["first"] = 1, ["2nd"] = 2, ["second"] = 2, ["3rd"] = 3, ["third"] = 3,
        ["4th"] = 4, ["fourth"] = 4, ["last"] = RepeatRule.LastWeekOfMonth,
    };

    /// <summary>
    /// Reads <paramref name="todoistText"/>. <paramref name="anchor"/> is the task's current date;
    /// "every week", "every month" and "every year" follow its weekday, day or date.
    /// </summary>
    public static bool TryTranslate(string? todoistText, DateOnly? anchor, out RepeatRule rule)
    {
        rule = null!;
        if (string.IsNullOrWhiteSpace(todoistText)) return false;
        var text = Spaces().Replace(todoistText.Trim().ToLowerInvariant(), " ");
        text = TimeOfDay().Replace(text, " ");
        text = Starting().Replace(text, " ");
        text = Spaces().Replace(text, " ").Trim().TrimEnd('.');

        DateOnly? until = null;
        var end = Until().Match(text);
        if (end.Success)
        {
            if (!TryReadDate(end.Groups["date"].Value.Trim(), anchor, out var untilDate)) return false;
            until = untilDate;
            text = text[..end.Index].Trim();
        }

        try
        {
            if (!TryReadCore(text, anchor, out var core)) return false;
            rule = until is null ? core : core.WithUntil(until);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool TryReadCore(string text, DateOnly? anchor, out RepeatRule rule)
    {
        rule = null!;
        switch (text)
        {
            case "daily": text = "every day"; break;
            case "weekly": text = "every week"; break;
            case "monthly": text = "every month"; break;
            case "yearly" or "annually": text = "every year"; break;
        }

        var afterCompletion = Regex.Match(text, @"^(?:every!|after) (?:(?<n>\d+|other) )?(?<unit>day|week|month|year)s?$");
        if (afterCompletion.Success)
        {
            if (!TryInterval(afterCompletion.Groups["n"].Value, out var interval)) return false;
            rule = RepeatRule.AfterCompletion(Unit(afterCompletion.Groups["unit"].Value), interval);
            return true;
        }

        if (!text.StartsWith("every ", StringComparison.Ordinal)) return false;
        var rest = text["every ".Length..];

        var unit = Regex.Match(rest, @"^(?:(?<n>\d+|other) )?(?<unit>day|week|month|year)s?$");
        if (unit.Success)
        {
            if (!TryInterval(unit.Groups["n"].Value, out var interval)) return false;
            var frequency = Unit(unit.Groups["unit"].Value);
            if (frequency == RepeatFrequency.Daily)
            {
                rule = RepeatRule.Daily(interval);
                return true;
            }
            if (anchor is not DateOnly day) return false;
            rule = frequency switch
            {
                RepeatFrequency.Weekly => RepeatRule.Weekly([day.DayOfWeek], interval),
                RepeatFrequency.Monthly => RepeatRule.MonthlyOnDay(day.Day, interval),
                _ => RepeatRule.Yearly(day.Month, day.Day, interval),
            };
            return true;
        }

        if (rest is "weekday" or "workday")
        {
            rule = RepeatRule.EveryWeekday();
            return true;
        }
        if (rest == "weekend")
        {
            rule = RepeatRule.Weekly([DayOfWeek.Saturday, DayOfWeek.Sunday]);
            return true;
        }

        // "every monday", "every other friday", "every mon, wed and fri"
        var weekdayInterval = 1;
        var dayText = rest;
        if (dayText.StartsWith("other ", StringComparison.Ordinal))
        {
            weekdayInterval = 2;
            dayText = dayText["other ".Length..];
        }
        if (TryReadDays(dayText, out var days))
        {
            rule = RepeatRule.Weekly(days, weekdayInterval);
            return true;
        }

        // "every last day", "every 15th", "every 15"
        if (rest is "last day" or "last day of the month")
        {
            rule = RepeatRule.MonthlyOnDay(31);
            return true;
        }
        var monthDay = Regex.Match(rest, @"^(?:the )?(?<d>\d{1,2})(?:st|nd|rd|th)?$");
        if (monthDay.Success)
        {
            rule = RepeatRule.MonthlyOnDay(int.Parse(monthDay.Groups["d"].Value, CultureInfo.InvariantCulture));
            return true;
        }

        // "every 3rd friday", "every last monday"
        var nth = Regex.Match(rest, @"^(?:the )?(?<nth>\w+) (?<day>[a-z]+)$");
        if (nth.Success && WeekOrdinals.TryGetValue(nth.Groups["nth"].Value, out var week) &&
            Days.TryGetValue(nth.Groups["day"].Value, out var weekday))
        {
            rule = RepeatRule.MonthlyOnWeekday(week, weekday);
            return true;
        }

        // "every jan 5", "every 5 jan", "every january 5th"
        if (TryReadMonthAndDay(rest, out var month, out var dayOfMonth))
        {
            rule = RepeatRule.Yearly(month, dayOfMonth);
            return true;
        }
        return false;
    }

    private static bool TryReadDays(string text, out List<DayOfWeek> days)
    {
        days = [];
        foreach (var part in Regex.Split(text, @"\s*(?:,|&|\band\b)\s*"))
        {
            if (part.Length == 0) continue;
            if (!Days.TryGetValue(part, out var day) || days.Contains(day)) return false;
            days.Add(day);
        }
        return days.Count > 0;
    }

    private static bool TryReadMonthAndDay(string text, out int month, out int day)
    {
        month = day = 0;
        var match = Regex.Match(text, @"^(?<m>[a-z]+) (?<d>\d{1,2})(?:st|nd|rd|th)?$");
        if (!match.Success) match = Regex.Match(text, @"^(?<d>\d{1,2})(?:st|nd|rd|th)? (?<m>[a-z]+)$");
        if (!match.Success || !Months.TryGetValue(match.Groups["m"].Value, out month)) return false;
        day = int.Parse(match.Groups["d"].Value, CultureInfo.InvariantCulture);
        return day is >= 1 and <= 31;
    }

    private static bool TryReadDate(string text, DateOnly? anchor, out DateOnly date)
    {
        date = default;
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date)) return true;
        var withYear = Regex.Match(text, @"^(?<rest>.+?),? (?<y>\d{4})$");
        int? year = null;
        if (withYear.Success)
        {
            year = int.Parse(withYear.Groups["y"].Value, CultureInfo.InvariantCulture);
            text = withYear.Groups["rest"].Value;
        }
        if (!TryReadMonthAndDay(text, out var month, out var day)) return false;
        var from = anchor ?? DateOnly.FromDateTime(DateTime.Today);
        var resolvedYear = year ?? from.Year;
        if (day > DateTime.DaysInMonth(resolvedYear, month)) return false;
        date = new DateOnly(resolvedYear, month, day);
        // Without a year, Todoist means the next such date.
        if (year is null && date < from) date = date.AddYears(1);
        return true;
    }

    private static bool TryInterval(string text, out int interval)
    {
        interval = 1;
        if (text.Length == 0) return true;
        if (text == "other")
        {
            interval = 2;
            return true;
        }
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out interval) &&
            interval is >= 1 and <= RepeatRule.MaxInterval;
    }

    private static RepeatFrequency Unit(string unit) => unit switch
    {
        "day" => RepeatFrequency.Daily,
        "week" => RepeatFrequency.Weekly,
        "month" => RepeatFrequency.Monthly,
        _ => RepeatFrequency.Yearly,
    };

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"(?:\b(?:at|@)\s*)?\b(?:\d{1,2}(?::\d{2})?\s*(?:am|pm)|\d{1,2}:\d{2}|noon|midnight)\b|\b(?:at|@)\s+\d{1,2}\b")]
    private static partial Regex TimeOfDay();

    [GeneratedRegex(@"\s+(?:starting(?: on)?|from)\s+.+?(?=\s+(?:until|ending)\s|$)")]
    private static partial Regex Starting();

    [GeneratedRegex(@"\s+(?:until|ending)\s+(?<date>.+)$")]
    private static partial Regex Until();
}
