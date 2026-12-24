using System.Globalization;
using System.Text.RegularExpressions;

namespace Openza.Tasks.Core.Models;

/// <summary>
/// Reads a repeat written in everyday English, such as "every weekday", "every 2 weeks on mon, wed",
/// "every month on the 31st", "every month on the third saturday" or "every year on 24 dec".
/// The rule text itself (<see cref="RepeatRule.Prefix"/>) is accepted too.
/// </summary>
public static partial class RepeatRuleText
{
    private static readonly string[] WeekNames = ["first", "second", "third", "fourth"];

    public static bool TryParse(string? text, bool afterFinishing, out RepeatRule rule, out string error)
    {
        rule = null!;
        error = "Write a repeat such as \"every day\", \"every weekday\", \"every 2 weeks on mon, thu\", " +
            "\"every month on the 31st\", \"every month on the third saturday\" or \"every year on 24 dec\".";
        if (string.IsNullOrWhiteSpace(text)) return false;
        var value = WhiteSpace().Replace(text.Trim().ToLowerInvariant(), " ");
        if (RepeatRule.IsOpenzaRule(text.Trim()))
        {
            if (!RepeatRule.TryParse(text.Trim(), out rule)) return false;
            return CheckAfterFinishing(rule, afterFinishing, ref error);
        }

        value = value switch
        {
            "daily" => "every day",
            "weekdays" => "every weekday",
            "weekly" => "every week",
            "monthly" => "every month",
            "yearly" or "annually" => "every year",
            _ => value,
        };
        value = Regex.Replace(value, "^(daily|weekly|monthly|yearly|annually) ", match => match.Groups[1].Value switch
        {
            "daily" => "every day ",
            "weekly" => "every week ",
            "monthly" => "every month ",
            _ => "every year ",
        });
        if (!value.StartsWith("every ", StringComparison.Ordinal)) return false;
        value = value["every ".Length..];

        var interval = 1;
        var number = LeadingNumber().Match(value);
        if (number.Success)
        {
            if (!int.TryParse(number.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out interval) ||
                interval is < 1 or > RepeatRule.MaxInterval)
            {
                error = $"Repeat every 1 to {RepeatRule.MaxInterval}.";
                return false;
            }
            value = value[number.Length..];
        }
        else if (value.StartsWith("other ", StringComparison.Ordinal))
        {
            interval = 2;
            value = value["other ".Length..];
        }

        try
        {
            var parsed = ParseUnit(value, interval, afterFinishing);
            if (parsed is null) return false;
            rule = parsed;
            return CheckAfterFinishing(rule, afterFinishing, ref error);
        }
        catch (ArgumentException exception)
        {
            error = exception.Message;
            return false;
        }
    }

    private static RepeatRule? ParseUnit(string value, int interval, bool afterFinishing)
    {
        var (unit, rest) = SplitUnit(value);
        if (unit is null)
        {
            // "every monday", "every mon, thu", "every weekday"
            if (value == "weekday" && interval == 1) return RepeatRule.EveryWeekday();
            return TryDays(value, out var days) ? RepeatRule.Weekly(days, interval) : null;
        }
        if (afterFinishing)
            return rest.Length == 0 ? RepeatRule.AfterCompletion(unit.Value, interval) : null;
        switch (unit)
        {
            case RepeatFrequency.Daily:
                return rest.Length == 0 ? RepeatRule.Daily(interval) : null;
            case RepeatFrequency.Weekly:
                if (!rest.StartsWith("on ", StringComparison.Ordinal)) return null;
                return TryDays(rest[3..], out var weekdays) ? RepeatRule.Weekly(weekdays, interval) : null;
            case RepeatFrequency.Monthly:
                if (!rest.StartsWith("on ", StringComparison.Ordinal)) return null;
                var monthly = rest[3..];
                if (monthly.StartsWith("the ", StringComparison.Ordinal)) monthly = monthly[4..];
                if (monthly.StartsWith("day ", StringComparison.Ordinal)) monthly = monthly[4..];
                var dayMatch = DayOfMonth().Match(monthly);
                if (dayMatch.Success && int.TryParse(dayMatch.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var day))
                    return RepeatRule.MonthlyOnDay(day, interval);
                var parts = monthly.Split(' ');
                if (parts.Length != 2 || !TryDay(parts[1], out var weekday)) return null;
                var week = parts[0] is "last" ? RepeatRule.LastWeekOfMonth
                    : Array.IndexOf(WeekNames, parts[0]) is var index and >= 0 ? index + 1
                    : parts[0] switch { "1st" => 1, "2nd" => 2, "3rd" => 3, "4th" => 4, _ => 0 };
                return week == 0 ? null : RepeatRule.MonthlyOnWeekday(week, weekday, interval);
            default:
                if (!rest.StartsWith("on ", StringComparison.Ordinal)) return null;
                return TryMonthDay(rest[3..], out var month, out var monthDay) ? RepeatRule.Yearly(month, monthDay, interval) : null;
        }
    }

