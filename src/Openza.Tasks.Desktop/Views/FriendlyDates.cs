using System.Globalization;
using Avalonia.Data.Converters;

namespace Openza.Tasks.Desktop.Views;

/// <summary>
/// Dates as a person writes them: "Today", "Tomorrow", "Yesterday", "Fri 2 Jan", and the year
/// only when it is not this year. Times as "10:00".
/// </summary>
public static class FriendlyDates
{
    public static string FormatDate(DateTime? value, DateTime? today = null)
    {
        if (value is not { } date) return string.Empty;
        var now = (today ?? DateTime.Today).Date;
        var day = date.Date;
        if (day == now) return "Today";
        if (day == now.AddDays(1)) return "Tomorrow";
        if (day == now.AddDays(-1)) return "Yesterday";
        var culture = CultureInfo.CurrentCulture;
        return day.Year == now.Year
            ? day.ToString("ddd d MMM", culture)
            : day.ToString("ddd d MMM yyyy", culture);
    }

    public static string FormatTime(TimeSpan time) =>
        DateTime.Today.Add(time).ToString("HH:mm", CultureInfo.CurrentCulture);

    /// <summary>A time block in one line: "10:00 – 11:00", with its day first when it is not the task's day.</summary>
    public static string FormatTimeBlock(DateTime? date, TimeSpan? start, decimal? minutes, DateTime? taskDate)
    {
        if (date is null) return string.Empty;
        var parts = new List<string>();
        if (taskDate?.Date != date.Value.Date) parts.Add(FormatDate(date));
        if (start is { } from)
        {
            var length = TimeSpan.FromMinutes((double)(minutes is > 0 ? minutes.Value : 60));
            parts.Add($"{FormatTime(from)} – {FormatTime(from + length)}");
        }
        return string.Join(", ", parts);
    }

    /// <summary>A reminder in one line: "Today, 09:00".</summary>
    public static string FormatReminder(DateTime? date, TimeSpan? time) =>
        date is null ? string.Empty
            : time is { } at ? $"{FormatDate(date)}, {FormatTime(at)}" : FormatDate(date);

    public static readonly IValueConverter Date = new FuncValueConverter<DateTime?, string>(value => FormatDate(value));

    public static readonly IMultiValueConverter TimeBlock = new FuncMultiValueConverter<object?, string>(values =>
    {
        var list = values.ToList();
        return FormatTimeBlock(list.ElementAtOrDefault(0) as DateTime?, list.ElementAtOrDefault(1) as TimeSpan?,
            list.ElementAtOrDefault(2) as decimal?, list.ElementAtOrDefault(3) as DateTime?);
    });

    public static readonly IMultiValueConverter Reminder = new FuncMultiValueConverter<object?, string>(values =>
    {
        var list = values.ToList();
        return FormatReminder(list.ElementAtOrDefault(0) as DateTime?, list.ElementAtOrDefault(1) as TimeSpan?);
    });
}
