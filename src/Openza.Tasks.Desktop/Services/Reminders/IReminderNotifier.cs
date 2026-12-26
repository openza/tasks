using Openza.Tasks.Core.Data;

namespace Openza.Tasks.Desktop.Services.Reminders;

public enum ReminderActionKind { Open, Snooze }

/// <summary>What the person did with a reminder's notification.</summary>
public sealed record ReminderAction(string TaskId, DateTimeOffset At, ReminderActionKind Kind, string? Snooze = null);

/// <summary>Shows reminders with the system's own notifications.</summary>
public interface IReminderNotifier : IDisposable
{
    /// <summary>True when the system holds the schedule and shows reminders even while Openza is closed.</summary>
    bool ShowsWhenClosed { get; }

    event Action<ReminderAction>? Acted;

    /// <summary>Replaces the system's schedule with exactly these. Only used when <see cref="ShowsWhenClosed"/>.</summary>
    Task ScheduleAsync(IReadOnlyList<PendingReminder> upcoming);

    /// <summary>
    /// Sees that one due reminder is notified: shows it now, or confirms that the system's own schedule
    /// can. False when it could not.
    /// </summary>
    Task<bool> ShowAsync(PendingReminder due);

    /// <summary>True when the system is known to have shown this reminder, also while Openza was closed.</summary>
    Task<bool> WasShownAsync(PendingReminder reminder);

    /// <summary>Removes notifications still on screen for reminders that no longer wait.</summary>
    Task KeepOnlyAsync(IReadOnlyList<PendingReminder> waiting);
}

/// <summary>The snooze choices a notification offers.</summary>
public static class ReminderSnooze
{
    public const string QuarterHour = "15m";
    public const string Hour = "1h";
    public const string ThreeHours = "3h";
    public const string Tomorrow = "tomorrow";
    public static readonly TimeSpan Morning = TimeSpan.FromHours(9);

    public static DateTimeOffset? Until(string? choice, DateTimeOffset now, TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        switch (choice)
        {
            case QuarterHour: return WholeMinute(now.AddMinutes(15));
            case Hour: return WholeMinute(now.AddHours(1));
            case ThreeHours: return WholeMinute(now.AddHours(3));
            case Tomorrow: return At(TimeZoneInfo.ConvertTime(now, zone).Date.AddDays(1) + Morning, zone);
            default: return null;
        }
    }

    /// <summary>A local day and time as an instant; a time the clocks skip moves on by an hour.</summary>
    public static DateTimeOffset At(DateTime local, TimeZoneInfo zone)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local)) local = local.AddHours(1);
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, zone), TimeSpan.Zero);
    }

    private static DateTimeOffset WholeMinute(DateTimeOffset value) =>
        DateTimeOffset.FromUnixTimeSeconds(value.ToUnixTimeSeconds() / 60 * 60);
}
