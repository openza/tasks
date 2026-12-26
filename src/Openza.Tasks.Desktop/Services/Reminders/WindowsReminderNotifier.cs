#if OPENZA_WINDOWS_CONTINUITY
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;
using Openza.Tasks.Core.Data;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace Openza.Tasks.Desktop.Services.Reminders;

/// <summary>
/// Reminders as Windows scheduled notifications. Windows holds the schedule, so they appear while
/// Openza is closed. Windows drops one whose time passes while the computer is off.
/// </summary>
public sealed class WindowsReminderNotifier : IReminderNotifier
{
    private const string Group = "reminders";
    // What this run has seen in Windows' schedule and not taken back, by launch text (task and time).
    private readonly HashSet<string> _scheduled = new(StringComparer.Ordinal);

    public WindowsReminderNotifier() => ReminderActivations.Received += OnReceived;

    public bool ShowsWhenClosed => true;
    public event Action<ReminderAction>? Acted;

    public Task ScheduleAsync(IReadOnlyList<PendingReminder> upcoming)
    {
        try
        {
            var notifier = ToastNotificationManager.CreateToastNotifier();
            var wanted = new Dictionary<string, (PendingReminder Reminder, string Xml)>(StringComparer.Ordinal);
            foreach (var reminder in upcoming)
                wanted[ReminderNotificationContent.Tag(reminder.TaskId)] = (reminder, ReminderNotificationContent.ToastXml(reminder));
            foreach (var scheduled in notifier.GetScheduledToastNotifications())
            {
                if (scheduled.Group != Group) continue;
                // Unchanged ones stay; anything finished, deleted, moved or renamed is taken back.
                if (wanted.TryGetValue(scheduled.Tag, out var item) && ReminderCoordinator.SameSecond(scheduled.DeliveryTime, item.Reminder.At) &&
                    scheduled.Content.GetXml() == Load(item.Xml).GetXml())
                {
                    wanted.Remove(scheduled.Tag);
                    _scheduled.Add(Launch(item.Reminder));
                }
                else
                {
                    _scheduled.Remove(scheduled.Content.DocumentElement.GetAttribute("launch"));
                    notifier.RemoveFromSchedule(scheduled);
                }
            }
            foreach (var (tag, item) in wanted)
            {
                // Windows takes only a time ahead; one due this very moment goes a second later.
                var soonest = DateTimeOffset.UtcNow.AddSeconds(1);
                notifier.AddToSchedule(new ScheduledToastNotification(Load(item.Xml),
                    item.Reminder.At > soonest ? item.Reminder.At : soonest) { Tag = tag, Group = Group });
                _scheduled.Add(Launch(item.Reminder));
            }
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.TraceWarning("Could not schedule reminder notifications: {0}", exception.Message);
        }
        return Task.CompletedTask;
    }

    // Windows shows it from its schedule: only one that was in the schedule counts, and only while
    // notifications are allowed for Openza.
    public Task<bool> ShowAsync(PendingReminder due)
    {
        try
        {
            return Task.FromResult(_scheduled.Contains(Launch(due)) &&
                ToastNotificationManager.CreateToastNotifier().Setting == NotificationSetting.Enabled);
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.TraceWarning("Could not read the notification setting: {0}", exception.Message);
            return Task.FromResult(false);
        }
    }

    // Windows lists a delivered notification until the person clears it; a cleared one cannot be told
    // apart from one Windows never showed.
    public Task<bool> WasShownAsync(PendingReminder reminder)
    {
        try
        {
            var launch = Launch(reminder);
            return Task.FromResult(ToastNotificationManager.History.GetHistory().Any(shown =>
                shown.Group == Group && shown.Content.DocumentElement.GetAttribute("launch") == launch));
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.TraceWarning("Could not read shown notifications: {0}", exception.Message);
            return Task.FromResult(false);
        }
    }

    public Task KeepOnlyAsync(IReadOnlyList<PendingReminder> waiting)
    {
        try
        {
            // The launch text names the task and the time, so a moved reminder's old notification goes too.
            var keep = waiting.Select(Launch)
                .ToHashSet(StringComparer.Ordinal);
            var history = ToastNotificationManager.History;
            foreach (var shown in history.GetHistory())
                if (shown.Group == Group && !keep.Contains(shown.Content.DocumentElement.GetAttribute("launch")))
                    history.Remove(shown.Tag, Group);
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.TraceWarning("Could not tidy reminder notifications: {0}", exception.Message);
        }
        return Task.CompletedTask;
    }

    private static string Launch(PendingReminder reminder) =>
        ReminderNotificationContent.Arguments(ReminderActionKind.Open, reminder.TaskId, reminder.At);

    private static XmlDocument Load(string xml)
    {
        var document = new XmlDocument();
        document.LoadXml(xml);
        return document;
    }

    private void OnReceived()
    {
        while (ReminderActivations.TryTake() is { } action) Acted?.Invoke(action);
    }

    public void Dispose() => ReminderActivations.Received -= OnReceived;
}
#endif
