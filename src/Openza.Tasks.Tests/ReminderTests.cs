using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Desktop.Services.Reminders;

namespace Openza.Tasks.Tests;

public sealed class ReminderTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "openza-reminder-tests", Guid.NewGuid().ToString("N"));
    private DateTimeOffset _now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60 * 60);

    [Fact]
    public async Task A_reminder_is_shown_once_at_its_time()
    {
        var (store, service) = await CreateAsync();
        var (coordinator, notifier) = Coordinator(store);
        var at = _now.AddHours(1);
        var task = await RemindAsync(store, service, at);
        await coordinator.RefreshAsync();
        Assert.Empty(notifier.Shown);

        _now = at.AddSeconds(5);
        await coordinator.RefreshAsync();
        await coordinator.RefreshAsync();

        Assert.Equal(task.Id, Assert.Single(notifier.Shown).TaskId);
        Assert.Empty(coordinator.Earlier);
    }

    [Fact]
    public async Task A_system_schedule_gets_what_is_still_ahead_and_nothing_is_shown_twice()
    {
        var (store, service) = await CreateAsync();
        var (coordinator, notifier) = Coordinator(store, showsWhenClosed: true);
        var at = _now.AddHours(1);
        var task = await RemindAsync(store, service, at);

        await coordinator.RefreshAsync();
        Assert.Equal(task.Id, Assert.Single(notifier.Scheduled).TaskId);
        _now = at.AddSeconds(5);
        await coordinator.RefreshAsync();

        Assert.Empty(notifier.Shown);
        Assert.Empty(notifier.Scheduled);
        Assert.Single(notifier.Waiting);
    }

    [Fact]
    public async Task A_missed_reminder_waits_as_a_line_until_it_is_seen()
    {
        var (store, service) = await CreateAsync();
        var at = _now.AddHours(1);
        var task = await RemindAsync(store, service, at);
        _now = at.AddHours(3);
        var (coordinator, notifier) = Coordinator(store);

        await coordinator.RefreshAsync();
        Assert.Empty(notifier.Shown);
        Assert.Equal(task.Id, Assert.Single(coordinator.Earlier).TaskId);
        await coordinator.TaskOpenedAsync(task.Id);

        Assert.Empty(coordinator.Earlier);
        Assert.Empty(await store.ListPendingRemindersAsync());
        Assert.NotNull((await store.GetTaskAsync(task.Id))!.ReminderAt);
    }

    [Fact]
    public async Task A_time_already_past_when_set_is_not_announced()
    {
        var (store, service) = await CreateAsync();
        await RemindAsync(store, service, _now.AddHours(-1));

        Assert.Empty(await store.ListPendingRemindersAsync());
    }

    [Fact]
    public async Task A_notification_that_could_not_be_shown_is_tried_again()
    {
        var (store, service) = await CreateAsync();
        var (coordinator, notifier) = Coordinator(store);
        var at = _now.AddHours(1);
        await RemindAsync(store, service, at);
        await coordinator.RefreshAsync();
        notifier.Fails = true;
        _now = at.AddSeconds(5);
        await coordinator.RefreshAsync();
        Assert.Single(coordinator.Earlier);

        notifier.Fails = false;
        _now = at.AddSeconds(15);
        await coordinator.RefreshAsync();

        Assert.Single(notifier.Shown);
        Assert.Empty(coordinator.Earlier);
    }

    [Fact]
    public async Task A_past_time_saved_together_with_other_edits_is_not_announced()
    {
        var (store, service) = await CreateAsync();
        var task = await service.CreateTaskAsync(new CreateTaskRequest { Title = "Call Sam" });

        await service.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = task.Id, Notes = OptionalValue<string?>.Set("Today"),
            ReminderAt = OptionalValue<DateTimeOffset?>.Set(_now.AddHours(-1)),
        });

        Assert.Empty(await store.ListPendingRemindersAsync());
    }

    [Fact]
    public async Task A_notified_reminder_does_not_come_back_as_a_line_after_a_restart()
    {
        var (store, service) = await CreateAsync();
        var (first, _) = Coordinator(store);
        var at = _now.AddHours(1);
        await RemindAsync(store, service, at);
        await first.RefreshAsync();
        _now = at.AddSeconds(5);
        await first.RefreshAsync();

        _now = at.AddHours(2);
        var (second, notifier) = Coordinator(store);
        await second.RefreshAsync();

        Assert.Empty(second.Earlier);
        Assert.Empty(notifier.Shown);
        Assert.Single(await store.ListPendingRemindersAsync());
    }

    [Fact]
    public async Task A_reminder_the_system_showed_while_closed_is_not_listed()
    {
        var (store, service) = await CreateAsync();
        var task = await service.CreateTaskAsync(new CreateTaskRequest { Title = "Call Sam" });
        var at = _now.AddHours(1);
        await service.UpdateTaskAsync(new UpdateTaskRequest { TaskId = task.Id, ReminderAt = OptionalValue<DateTimeOffset?>.Set(at) });
        _now = at.AddHours(3);
        var (coordinator, notifier) = Coordinator(store);
        notifier.ShownBySystem.Add(task.Id);

        await coordinator.RefreshAsync();

        Assert.Empty(coordinator.Earlier);
        Assert.True(Assert.Single(await store.ListPendingRemindersAsync()).Shown);
    }

    [Fact]
    public async Task A_downloaded_reminder_nobody_answered_stays_waiting_after_its_time()
    {
        var (store, service) = await CreateAsync();
        var task = await service.CreateTaskAsync(new CreateTaskRequest { Title = "Call Sam" });
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={store.DatabasePath};Pooling=False");
        await connection.OpenAsync();
        using var record = System.Text.Json.JsonDocument.Parse("""{"reminderAt":"2020-01-01T09:00:00.000Z","reminderHandledAt":null}""");

        await SqliteTaskStore.ApplyCloudReminderAsync(connection, "instance_test", task.Id, record.RootElement, CancellationToken.None);

        Assert.Single(await store.ListPendingRemindersAsync());
    }

    [Fact]
    public async Task A_marker_that_cannot_be_saved_does_not_notify_twice()
    {
        var (store, service) = await CreateAsync();
        var (coordinator, notifier) = Coordinator(store);
        var at = _now.AddHours(1);
        await RemindAsync(store, service, at);
        await coordinator.RefreshAsync();
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={store.DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = "CREATE TRIGGER no_marker BEFORE UPDATE OF reminder_shown_at ON tasks BEGIN SELECT RAISE(ABORT, 'no'); END";
            await command.ExecuteNonQueryAsync();
        }
        _now = at.AddSeconds(5);
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(coordinator.RefreshAsync);
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(coordinator.RefreshAsync);

        Assert.Single(notifier.Shown);
    }

    [Fact]
    public async Task Finishing_and_deleting_cancel_and_taking_it_back_arms_it_again()
    {
        var (store, service) = await CreateAsync();
        var (coordinator, notifier) = Coordinator(store, showsWhenClosed: true);
        var task = await RemindAsync(store, service, _now.AddHours(1));

        await service.SetCompletedAsync(task.Id, true);
        await coordinator.RefreshAsync();
        Assert.Empty(notifier.Scheduled);
        await service.SetCompletedAsync(task.Id, false);
        await coordinator.RefreshAsync();
        Assert.Single(notifier.Scheduled);

        await service.DeleteTaskAsync(task.Id);
        await coordinator.RefreshAsync();
        Assert.Empty(notifier.Scheduled);
        await service.RestoreRecentlyDeletedTaskAsync(task.Id);
        await coordinator.RefreshAsync();
        Assert.Single(notifier.Scheduled);
    }

    [Fact]
    public async Task A_reminder_that_passed_while_its_task_was_finished_stays_quiet()
    {
        var (store, service) = await CreateAsync();
        var (coordinator, notifier) = Coordinator(store);
        var at = _now.AddHours(1);
        var task = await RemindAsync(store, service, at);
        await service.SetCompletedAsync(task.Id, true);
        _now = at.AddHours(1);
        await coordinator.RefreshAsync();

        await service.SetCompletedAsync(task.Id, false);
        await coordinator.RefreshAsync();

        Assert.Empty(notifier.Shown);
        Assert.Empty(coordinator.Earlier);
    }

    [Fact]
    public async Task Snooze_moves_the_reminder_and_ignores_an_outdated_notification()
    {
        var (store, service) = await CreateAsync();
        var (coordinator, notifier) = Coordinator(store);
        var at = _now.AddHours(1);
        var task = await RemindAsync(store, service, at);
        _now = at;
        await coordinator.RefreshAsync();

        await coordinator.SnoozeAsync(task.Id, at, ReminderSnooze.Hour);
        Assert.Equal(at.AddHours(1), (await store.GetTaskAsync(task.Id))!.ReminderAt);
        await coordinator.SnoozeAsync(task.Id, at, ReminderSnooze.ThreeHours);
        Assert.Equal(at.AddHours(1), (await store.GetTaskAsync(task.Id))!.ReminderAt);

        _now = at.AddHours(1);
        await coordinator.RefreshAsync();
        Assert.Equal(2, notifier.Shown.Count);
    }

    [Fact]
    public async Task Switched_off_means_no_notification_and_no_line()
    {
        var (store, service) = await CreateAsync();
        var at = _now.AddHours(1);
        await RemindAsync(store, service, at);
        _now = at.AddHours(2);
        var notifier = new FakeNotifier(false);
        var coordinator = new ReminderCoordinator(store, notifier, () => false, () => _now);

        await coordinator.RefreshAsync();

        Assert.Empty(notifier.Shown);
        Assert.Empty(coordinator.Earlier);
    }

    [Fact]
    public async Task The_next_round_keeps_the_time_of_day_on_the_new_date()
    {
        var (store, service) = await CreateAsync();
        var today = DateOnly.FromDateTime(DateTime.Now);
        var at = ReminderSnooze.At(today.AddDays(1).ToDateTime(new TimeOnly(9, 30)), TimeZoneInfo.Local);
        var task = await service.CreateTaskAsync(new CreateTaskRequest { Title = "Water the plants", PlannedOn = today.AddDays(1) });
        await service.UpdateTaskAsync(new UpdateTaskRequest { TaskId = task.Id, RecurrenceRule = OptionalValue<string?>.Set(RepeatRule.Daily(2).ToString()) });
        Assert.True(await store.TrySetTaskReminderAsync(task.Id, at));

        await service.SetCompletedAsync(task.Id, true);

        var next = (await store.GetTaskAsync(TaskApplicationService.NextRoundId(task.Id)))!;
        var local = next.ReminderAt!.Value.ToLocalTime();
        Assert.Equal(today.AddDays(3), DateOnly.FromDateTime(local.DateTime));
        Assert.Equal(new TimeOnly(9, 30), TimeOnly.FromDateTime(local.DateTime));
        Assert.Equal(next.Id, Assert.Single(await store.ListPendingRemindersAsync()).TaskId);

        // Taking the completion back removes the untouched next round, reminder and all.
        await service.SetCompletedAsync(task.Id, false);
        Assert.Null(await store.GetTaskAsync(next.Id));
    }

    [Fact]
    public void Snooze_choices()
    {
        var zone = TimeZoneInfo.Utc;
        var now = new DateTimeOffset(2026, 3, 4, 23, 50, 30, TimeSpan.Zero);
        Assert.Equal(new DateTimeOffset(2026, 3, 5, 0, 5, 0, TimeSpan.Zero), ReminderSnooze.Until("15m", now, zone));
        Assert.Equal(new DateTimeOffset(2026, 3, 5, 9, 0, 0, TimeSpan.Zero), ReminderSnooze.Until("tomorrow", now, zone));
        Assert.Null(ReminderSnooze.Until("never", now, zone));
    }

    [Fact]
    public void The_notification_carries_the_task_and_reads_the_answer_back()
    {
        var at = new DateTimeOffset(2026, 3, 4, 9, 30, 0, TimeSpan.Zero);
        var reminder = new PendingReminder("task;=1", "Call <Sam> & co\u0001", at, "Home");

        var xml = XElement.Parse(ReminderNotificationContent.ToastXml(reminder, TimeZoneInfo.Utc));

        Assert.Equal(["Call <Sam> & co", "Reminder · 09:30 · Home"], xml.Descendants("text").Select(item => item.Value));
        var snooze = xml.Descendants("action").First().Attribute("arguments")!.Value;
        Assert.Equal(new ReminderAction("task;=1", at, ReminderActionKind.Snooze, "1h"), ReminderNotificationContent.Parse(snooze, "1h"));
        Assert.Equal(new ReminderAction("task;=1", at, ReminderActionKind.Open),
            ReminderNotificationContent.Parse(xml.Attribute("launch")!.Value, "1h"));
        Assert.Null(ReminderNotificationContent.Parse("action=delete;at=1;task=x", null));
        Assert.Null(ReminderNotificationContent.Parse("nonsense", null));
        Assert.Equal(32, ReminderNotificationContent.Tag(reminder.TaskId).Length);
    }

    private static async Task<TaskItem> RemindAsync(SqliteTaskStore store, TaskApplicationService service, DateTimeOffset at)
    {
        var task = await service.CreateTaskAsync(new CreateTaskRequest { Title = "Call Sam" });
        Assert.True(await store.TrySetTaskReminderAsync(task.Id, at));
        return task;
    }

    private (ReminderCoordinator, FakeNotifier) Coordinator(SqliteTaskStore store, bool showsWhenClosed = false)
    {
        var notifier = new FakeNotifier(showsWhenClosed);
        return (new ReminderCoordinator(store, notifier, () => true, () => _now), notifier);
    }

    private async Task<(SqliteTaskStore, TaskApplicationService)> CreateAsync()
    {
        Directory.CreateDirectory(_directory);
        var store = new SqliteTaskStore(Path.Combine(_directory, "tasks.db"));
        await store.InitializeAsync();
        return (store, new TaskApplicationService(store));
    }

    [Theory]
    [InlineData(false, "----AppNotificationActivated:", true)]
    [InlineData(true, "----AppNotificationActivated:", false)]
    [InlineData(false, "-Embedding", false)]
    public void A_notification_start_is_not_read_when_answers_cannot_be_received(bool registered, string argument, bool unreadable) =>
        Assert.Equal(unreadable, ReminderActivations.CannotReadLaunch(registered, [argument]));

    private sealed class FakeNotifier(bool showsWhenClosed) : IReminderNotifier
    {
        public bool ShowsWhenClosed => showsWhenClosed;
        public List<PendingReminder> Shown { get; } = [];
        public IReadOnlyList<PendingReminder> Scheduled { get; private set; } = [];
        public IReadOnlyList<PendingReminder> Waiting { get; private set; } = [];
        public event Action<ReminderAction>? Acted { add { } remove { } }
        public Task ScheduleAsync(IReadOnlyList<PendingReminder> upcoming) { Scheduled = upcoming; return Task.CompletedTask; }
        public bool Fails { get; set; }
        public HashSet<string> ShownBySystem { get; } = [];
        public Task<bool> WasShownAsync(PendingReminder reminder) => Task.FromResult(ShownBySystem.Contains(reminder.TaskId));
        public Task<bool> ShowAsync(PendingReminder due) { // A notifier with a system schedule only confirms; the system does the showing.
            if (!Fails && !ShowsWhenClosed) Shown.Add(due); return Task.FromResult(!Fails); }
        public Task KeepOnlyAsync(IReadOnlyList<PendingReminder> waiting) { Waiting = waiting; return Task.CompletedTask; }
        public void Dispose() { }
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}
