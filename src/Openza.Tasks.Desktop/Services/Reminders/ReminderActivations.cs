using System.Collections.Concurrent;

namespace Openza.Tasks.Desktop.Services.Reminders;

/// <summary>
/// Answers to reminder notifications, held until the window is ready for them: Windows can start
/// Openza just to deliver one.
/// </summary>
public static class ReminderActivations
{
    private static readonly ConcurrentQueue<ReminderAction> Waiting = new();
    public static event Action? Received;

    /// <summary>True when Windows started Openza only to snooze, so no window needs to show.</summary>
    public static bool StartedToSnooze { get; private set; }

    public static void Add(ReminderAction action)
    {
        Waiting.Enqueue(action);
        Received?.Invoke();
    }

    public static ReminderAction? TryTake() => Waiting.TryDequeue(out var action) ? action : null;

    /// <summary>
    /// Registers for notification answers. Must run before the launch arguments are read.
    /// </summary>
    public static void Register()
    {
#if OPENZA_WINDOWS_CONTINUITY
        try
        {
            var manager = Microsoft.Windows.AppNotifications.AppNotificationManager.Default;
            manager.NotificationInvoked += (_, args) => Add(args);
            manager.Register();
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.TraceWarning("Reminder notifications are not available: {0}", exception.Message);
        }
#endif
    }

    /// <summary>Reads the answer Openza was started with, if any.</summary>
    public static void ReadLaunch()
    {
#if OPENZA_WINDOWS_CONTINUITY
        try
        {
            var activation = Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent().GetActivatedEventArgs();
            if (activation.Data is Microsoft.Windows.AppNotifications.AppNotificationActivatedEventArgs args &&
                Read(args) is { } action)
            {
                StartedToSnooze = action.Kind == ReminderActionKind.Snooze;
                Add(action);
            }
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.TraceWarning("Could not read the notification Openza was started with: {0}", exception.Message);
        }
#endif
    }

#if OPENZA_WINDOWS_CONTINUITY
    public static ReminderAction? Read(Microsoft.Windows.AppNotifications.AppNotificationActivatedEventArgs args) =>
        ReminderNotificationContent.Parse(args.Argument,
            args.UserInput.TryGetValue(ReminderNotificationContent.SnoozeInput, out var choice) ? choice : null);

    public static void Add(Microsoft.Windows.AppNotifications.AppNotificationActivatedEventArgs args)
    {
        if (Read(args) is { } action) Add(action);
    }
#endif
}