    private static (RepeatFrequency? Unit, string Remainder) SplitUnit(string value)
    {
        foreach (var (word, unit) in new[]
        {
            ("days", RepeatFrequency.Daily), ("day", RepeatFrequency.Daily),
            ("weeks", RepeatFrequency.Weekly), ("week", RepeatFrequency.Weekly),
            ("months", RepeatFrequency.Monthly), ("month", RepeatFrequency.Monthly),
            ("years", RepeatFrequency.Yearly), ("year", RepeatFrequency.Yearly),
        })
        {
            if (value == word) return (unit, "");
            if (value.StartsWith(word + " ", StringComparison.Ordinal)) return (unit, value[(word.Length + 1)..]);
        }
        return (null, value);
    }

    private static bool TryDays(string text, out List<DayOfWeek> days)
    {
        days = [];
        foreach (var part in text.Replace(" and ", ",", StringComparison.Ordinal).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!TryDay(part, out var day)) return false;
            days.Add(day);
        }
        return days.Count > 0;
    }

    private static bool TryDay(string text, out DayOfWeek day)
    {
        text = text.TrimEnd('s');
        foreach (var candidate in Enum.GetValues<DayOfWeek>())
        {
            var name = candidate.ToString().ToLowerInvariant();
            if (text == name || (text.Length >= 3 && name.StartsWith(text, StringComparison.Ordinal)))
            {
                day = candidate;
                return true;
            }
        }
        day = default;
        return false;
    }

    private static bool TryMonthDay(string text, out int month, out int day)
    {
        month = 0;
        day = 0;
        var parts = text.Replace(",", "", StringComparison.Ordinal).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2) return false;
        var (dayText, monthText) = DayOfMonth().IsMatch(parts[0]) ? (parts[0], parts[1]) : (parts[1], parts[0]);
        var dayMatch = DayOfMonth().Match(dayText);
        if (!dayMatch.Success || !int.TryParse(dayMatch.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out day)) return false;
        var names = CultureInfo.InvariantCulture.DateTimeFormat.MonthNames;
        for (var index = 0; index < 12; index++)
        {
            var name = names[index].ToLowerInvariant();
            if (monthText == name || (monthText.Length >= 3 && name.StartsWith(monthText, StringComparison.Ordinal)))
            {
                month = index + 1;
                return true;
            }
        }
        return false;
    }

    private static bool CheckAfterFinishing(RepeatRule rule, bool afterFinishing, ref string error)
    {
        if (!afterFinishing || rule.Mode == RepeatMode.AfterCompletion) return true;
        error = "A repeat after finishing counts days, weeks, months or years, such as \"every 3 days\".";
        return false;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhiteSpace();

    [GeneratedRegex(@"^(\d+) ")]
    private static partial Regex LeadingNumber();

    [GeneratedRegex(@"^(\d{1,2})(st|nd|rd|th)?$")]
    private static partial Regex DayOfMonth();
}
