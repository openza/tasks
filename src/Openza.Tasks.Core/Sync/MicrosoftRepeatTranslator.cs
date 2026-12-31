using System.Globalization;
using System.Text.Json;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Core.Sync;

/// <summary>
/// Reads the repeat Microsoft To Do keeps on a task (Graph <c>patternedRecurrence</c>) as an Openza
/// repeat. Patterns Openza cannot run exactly return false, so that nothing is guessed.
/// </summary>
public static class MicrosoftRepeatTranslator
{
    public static bool TryTranslate(JsonElement recurrence, out RepeatRule rule)
    {
        rule = null!;
        if (recurrence.ValueKind != JsonValueKind.Object ||
            !recurrence.TryGetProperty("pattern", out var pattern) || pattern.ValueKind != JsonValueKind.Object ||
            !TryNumber(pattern, "interval", out var interval))
            return false;

        var days = ReadDays(pattern);
        if (days is null) return false;
        try
        {
            RepeatRule? read = Text(pattern, "type") switch
            {
                "daily" => RepeatRule.Daily(interval),
                "weekly" when days.Count > 0 && SameWeeks(pattern, days, interval) => RepeatRule.Weekly(days, interval),
                "absoluteMonthly" when TryNumber(pattern, "dayOfMonth", out var day) => RepeatRule.MonthlyOnDay(day, interval),
                "relativeMonthly" when days.Count == 1 && Week(pattern) is int week =>
                    RepeatRule.MonthlyOnWeekday(week, days[0], interval),
                "absoluteYearly" when TryNumber(pattern, "month", out var month) && TryNumber(pattern, "dayOfMonth", out var day) =>
                    RepeatRule.Yearly(month, day, interval),
                _ => null,
            };
            if (read is null) return false;
            rule = WithEnd(read, recurrence);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    // Openza's weeks start on Monday. Every other week on several days falls on the same dates only
    // when the other app's week start does not split those days differently.
    private static bool SameWeeks(JsonElement pattern, IReadOnlyList<DayOfWeek> days, int interval)
    {
        if (interval == 1 || days.Count == 1) return true;
        if (!Enum.TryParse<DayOfWeek>(Text(pattern, "firstDayOfWeek") ?? "sunday", ignoreCase: true, out var first)) return false;
        var fromTheirStart = days.OrderBy(day => ((int)day - (int)first + 7) % 7);
        var fromMonday = days.OrderBy(day => ((int)day + 6) % 7);
        return fromTheirStart.SequenceEqual(fromMonday);
    }

    private static RepeatRule WithEnd(RepeatRule rule, JsonElement recurrence)
    {
        if (!recurrence.TryGetProperty("range", out var range) || range.ValueKind != JsonValueKind.Object) return rule;
        // A range without an end still carries the date 0001-01-01, so the type decides.
        return Text(range, "type") switch
        {
            "endDate" when DateOnly.TryParseExact(Text(range, "endDate"), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var until) => rule.WithUntil(until),
            "noEnd" or null => rule,
            // "numbered" counts from the start of the series; how many are left is not known.
            _ => throw new ArgumentException("Unsupported end of repeat."),
        };
    }

    private static List<DayOfWeek>? ReadDays(JsonElement pattern)
    {
        var days = new List<DayOfWeek>();
        if (!pattern.TryGetProperty("daysOfWeek", out var values) || values.ValueKind != JsonValueKind.Array) return days;
        foreach (var value in values.EnumerateArray())
        {
            if (value.ValueKind != JsonValueKind.String ||
                !Enum.TryParse<DayOfWeek>(value.GetString(), ignoreCase: true, out var day)) return null;
            days.Add(day);
        }
        return days;
    }

    private static int? Week(JsonElement pattern) => Text(pattern, "index") switch
    {
        null or "first" => 1,
        "second" => 2,
        "third" => 3,
        "fourth" => 4,
        "last" => RepeatRule.LastWeekOfMonth,
        _ => null,
    };

    private static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool TryNumber(JsonElement element, string property, out int number)
    {
        number = 0;
        return element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out number);
    }
}
