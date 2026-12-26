using Openza.Tasks.Core.Data;

namespace Openza.Tasks.Desktop.Services.Reminders;

/// <summary>
/// Keeps notifications in step with the reminders in the database. A reminder is notified once, at its
/// time; only one that never gave a notification waits as one quiet line in the app.
/// </summary>
public sealed class ReminderCoordinator(SqliteTaskStore store, IReminderNotifier notifier, Func<bool> enabled,
    Func<DateTimeOffset>? clock = null)
{
    /// <summary>Later than this the computer was asleep or Openza was not there: no notification.</summary>
    public static readonly TimeSpan OnTime = TimeSpan.FromMinutes(5);
    private const int ScheduleLimit = 500;
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly DateTimeOffset _started = (clock ?? (() => DateTimeOffset.UtcNow))();
    private readonly HashSet<(string, DateTimeOffset)> _upcoming = [];
    // Kept as well as the database marker, so a failed write does not notify a second time.
    private readonly HashSet<(string, DateTimeOffset)> _notified = [];
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Reminders that passed without a notification and have not been opened or dismissed.</summary>
    public IReadOnlyList<PendingReminder> Earlier { get; private set; } = [];

    public async Task RefreshAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var now = _clock();
            await store.SettleRemindersOfFinishedTasksAsync(now).ConfigureAwait(false);
            IReadOnlyList<PendingReminder> waiting = enabled()
                ? await store.ListPendingRemindersAsync().ConfigureAwait(false) : [];
            var earlier = new List<PendingReminder>();
            foreach (var reminder in waiting.Where(item => item.At <= now))
            {
                if (reminder.Shown) continue;
                var key = (reminder.TaskId, reminder.At);
                var shown = _notified.Contains(key) || await notifier.WasShownAsync(reminder).ConfigureAwait(false);
                // Due while Openza was watching: either it was waiting for this time, or it fell due
                // since Openza started, and the computer did not sleep past it.
                if (!shown && now - reminder.At <= OnTime && (_upcoming.Contains(key) || reminder.At > _started))
                {
                    shown = await notifier.ShowAsync(reminder).ConfigureAwait(false);
                    // Not delivered: the next refresh tries again.
                    if (!shown) _upcoming.Add(key);
                }
                if (shown)
                {
                    _notified.Add(key);
                    await store.MarkReminderShownAsync(reminder.TaskId, reminder.At).ConfigureAwait(false);
                }
                else earlier.Add(reminder);
            }
            var upcoming = waiting.Where(item => item.At > now).Take(ScheduleLimit).ToArray();
            _upcoming.IntersectWith(earlier.Select(item => (item.TaskId, item.At)));
            _upcoming.UnionWith(upcoming.Select(item => (item.TaskId, item.At)));
            if (notifier.ShowsWhenClosed) await notifier.ScheduleAsync(upcoming).ConfigureAwait(false);
            await notifier.KeepOnlyAsync(waiting).ConfigureAwait(false);
            Earlier = earlier;
        }
        finally { _gate.Release(); }
    }

    /// <summary>The person has seen this reminder: opened it or dismissed its line.</summary>
    public async Task DismissAsync(string taskId, DateTimeOffset at)
    {
        await store.MarkReminderHandledAsync(taskId, at).ConfigureAwait(false);
        await RefreshAsync().ConfigureAwait(false);
    }

    /// <summary>Opening a task whose reminder has passed counts as seeing it.</summary>
    public async Task TaskOpenedAsync(string taskId)
    {
        if (Earlier.FirstOrDefault(item => item.TaskId == taskId) is { } reminder)
            await DismissAsync(reminder.TaskId, reminder.At).ConfigureAwait(false);
    }

    /// <summary>
    /// Moves the reminder on. Does nothing when the task was finished, deleted or given another time
    /// since the notification was shown.
    /// </summary>
    public async Task SnoozeAsync(string taskId, DateTimeOffset at, string? choice)
    {
        if (ReminderSnooze.Until(choice, _clock()) is { } until &&
            (await store.ListPendingRemindersAsync().ConfigureAwait(false))
                .FirstOrDefault(item => item.TaskId == taskId && SameSecond(item.At, at)) is { } waiting)
            await store.TryReplaceTaskReminderAsync(taskId, waiting.At, until).ConfigureAwait(false);
        await RefreshAsync().ConfigureAwait(false);
    }

    public static bool SameSecond(DateTimeOffset first, DateTimeOffset second) =>
        first.ToUnixTimeSeconds() == second.ToUnixTimeSeconds();
}
