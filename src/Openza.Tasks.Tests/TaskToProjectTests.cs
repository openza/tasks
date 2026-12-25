using System.Text.Json;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Tests;

public sealed class TaskToProjectTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "openza-to-project-tests", Guid.NewGuid().ToString("N"));
    private const string Instance = "instance_to_project_test";
    private const string Device = "device_to_project_test";
    private static readonly DateTimeOffset Created = new(2026, 10, 1, 9, 0, 0, TimeSpan.Zero);
    private int _restorePoints;

    [Fact]
    public async Task Local_task_becomes_a_project_and_goes_to_recently_deleted()
    {
        var (store, service) = await CreateAsync();
        await store.UpsertProjectAsync(new ProjectItem { Id = "project_home", SpaceId = SpaceIds.Default, Name = "Home" });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_trip", Title = "Plan the trip", Notes = "Synthetic notes", ProjectId = "project_home", Priority = 1,
            PlannedOn = new DateOnly(2026, 11, 1), DeadlineOn = new DateOnly(2026, 11, 5),
            RecurrenceRule = "openza-repeat/1;FREQ=DAILY;INTERVAL=1", CreatedAt = Created,
            Labels = [new LabelItem { Id = "label_trip", Name = "Trip", IntegrationId = IntegrationIds.Local, SpaceId = SpaceIds.Default }],
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "item_book", ParentId = "task_trip", Title = "Book tickets", ProjectId = "project_home", WorkflowStatus = TaskWorkflowStatus.Next,
            Priority = 2, PlannedOn = new DateOnly(2026, 10, 20), DeadlineOn = new DateOnly(2026, 10, 25), Notes = "Item notes", CreatedAt = Created.AddMinutes(2),
            Labels = [new LabelItem { Id = "label_trip", Name = "Trip", IntegrationId = IntegrationIds.Local, SpaceId = SpaceIds.Default }],
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "item_pack", ParentId = "task_trip", Title = "Pack", WorkflowStatus = TaskWorkflowStatus.Waiting,
            CompletionState = TaskCompletionState.Completed, CompletedAt = Created, CreatedAt = Created.AddMinutes(1),
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "item_seat", ParentId = "item_book", Title = "Choose seats", WorkflowStatus = TaskWorkflowStatus.Someday, CreatedAt = Created.AddMinutes(3),
        });

        var result = await service.TurnTaskIntoProjectAsync("task_trip", null, RestorePointAsync);

        Assert.Equal(1, _restorePoints);
        Assert.True(result.OriginalDeleted);
        Assert.Equal("restore-point-1", result.RestorePoint);
        Assert.Equal(["item_pack", "item_book", "item_seat"], result.Plan.Moves.Select(move => move.Id));
        Assert.Empty(result.Plan.Kept);
        Assert.Equal(["date", "deadline", "repeat", "labels", "priority"], result.Plan.NotCarriedOver);
        var project = (await store.GetProjectAsync(result.ProjectId))!;
        Assert.Equal("Plan the trip", project.Name);
        Assert.Equal("Synthetic notes", project.Description);
        Assert.Equal(SpaceIds.Default, project.SpaceId);
        Assert.True(project.IsActive);

        var book = (await store.GetTaskAsync("item_book"))!;
        Assert.Equal((result.ProjectId, (string?)null, TaskWorkflowStatus.Inbox), (book.ProjectId, book.ParentId, book.WorkflowStatus));
        Assert.Equal((2, new DateOnly(2026, 10, 20), new DateOnly(2026, 10, 25), "Item notes"), (book.Priority, book.PlannedOn, book.DeadlineOn, book.Notes));
        Assert.Equal("label_trip", Assert.Single(book.Labels).Id);
        var pack = (await store.GetTaskAsync("item_pack"))!;
        Assert.Equal((result.ProjectId, (string?)null, TaskWorkflowStatus.Waiting, true), (pack.ProjectId, pack.ParentId, pack.WorkflowStatus, pack.IsCompleted));
        var seat = (await store.GetTaskAsync("item_seat"))!;
        Assert.Equal((result.ProjectId, "item_book", TaskWorkflowStatus.Someday), (seat.ProjectId, seat.ParentId, seat.WorkflowStatus));

        Assert.Null(await store.GetTaskAsync("task_trip"));
        var deleted = Assert.Single(await DeletedAsync(store));
        Assert.Equal("task_trip", deleted.Id);
        // Turn into project ends the repeat: no next round is made.
        Assert.Null(await store.GetTaskAsync(TaskApplicationService.NextRoundId("task_trip")));

        // The original can be restored from Recently deleted, without its items.
        await service.RestoreRecentlyDeletedTaskAsync("task_trip");
        Assert.Equal(result.ProjectId, (await store.GetTaskAsync("item_book"))!.ProjectId);
        Assert.Equal("project_home", (await store.GetTaskAsync("task_trip"))!.ProjectId);
    }

    [Fact]
    public async Task Todoist_linked_task_stays_linked_and_keeps_its_Todoist_subtasks()
    {
        var (store, service) = await CreateAsync();
        await store.UpsertTaskAsync(Todoist("task_todoist", "Synthetic Todoist task", null) with { DeadlineOn = new DateOnly(2026, 12, 1) });
        await store.UpsertTaskAsync(Todoist("item_todoist", "Todoist subtask", "task_todoist"));
        await store.UpsertTaskAsync(new TaskItem { Id = "item_local", ParentId = "task_todoist", Title = "Openza item", CreatedAt = Created });

        var result = await service.TurnTaskIntoProjectAsync("task_todoist", null, RestorePointAsync);

        Assert.False(result.OriginalDeleted);
        Assert.Equal(IntegrationIds.Todoist, result.Plan.LinkedTo);
        Assert.Empty(result.Plan.NotCarriedOver);
        Assert.Equal("item_local", Assert.Single(result.Plan.Moves).Id);
        Assert.Equal("item_todoist", Assert.Single(result.Plan.Kept).Id);
        var original = (await store.GetTaskAsync("task_todoist"))!;
        Assert.Equal(IntegrationIds.Todoist, original.SourceIntegrationId);
        Assert.Equal("task_todoist", (await store.GetTaskAsync("item_todoist"))!.ParentId);
        var moved = (await store.GetTaskAsync("item_local"))!;
        Assert.Equal((result.ProjectId, (string?)null, TaskWorkflowStatus.Inbox), (moved.ProjectId, moved.ParentId, moved.WorkflowStatus));
        Assert.Empty(await DeletedAsync(store));
        Assert.Empty(await store.GetPendingTaskTitleUpdatesAsync(IntegrationIds.Todoist));
        Assert.Empty(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
    }

    [Fact]
    public async Task Microsoft_linked_task_stays_and_its_copied_steps_move()
    {
        var (store, service) = await CreateAsync();
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_microsoft", Title = "Synthetic Microsoft task", SourceIntegrationId = IntegrationIds.MicrosoftToDo,
            SourceExternalId = "synthetic_ms_source", SourceProviderTaskId = "list|synthetic_ms_task", CreatedAt = Created,
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "local_step_1", ParentId = "task_microsoft", Title = "Step one", WorkflowStatus = TaskWorkflowStatus.None, CreatedAt = Created,
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "local_step_2", ParentId = "task_microsoft", Title = "Step two", WorkflowStatus = TaskWorkflowStatus.None,
            CompletionState = TaskCompletionState.Completed, CompletedAt = Created, CreatedAt = Created.AddSeconds(1),
        });

        var result = await service.TurnTaskIntoProjectAsync("task_microsoft", null, RestorePointAsync);

        Assert.False(result.OriginalDeleted);
        Assert.Empty(result.Plan.Kept);
        Assert.NotNull(await store.GetTaskAsync("task_microsoft"));
        var open = (await store.GetTaskAsync("local_step_1"))!;
        var done = (await store.GetTaskAsync("local_step_2"))!;
        Assert.Equal((result.ProjectId, (string?)null, TaskWorkflowStatus.Inbox), (open.ProjectId, open.ParentId, open.WorkflowStatus));
        Assert.Equal((result.ProjectId, (string?)null, TaskWorkflowStatus.None, true), (done.ProjectId, done.ParentId, done.WorkflowStatus, done.IsCompleted));
    }

    [Fact]
    public async Task Only_Todoist_subtasks_means_nothing_can_move_and_nothing_changes()
    {
        var (store, service) = await CreateAsync();
        await store.UpsertTaskAsync(Todoist("task_todoist", "Synthetic Todoist task", null));
        await store.UpsertTaskAsync(Todoist("item_todoist", "Todoist subtask", "task_todoist"));
        var projects = (await store.GetProjectsAsync()).Count;

        await Assert.ThrowsAsync<OperationRestrictedException>(() => service.TurnTaskIntoProjectAsync("task_todoist", null, RestorePointAsync));
        await Assert.ThrowsAsync<OperationRestrictedException>(() => service.PreviewTaskToProjectAsync("task_todoist"));

        Assert.Equal(0, _restorePoints);
        Assert.Equal(projects, (await store.GetProjectsAsync()).Count);
    }

    [Fact]
    public async Task Task_without_items_or_missing_task_is_refused()
    {
        var (store, service) = await CreateAsync();
        await store.UpsertTaskAsync(new TaskItem { Id = "task_plain", Title = "No items" });

        await Assert.ThrowsAsync<ArgumentException>(() => service.TurnTaskIntoProjectAsync("task_plain", null, RestorePointAsync));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.TurnTaskIntoProjectAsync("task_missing", null, RestorePointAsync));
        Assert.Equal(0, _restorePoints);
    }

    [Fact]
    public async Task Failed_restore_point_changes_nothing()
    {
        var (store, service) = await CreateLocalTreeAsync();
        var before = await SnapshotAsync(store);

        await Assert.ThrowsAsync<IOException>(() => service.TurnTaskIntoProjectAsync("task_parent", null,
            _ => throw new IOException("Synthetic restore point failure.")));

        Assert.Equal(before, await SnapshotAsync(store));
    }

    [Fact]
    public async Task Failure_halfway_rolls_back_the_whole_change()
    {
        var (store, service) = await CreateLocalTreeAsync();
        var before = await SnapshotAsync(store);
        await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath}"))
        {
            await connection.OpenAsync();
            var trigger = connection.CreateCommand();
            trigger.CommandText = """
                CREATE TRIGGER fail_second_item BEFORE UPDATE ON tasks WHEN NEW.id = 'item_b' AND NEW.project_id IS NOT OLD.project_id
                BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;
                """;
            await trigger.ExecuteNonQueryAsync();
        }

        await Assert.ThrowsAnyAsync<Exception>(() => service.TurnTaskIntoProjectAsync("task_parent", null, RestorePointAsync));

        Assert.Equal(1, _restorePoints);
        Assert.Equal(before, await SnapshotAsync(store));
    }

    [Fact]
    public async Task Changed_revision_or_a_change_during_the_run_changes_nothing()
    {
        var (store, service) = await CreateLocalTreeAsync();
        var original = (await store.GetTaskAsync("task_parent"))!;
        var before = await SnapshotAsync(store);

        var stale = await Assert.ThrowsAsync<TaskConflictException>(() =>
            service.TurnTaskIntoProjectAsync("task_parent", original.Revision + 1, RestorePointAsync));
        Assert.Equal("This task changed. Try again.", stale.Message);
        Assert.Equal(0, _restorePoints);

        // An item edited after the plan was made, while the restore point was being written.
        await Assert.ThrowsAsync<TaskConflictException>(() => service.TurnTaskIntoProjectAsync("task_parent", original.Revision, async _ =>
        {
            await store.UpsertTaskAsync((await store.GetTaskAsync("item_a"))! with { Title = "Edited elsewhere" });
            return "restore-point";
        }));
        var after = await SnapshotAsync(store);
        Assert.Equal(before.Projects, after.Projects);
        Assert.Equal("task_parent", (await store.GetTaskAsync("item_a"))!.ParentId);
        Assert.NotNull(await store.GetTaskAsync("task_parent"));
    }

    [Fact]
    public async Task Dry_run_writes_nothing_and_makes_no_restore_point()
    {
        var (store, service) = await CreateLocalTreeAsync();
        var before = await SnapshotAsync(store);

        var plan = await service.PreviewTaskToProjectAsync("task_parent");

        Assert.Equal("Parent", plan.ProjectName);
        Assert.True(plan.DeletesOriginal);
        Assert.Equal(["item_a", "item_deep", "item_b"], plan.Moves.Select(move => move.Id));
        Assert.Equal(TaskWorkflowStatus.Inbox, plan.Moves[0].Status);
        Assert.Equal("item_a", plan.Moves[1].ParentId);
        Assert.Equal(0, _restorePoints);
        Assert.Equal(before, await SnapshotAsync(store));
    }

    [Fact]
    public async Task Personal_Cloud_queues_the_project_then_one_patch_per_task_then_the_deletion()
    {
        var store = new SqliteTaskStore(Path.Combine(CreateDirectory(), "tasks.db"));
        await store.InitializeAsync();
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, true);
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, PersonalCloudWorkspaceTests.Page(1,
            [PersonalCloudWorkspaceTests.Space()], [PersonalCloudWorkspaceTests.Project()],
            [
                PersonalCloudWorkspaceTests.TaskRecord("task_parent"),
                With(PersonalCloudWorkspaceTests.TaskRecord("item_a"), ("parentId", "task_parent")),
                With(PersonalCloudWorkspaceTests.TaskRecord("item_b"), ("parentId", "task_parent"), ("completionState", "completed"),
                    ("completedAt", "2026-10-13T00:00:00.000Z")),
                With(PersonalCloudWorkspaceTests.TaskRecord("item_deep"), ("parentId", "item_a")),
            ]));
        var service = new TaskApplicationService(store, () => new PersonalCloudConnectionProfile
        {
            InstanceId = Instance, DeviceId = Device, ServiceOrigin = new Uri("https://synthetic.invalid"),
            ArtifactVersion = "test", ConnectedAt = DateTimeOffset.UtcNow,
        });

        var result = await service.TurnTaskIntoProjectAsync("task_parent", null, RestorePointAsync);

        var outbox = await store.GetPendingPersonalCloudOutboxAsync(Instance, Device);
        // One change per task: an item's project, status and parent go in one patch; a deeper item only changes project.
        Assert.Equal(["project.put", "task.patch", "task.setProject", "task.patch", "task.delete"], outbox.Select(entry => entry.Operation));
        Assert.Equal([result.ProjectId, "item_a", "item_deep", "item_b", "task_parent"], outbox.Select(entry => entry.EntityId));
        var itemPatch = outbox[1];
        using var json = JsonDocument.Parse(itemPatch.CanonicalJson);
        var text = json.RootElement.ToString();
        Assert.Contains(result.ProjectId, text);
        Assert.Contains("inbox", text);
        Assert.Contains("parentId", text);
        Assert.Equal(TaskWorkflowStatus.None, (await store.GetTaskAsync("item_b"))!.WorkflowStatus);
        Assert.Equal("item_a", (await store.GetTaskAsync("item_deep"))!.ParentId);
    }

    private Task<string> RestorePointAsync(CancellationToken cancellationToken)
    {
        _restorePoints++;
        return Task.FromResult($"restore-point-{_restorePoints}");
    }

    private static TaskItem Todoist(string id, string title, string? parentId) => new()
    {
        Id = id, Title = title, ParentId = parentId, CreatedAt = Created,
        SourceIntegrationId = IntegrationIds.Todoist, SourceExternalId = $"synthetic_{id}", SourceProviderTaskId = $"synthetic_provider_{id}",
    };

    private async Task<(SqliteTaskStore Store, TaskApplicationService Service)> CreateLocalTreeAsync()
    {
        var (store, service) = await CreateAsync();
        await store.UpsertTaskAsync(new TaskItem { Id = "task_parent", Title = "Parent", CreatedAt = Created });
        await store.UpsertTaskAsync(new TaskItem { Id = "item_a", ParentId = "task_parent", Title = "A", WorkflowStatus = TaskWorkflowStatus.Next, CreatedAt = Created });
        await store.UpsertTaskAsync(new TaskItem { Id = "item_b", ParentId = "task_parent", Title = "B", CreatedAt = Created.AddMinutes(1) });
        await store.UpsertTaskAsync(new TaskItem { Id = "item_deep", ParentId = "item_a", Title = "Deep", CreatedAt = Created });
        return (store, service);
    }

    private sealed record Snapshot(string Tasks, string Projects, int Deleted);

    private static async Task<Snapshot> SnapshotAsync(SqliteTaskStore store)
    {
        var tasks = await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All, IncludeSubtasks = true });
        var projects = await store.GetProjectsAsync(includeArchived: true);
        return new Snapshot(
            string.Join("|", tasks.OrderBy(task => task.Id).Select(task => $"{task.Id}:{task.Revision}:{task.ParentId}:{task.ProjectId}:{task.WorkflowStatus}")),
            string.Join("|", projects.OrderBy(project => project.Id).Select(project => project.Id)),
            (await DeletedAsync(store)).Count);
    }

    private static Task<IReadOnlyList<TaskItem>> DeletedAsync(SqliteTaskStore store) =>
        store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Deleted, IncludeSubtasks = true });

    private static object With(object value, params (string Name, object? Value)[] fields)
    {
        using var document = JsonDocument.Parse(PersonalCloudK0Codec.Serialize(value));
        var result = document.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone());
        foreach (var field in fields) result[field.Name] = field.Value;
        return result;
    }

    private async Task<(SqliteTaskStore Store, TaskApplicationService Service)> CreateAsync()
    {
        var store = new SqliteTaskStore(Path.Combine(CreateDirectory(), $"{Guid.NewGuid():N}.db"));
        var service = new TaskApplicationService(store);
        await service.InitializeAsync();
        return (store, service);
    }

    private string CreateDirectory()
    {
        Directory.CreateDirectory(_directory);
        return _directory;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_directory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
