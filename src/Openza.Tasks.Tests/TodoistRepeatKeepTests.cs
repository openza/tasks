using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.Sync;

namespace Openza.Tasks.Tests;

/// <summary>"Keep in Openza" on a task that repeats in Todoist keeps it repeating.</summary>
public sealed class TodoistRepeatKeepTests : IDisposable
{
    private static readonly DateOnly Wednesday = new(2027, 1, 13);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "openza-todoist-repeat-keep", Guid.NewGuid().ToString("N"));
    private readonly FakeTodoist _todoist = new();

    public void Dispose() => TestDirectory.Delete(_directory);

    [Theory]
    [InlineData("every day", "openza-repeat/1;FREQ=DAILY")]
    [InlineData("daily", "openza-repeat/1;FREQ=DAILY")]
    [InlineData("Every 3 days", "openza-repeat/1;FREQ=DAILY;INTERVAL=3")]
    [InlineData("every other day", "openza-repeat/1;FREQ=DAILY;INTERVAL=2")]
    [InlineData("every day at 9am", "openza-repeat/1;FREQ=DAILY")]
    [InlineData("every day at 18:30", "openza-repeat/1;FREQ=DAILY")]
    [InlineData("every week", "openza-repeat/1;FREQ=WEEKLY;BYDAY=WE")]
    [InlineData("weekly", "openza-repeat/1;FREQ=WEEKLY;BYDAY=WE")]
    [InlineData("every 2 weeks", "openza-repeat/1;FREQ=WEEKLY;INTERVAL=2;BYDAY=WE")]
    [InlineData("every monday", "openza-repeat/1;FREQ=WEEKLY;BYDAY=MO")]
    [InlineData("every other fri", "openza-repeat/1;FREQ=WEEKLY;INTERVAL=2;BYDAY=FR")]
    [InlineData("every mon, wed and fri", "openza-repeat/1;FREQ=WEEKLY;BYDAY=MO,WE,FR")]
    [InlineData("every weekday", "openza-repeat/1;FREQ=WEEKLY;BYDAY=MO,TU,WE,TH,FR")]
    [InlineData("every workday", "openza-repeat/1;FREQ=WEEKLY;BYDAY=MO,TU,WE,TH,FR")]
    [InlineData("every weekend", "openza-repeat/1;FREQ=WEEKLY;BYDAY=SA,SU")]
    [InlineData("every month", "openza-repeat/1;FREQ=MONTHLY;BYMONTHDAY=13")]
    [InlineData("every 3 months", "openza-repeat/1;FREQ=MONTHLY;INTERVAL=3;BYMONTHDAY=13")]
    [InlineData("every 15th", "openza-repeat/1;FREQ=MONTHLY;BYMONTHDAY=15")]
    [InlineData("every last day", "openza-repeat/1;FREQ=MONTHLY;BYMONTHDAY=31")]
    [InlineData("every 3rd friday", "openza-repeat/1;FREQ=MONTHLY;BYDAY=FR;BYSETPOS=3")]
    [InlineData("every last monday", "openza-repeat/1;FREQ=MONTHLY;BYDAY=MO;BYSETPOS=-1")]
    [InlineData("every year", "openza-repeat/1;FREQ=YEARLY;BYMONTH=1;BYMONTHDAY=13")]
    [InlineData("every jan 27", "openza-repeat/1;FREQ=YEARLY;BYMONTH=1;BYMONTHDAY=27")]
    [InlineData("every 4 july", "openza-repeat/1;FREQ=YEARLY;BYMONTH=7;BYMONTHDAY=4")]
    [InlineData("every! 3 days", "openza-repeat/1;FREQ=DAILY;INTERVAL=3;MODE=AFTER")]
    [InlineData("every! week", "openza-repeat/1;FREQ=WEEKLY;MODE=AFTER")]
    [InlineData("after 2 months", "openza-repeat/1;FREQ=MONTHLY;INTERVAL=2;MODE=AFTER")]
    [InlineData("every day starting jan 1", "openza-repeat/1;FREQ=DAILY")]
    [InlineData("every monday until mar 1", "openza-repeat/1;FREQ=WEEKLY;BYDAY=MO;UNTIL=2027-03-01")]
    [InlineData("every day until 2027-02-01", "openza-repeat/1;FREQ=DAILY;UNTIL=2027-02-01")]
    public void Common_Todoist_repeats_read_as_Openza_repeats(string todoist, string expected)
    {
        Assert.True(TodoistRepeatTranslator.TryTranslate(todoist, Wednesday, out var rule));
        Assert.Equal(expected, rule.ToString());
    }

    [Theory]
    [InlineData("every 3rd workday")]
    [InlineData("every 5th monday")]
    [InlineData("every day for 3 weeks")]
    [InlineData("every monday until someday")]
    [InlineData("every! monday")]
    [InlineData("cada semana")]
    [InlineData("every 1000 days")]
    [InlineData("every 32nd")]
    [InlineData("recurring")]
    [InlineData("")]
    public void Unusual_repeats_are_not_guessed(string todoist) =>
        Assert.False(TodoistRepeatTranslator.TryTranslate(todoist, Wednesday, out _));

    [Fact]
    public void Repeats_that_follow_the_date_need_one() =>
        Assert.False(TodoistRepeatTranslator.TryTranslate("every week", null, out _));

    [Fact]
    public async Task Keeping_a_task_that_repeats_in_Todoist_keeps_it_repeating()
    {
        var (store, service, task) = await MissingAsync("every monday", "2027-01-18");
        Assert.Equal("every monday", task.SourceRecurrenceRule);

        var kept = Assert.IsType<KeptMissingTask>(await service.KeepMissingProviderTaskWithRepeatAsync(task.Id));

        Assert.Null(kept.RepeatNotKept);
        Assert.Equal("Every Monday", kept.Repeat!.Describe());
        var local = (await store.GetTaskAsync(task.Id))!;
        Assert.False(local.HasProviderSource);
        Assert.Equal("openza-repeat/1;FREQ=WEEKLY;BYDAY=MO", local.RecurrenceRule);
        Assert.Equal(new DateOnly(2027, 1, 18), local.PlannedOn);
        Assert.True(TaskApplicationService.HasOpenzaRepeat(local));
        Assert.Empty(await store.GetMissingProviderTasksAsync());

        // Finishing it makes the next round, as for any Openza repeat.
        await service.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = local.Id,
            ExpectedRevision = local.Revision,
            Completed = OptionalValue<bool>.Set(true),
        });
        var next = (await store.GetTaskAsync(TaskApplicationService.NextRoundId(local.Id)))!;
        Assert.True(next.IsOpen);
        Assert.Equal("Synthetic one", next.Title);
        Assert.Equal(DayOfWeek.Monday, next.PlannedOn!.Value.DayOfWeek);
        Assert.True(next.PlannedOn > local.PlannedOn);
    }

    [Fact]
    public async Task A_repeat_Openza_cannot_read_is_reported_instead_of_dropped_silently()
    {
        var (store, service, task) = await MissingAsync("every 3rd workday", "2027-01-18");

        var kept = Assert.IsType<KeptMissingTask>(await service.KeepMissingProviderTaskWithRepeatAsync(task.Id));

        Assert.Null(kept.Repeat);
        Assert.Equal("every 3rd workday", kept.RepeatNotKept);
        var local = (await store.GetTaskAsync(task.Id))!;
        Assert.False(local.HasProviderSource);
        Assert.Null(local.EffectiveRecurrenceRule);
        Assert.Equal(new DateOnly(2027, 1, 18), local.PlannedOn);
    }

    [Fact]
    public async Task A_task_without_a_repeat_is_kept_as_before()
    {
        var (store, service, task) = await MissingAsync(null, "2027-01-18");

        var kept = Assert.IsType<KeptMissingTask>(await service.KeepMissingProviderTaskWithRepeatAsync(task.Id));

        Assert.Equal((null, null), (kept.Repeat, kept.RepeatNotKept));
        Assert.Null((await store.GetTaskAsync(task.Id))!.RecurrenceRule);
    }

    [Fact]
    public async Task Deleting_a_missing_repeating_task_does_not_make_a_repeat_first()
    {
        var (store, service, task) = await MissingAsync("every day", "2027-01-18");

        Assert.True(await service.DeleteMissingProviderTaskAsync(task.Id));

        Assert.Null(await store.GetTaskAsync(TaskApplicationService.NextRoundId(task.Id)));
        Assert.Empty(await store.GetMissingProviderTasksAsync());
    }

    private async Task<(SqliteTaskStore Store, TaskApplicationService Service, TaskItem Task)> MissingAsync(string? repeats, string due)
    {
        Directory.CreateDirectory(_directory);
        var store = new SqliteTaskStore(Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".db"));
        await store.InitializeAsync();
        var item = _todoist.Add("one", "Synthetic one");
        item.DueDate = due;
        item.Repeats = repeats;
        await SyncAsync(store);
        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist));
        var task = (await store.AdoptProviderSourceItemAsync(source.Id))!;
        _todoist.Add("one", "Synthetic one").Deleted = true;
        await SyncAsync(store);
        Assert.Single(await store.GetMissingProviderTasksAsync());
        return (store, new TaskApplicationService(store), (await store.GetTaskAsync(task.Id))!);
    }

    private async Task SyncAsync(SqliteTaskStore store)
    {
        var summary = await new TaskSyncEngine(store).SyncAsync(_todoist.Provider);
        Assert.True(summary.Success, summary.Error);
    }
}
