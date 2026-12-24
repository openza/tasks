using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.Sync;

namespace Openza.Tasks.Tests;

/// <summary>Openza repeats on tasks that Todoist completed or lost, without Personal Cloud.</summary>
public sealed class RepeatingTodoistTaskTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "openza-repeating-todoist", Guid.NewGuid().ToString("N"));
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.Now);
    private readonly FakeTodoist _todoist = new();

    [Fact]
    public async Task Completion_in_Todoist_makes_no_Openza_round_even_when_the_task_carries_an_Openza_rule()
    {
        var (store, service, task) = await AdoptAsync(repeats: null);
        await store.UpsertTaskAsync(task with { RecurrenceRule = RepeatRule.Daily().ToString() });
        Assert.False(TaskApplicationService.HasOpenzaRepeat((await store.GetTaskAsync(task.Id))!));
        _todoist.Items["one"].CompletedAt = DateTimeOffset.UtcNow;

        for (var pass = 0; pass < 2; pass++) await SyncAsync(store);

        var done = Assert.Single(await AllAsync(store));
        Assert.True(done.IsCompleted);
        Assert.Equal(RepeatRule.Daily().ToString(), done.RecurrenceRule);

        // Reopened in Todoist: the same task is open again, and still the only one.
        await Task.Delay(20);
        _todoist.Items["one"].CompletedAt = null;
        await SyncAsync(store);
        Assert.True(Assert.Single(await AllAsync(store)).IsOpen);
        Assert.Empty(_todoist.Writes);
        Assert.NotNull(service);
    }

    [Fact]
    public async Task Keeping_a_Todoist_repeat_ends_its_repeat_and_the_task_can_then_repeat_in_Openza()
    {
        var (store, service, task) = await AdoptAsync("every day");
        Assert.Equal("every day", task.EffectiveRecurrenceRule);
        _todoist.Items["one"].Deleted = true;
        await SyncAsync(store);

        var kept = (await service.KeepMissingProviderTaskAsync(task.Id))!;

        Assert.True(string.IsNullOrEmpty(kept.EffectiveRecurrenceRule));
        Assert.Contains("recurrenceRule", TaskFieldCapabilities.EditableFields(kept));
        await service.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = task.Id, PlannedOn = OptionalValue<DateOnly?>.Set(Today), RecurrenceRule = OptionalValue<string?>.Set(RepeatRule.Daily().ToString()),
        });
        await service.SetCompletedAsync(task.Id, true);
        await SyncAsync(store);
        var next = Assert.Single(await AllAsync(store), item => item.IsOpen);
        Assert.Equal((TaskApplicationService.NextRoundId(task.Id), (DateOnly?)Today.AddDays(1)), (next.Id, next.PlannedOn));

        await service.SetCompletedAsync(task.Id, false);
        Assert.Equal(task.Id, Assert.Single(await AllAsync(store)).Id);
        Assert.Empty(_todoist.Writes);
    }

    [Fact]
    public async Task Undo_of_a_deleted_kept_task_brings_back_its_Openza_repeat_without_another_round()
    {
        var (store, service, task) = await AdoptAsync("every day");
        _todoist.Items["one"].Deleted = true;
        await SyncAsync(store);
        await service.KeepMissingProviderTaskAsync(task.Id);
        var repeating = await service.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = task.Id, PlannedOn = OptionalValue<DateOnly?>.Set(Today), RecurrenceRule = OptionalValue<string?>.Set(RepeatRule.Daily().ToString()),
        });

        await service.DeleteTaskFromSnapshotAsync(repeating);
        Assert.Empty(await AllAsync(store));
        await service.RestoreRecentlyDeletedTaskAsync(task.Id);
        await SyncAsync(store);

        var restored = Assert.Single(await AllAsync(store));
        Assert.Equal((task.Id, repeating.RecurrenceRule, repeating.PlannedOn), (restored.Id, restored.RecurrenceRule, restored.PlannedOn));
        await service.SetCompletedAsync(task.Id, true);
        Assert.Equal(TaskApplicationService.NextRoundId(task.Id), Assert.Single(await AllAsync(store), item => item.IsOpen).Id);
        Assert.Empty(_todoist.Writes);
    }

    private async Task<(SqliteTaskStore Store, TaskApplicationService Service, TaskItem Task)> AdoptAsync(string? repeats)
    {
        Directory.CreateDirectory(_directory);
        var store = new SqliteTaskStore(Path.Combine(_directory, "tasks.db"));
        await store.InitializeAsync();
        await store.SetIntegrationConfiguredAsync(IntegrationIds.Todoist, true);
        var item = _todoist.Add("one", "Synthetic");
        if (repeats is not null) { item.Repeats = repeats; item.DueDate = Today.ToString("yyyy-MM-dd"); }
        await SyncAsync(store);
        var adopted = await store.AdoptProviderSourceItemAsync(Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist)).Id);
        return (store, new TaskApplicationService(store), (await store.GetTaskAsync(adopted!.Id))!);
    }

    private async Task SyncAsync(SqliteTaskStore store) => Assert.True((await new TaskSyncEngine(store).SyncAsync(_todoist.Provider)).Success);

    private static Task<IReadOnlyList<TaskItem>> AllAsync(SqliteTaskStore store) => store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All });

    public void Dispose() => TestDirectory.Delete(_directory);
}
