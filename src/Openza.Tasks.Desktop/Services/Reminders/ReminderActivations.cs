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
    /// Registers for notification answers. Must run before the launch arguments are read. False when
    /// answers can't be received: Windows does not support them for an app run as administrator.
    /// </summary>
    public static bool Register()
    {
#if OPENZA_WINDOWS_CONTINUITY
        try
        {
            if (!Microsoft.Windows.AppNotifications.AppNotificationManager.IsSupported()) return false;
            var manager = Microsoft.Windows.AppNotifications.AppNotificationManager.Default;
            manager.NotificationInvoked += (_, args) => Add(args);
            manager.Register();
            return true;
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.TraceWarning("Reminder notifications are not available: {0}", exception.Message);
        }
#endif
        return false;
    }

    /// <summary>
    /// True when Windows started Openza for a notification it can't receive. Reading the launch
    /// arguments would then end the process inside the Windows App SDK, so they must not be read.
    /// </summary>
    public static bool CannotReadLaunch(bool registered, IReadOnlyList<string> args) =>
        !registered && args.Any(argument => argument.Contains("----AppNotificationActivated:", StringComparison.Ordinal));

    /// <summary>Opens Openza the ordinary way, in place of a start whose notification can't be read.</summary>
    public static void StartPlain()
    {
        try
        {
            if (Environment.ProcessPath is { } path)
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = false })?.Dispose();
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.TraceWarning("Could not open Openza for a notification: {0}", exception.Message);
        }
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
