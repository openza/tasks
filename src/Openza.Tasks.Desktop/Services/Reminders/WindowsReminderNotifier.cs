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
                    wanted.Remove(scheduled.Tag);
                else notifier.RemoveFromSchedule(scheduled);
            }
            foreach (var (tag, item) in wanted)
            {
                if (item.Reminder.At <= DateTimeOffset.UtcNow.AddSeconds(2)) continue;
                notifier.AddToSchedule(new ScheduledToastNotification(Load(item.Xml), item.Reminder.At) { Tag = tag, Group = Group });
            }
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.TraceWarning("Could not schedule reminder notifications: {0}", exception.Message);
        }
        return Task.CompletedTask;
    }

    public Task ShowAsync(PendingReminder due) => Task.CompletedTask;

    public Task KeepOnlyAsync(IReadOnlyList<PendingReminder> waiting)
    {
        try
        {
            var keep = waiting.Select(item => ReminderNotificationContent.Tag(item.TaskId)).ToHashSet(StringComparer.Ordinal);
            var history = ToastNotificationManager.History;
            foreach (var shown in history.GetHistory())
                if (shown.Group == Group && !keep.Contains(shown.Tag))
                    history.Remove(shown.Tag, Group);
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.TraceWarning("Could not tidy reminder notifications: {0}", exception.Message);
        }
        return Task.CompletedTask;
    }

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
