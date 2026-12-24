using Microsoft.Data.Sqlite;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Tests;

public sealed class RepeatingTaskServiceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "openza-repeat-tests", Guid.NewGuid().ToString("N"));
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.Now);

    [Fact]
    public async Task Finishing_a_repeating_task_files_it_and_creates_the_next_round()
    {
        var (store, service) = await CreateAsync();
        await store.UpsertProjectAsync(new ProjectItem { Id = "home", Name = "Home" });
        var rule = RepeatRule.Daily(2);
        var task = await service.CreateTaskAsync(new CreateTaskRequest
        {
            Title = "Water the plants", Notes = "Balcony too", Project = "home", Status = TaskWorkflowStatus.Next,
            Priority = 2, PlannedOn = Today, DeadlineOn = Today.AddDays(1), Labels = ["garden"],
        });
        task = await service.UpdateTaskAsync(new UpdateTaskRequest { TaskId = task.Id, RecurrenceRule = OptionalValue<string?>.Set(rule.ToString()) });

        var done = await service.SetCompletedAsync(task.Id, true);

        Assert.True(done.IsCompleted);
        Assert.Equal(rule.ToString(), done.RecurrenceRule);
        var next = await store.GetTaskAsync(TaskApplicationService.NextRoundId(task.Id));
        Assert.NotNull(next);
        Assert.True(next!.IsOpen);
        Assert.Equal("Water the plants", next.Title);
        Assert.Equal("Balcony too", next.Notes);
        Assert.Equal("home", next.ProjectId);
        Assert.Equal(TaskWorkflowStatus.Next, next.WorkflowStatus);
        Assert.Equal(2, next.Priority);
        Assert.Equal(Today.AddDays(2), next.PlannedOn);
        Assert.Equal(Today.AddDays(3), next.DeadlineOn);
        Assert.Equal(["garden"], next.Labels.Select(label => label.Name));
        Assert.Equal(rule.ToString(), next.RecurrenceRule);
    }

    [Fact]
    public async Task Subtasks_come_back_unticked_on_the_next_round_and_go_with_the_takeback()
    {
        var (store, service) = await CreateAsync();
        var task = await CreateRepeatingAsync(service, RepeatRule.Daily(), Today);
        var pack = await service.CreateTaskAsync(new CreateTaskRequest { Title = "Pack bag", ParentId = task.Id });
        var shoes = await service.CreateTaskAsync(new CreateTaskRequest { Title = "Shoes", ParentId = pack.Id });
        await service.CreateTaskAsync(new CreateTaskRequest { Title = "Fill bottle", ParentId = task.Id });
        await service.SetCompletedAsync(shoes.Id, true);
        await service.SetCompletedAsync(pack.Id, true);

        await service.SetCompletedAsync(task.Id, true);

        var nextId = TaskApplicationService.NextRoundId(task.Id);
        var all = await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All, IncludeSubtasks = true });
        var children = all.Where(item => item.ParentId == nextId).OrderBy(item => item.Title).ToArray();
        Assert.Equal(["Fill bottle", "Pack bag"], children.Select(item => item.Title));
        Assert.All(children, child => Assert.True(child.IsOpen));
        var grandchild = Assert.Single(all, item => item.ParentId == children[1].Id);
        Assert.Equal("Shoes", grandchild.Title);
        Assert.True(grandchild.IsOpen);
        // The finished round keeps its own subtasks as they were.
        Assert.Equal(2, all.Count(item => item.ParentId == task.Id));
        Assert.True((await store.GetTaskAsync(shoes.Id))!.IsCompleted);

        await service.SetCompletedAsync(task.Id, false);

        Assert.Null(await store.GetTaskAsync(nextId));
        Assert.Null(await store.GetTaskAsync(grandchild.Id));
        Assert.Equal([task.Id], (await OpenRoundsAsync(service, "Repeat me")).Select(round => round.Id));
    }

    [Fact]
    public async Task Reopening_keeps_a_next_round_whose_subtask_copy_was_ticked()
    {
        var (store, service) = await CreateAsync();
        var task = await CreateRepeatingAsync(service, RepeatRule.Daily(), Today);
        await service.CreateTaskAsync(new CreateTaskRequest { Title = "Pack bag", ParentId = task.Id });
        await service.SetCompletedAsync(task.Id, true);
        var nextId = TaskApplicationService.NextRoundId(task.Id);
        var copy = (await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All, IncludeSubtasks = true }))
            .Single(item => item.ParentId == nextId);
        await service.SetCompletedAsync(copy.Id, true);

        await service.SetCompletedAsync(task.Id, false);

        Assert.NotNull(await store.GetTaskAsync(nextId));
    }

    [Fact]
    public async Task Skipping_an_after_finishing_repeat_never_moves_it_earlier()
    {
        var (_, service) = await CreateAsync();
        var task = await CreateRepeatingAsync(service, RepeatRule.AfterCompletion(RepeatFrequency.Daily, 3), Today.AddDays(10));

        var skipped = await service.SkipRoundAsync(task.Id);

        Assert.Equal(Today.AddDays(13), skipped.PlannedOn);
    }

    [Fact]
    public async Task Old_repeat_text_on_a_local_task_can_be_cleared()
    {
        var (store, service) = await CreateAsync();
        var task = await service.CreateTaskAsync(new CreateTaskRequest { Title = "Legacy" });
        await store.UpsertTaskAsync((await store.GetTaskAsync(task.Id))! with { RecurrenceRule = "FREQ=WEEKLY" });

        var cleared = await service.UpdateTaskAsync(new UpdateTaskRequest { TaskId = task.Id, RecurrenceRule = OptionalValue<string?>.Set(null) });

        Assert.Null(cleared.RecurrenceRule);
    }

    [Fact]
    public async Task Finishing_late_gives_one_next_round()
    {
        var (_, service) = await CreateAsync();
        var task = await CreateRepeatingAsync(service, RepeatRule.Daily(), Today.AddDays(-10));

        await service.SetCompletedAsync(task.Id, true);

        var open = await OpenRoundsAsync(service, "Repeat me");
        Assert.Equal([Today.AddDays(1)], open.Select(round => round.PlannedOn));
    }

    [Fact]
    public async Task Reopening_takes_back_an_unchanged_next_round_and_finishing_again_makes_it_again()
    {
        var (store, service) = await CreateAsync();
        var task = await CreateRepeatingAsync(service, RepeatRule.Daily(), Today);

        await service.SetCompletedAsync(task.Id, true);
        await service.SetCompletedAsync(task.Id, false);

        var rounds = await OpenRoundsAsync(service, "Repeat me");
        Assert.Equal([task.Id], rounds.Select(round => round.Id));
        Assert.Null(await store.GetTaskAsync(TaskApplicationService.NextRoundId(task.Id)));

        await service.SetCompletedAsync(task.Id, true);
        rounds = await OpenRoundsAsync(service, "Repeat me");
        Assert.Equal([Today.AddDays(1)], rounds.Select(round => round.PlannedOn));
    }

    [Fact]
    public async Task Reopening_keeps_a_next_round_that_was_changed()
    {
        var (_, service) = await CreateAsync();
        var task = await CreateRepeatingAsync(service, RepeatRule.Daily(), Today);
        await service.SetCompletedAsync(task.Id, true);
        var nextId = TaskApplicationService.NextRoundId(task.Id);
        await service.UpdateTaskAsync(new UpdateTaskRequest { TaskId = nextId, Notes = OptionalValue<string?>.Set("Use rain water") });

        await service.SetCompletedAsync(task.Id, false);

        var rounds = await OpenRoundsAsync(service, "Repeat me");
        Assert.Equal(2, rounds.Count);
        Assert.Contains(rounds, round => round.Id == nextId && round.Notes == "Use rain water");

        // Finishing it again does not make a second next round.
        await service.SetCompletedAsync(task.Id, true);
        Assert.Equal([nextId], (await OpenRoundsAsync(service, "Repeat me")).Select(round => round.Id));
    }

    [Fact]
    public async Task Bulk_finish_and_undo_follow_the_same_rules()
    {
        var (_, service) = await CreateAsync();
        var task = await CreateRepeatingAsync(service, RepeatRule.Daily(), Today);

        var result = await service.EditTasksAsync([task.Id], new UpdateTaskRequest { TaskId = task.Id, Completed = OptionalValue<bool>.Set(true) });
        Assert.Equal([Today.AddDays(1)], (await OpenRoundsAsync(service, "Repeat me")).Select(round => round.PlannedOn));

        await service.UndoTasksAsync(result.Undo);
        Assert.Equal([task.Id], (await OpenRoundsAsync(service, "Repeat me")).Select(round => round.Id));
    }

    [Fact]
    public async Task Deleting_a_repeating_task_ends_the_repeat()
    {
        var (_, service) = await CreateAsync();
        var task = await CreateRepeatingAsync(service, RepeatRule.Daily(), Today);

        await service.DeleteTaskAsync(task.Id);

        Assert.Empty(await OpenRoundsAsync(service, "Repeat me"));
    }

    [Fact]
    public async Task The_last_counted_round_makes_no_next_round()
    {
        var (_, service) = await CreateAsync();
        var task = await CreateRepeatingAsync(service, RepeatRule.Daily().WithCount(2), Today);

        await service.SetCompletedAsync(task.Id, true);
        var second = Assert.Single(await OpenRoundsAsync(service, "Repeat me"));
        Assert.Equal(1, RepeatRule.Parse(second.RecurrenceRule!).Count);

        await service.SetCompletedAsync(second.Id, true);
        Assert.Empty(await OpenRoundsAsync(service, "Repeat me"));
    }

    [Fact]
    public async Task Skip_moves_to_the_next_date_without_finishing()
    {
        var (_, service) = await CreateAsync();
        var task = await CreateRepeatingAsync(service, RepeatRule.Daily().WithCount(3), Today, deadline: Today.AddDays(2));

        var skipped = await service.SkipRoundAsync(task.Id);

        Assert.True(skipped.IsOpen);
        Assert.Equal(Today.AddDays(1), skipped.PlannedOn);
        Assert.Equal(Today.AddDays(3), skipped.DeadlineOn);
        Assert.Equal(2, RepeatRule.Parse(skipped.RecurrenceRule!).Count);
        Assert.Single(await OpenRoundsAsync(service, "Repeat me"));

        skipped = await service.SkipRoundAsync(task.Id);
        await Assert.ThrowsAsync<OperationRestrictedException>(() => service.SkipRoundAsync(task.Id));
    }

    [Fact]
    public async Task Stop_repeating_keeps_the_task_and_finishing_it_makes_no_next_round()
    {
        var (_, service) = await CreateAsync();
        var task = await CreateRepeatingAsync(service, RepeatRule.Daily(), Today);

        var stopped = await service.StopRepeatingAsync(task.Id);
        Assert.Null(stopped.RecurrenceRule);
        Assert.Equal(Today, stopped.PlannedOn);

        await service.SetCompletedAsync(task.Id, true);
        Assert.Empty(await OpenRoundsAsync(service, "Repeat me"));
    }

    [Fact]
    public async Task A_repeat_on_a_task_without_a_date_gets_the_first_matching_day()
    {
        var (_, service) = await CreateAsync();
        var task = await service.CreateTaskAsync(new CreateTaskRequest { Title = "Bins" });
        var weekday = Today.AddDays(3).DayOfWeek;

        var updated = await service.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = task.Id,
            RecurrenceRule = OptionalValue<string?>.Set(RepeatRule.Weekly([weekday]).ToString()),
        });

        Assert.Equal(Today.AddDays(3), updated.PlannedOn);
    }

    [Fact]
    public async Task Changing_one_rounds_date_keeps_the_pattern()
    {
        var (_, service) = await CreateAsync();
        var monday = Today.AddDays(((int)DayOfWeek.Monday - (int)Today.DayOfWeek + 7) % 7 + 7);
        var task = await CreateRepeatingAsync(service, RepeatRule.Weekly([DayOfWeek.Monday]), monday);
        await service.UpdateTaskAsync(new UpdateTaskRequest { TaskId = task.Id, PlannedOn = OptionalValue<DateOnly?>.Set(monday.AddDays(2)) });

        await service.SetCompletedAsync(task.Id, true);

        Assert.Equal([monday.AddDays(7)], (await OpenRoundsAsync(service, "Repeat me")).Select(round => round.PlannedOn));
    }

    [Theory]
    [InlineData("every monday")]
    [InlineData("openza-repeat/1;FREQ=WEEKLY")]
    public async Task Invalid_repeats_are_refused(string text)
    {
        var (_, service) = await CreateAsync();
        var task = await service.CreateTaskAsync(new CreateTaskRequest { Title = "Bins" });

        await Assert.ThrowsAsync<ArgumentException>(() => service.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = task.Id,
            RecurrenceRule = OptionalValue<string?>.Set(text),
        }));
    }

    [Fact]
    public async Task Provider_repeats_are_left_alone()
    {
        var (store, service) = await CreateAsync();
        var source = new ProviderSourceItem
        {
            Id = "source", IntegrationId = IntegrationIds.Todoist, ProviderConnectionId = "todoist_default",
            ExternalId = "remote", ProviderTaskId = "remote", Title = "Provider task",
            CompletionState = TaskCompletionState.Open,
        };
        await store.UpsertProviderSourceItemAsync(source);
        var task = (await store.AdoptProviderSourceItemAsync(source.Id))!;

        await Assert.ThrowsAsync<OperationRestrictedException>(() => service.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = task.Id,
            RecurrenceRule = OptionalValue<string?>.Set(RepeatRule.Daily().ToString()),
        }));
    }

    [Fact]
    public async Task With_personal_cloud_the_next_round_is_queued_with_the_finish_and_taken_back_with_the_reopen()
    {
        Directory.CreateDirectory(_directory);
        var store = new SqliteTaskStore(Path.Combine(_directory, "cloud.db"));
        await store.InitializeAsync();
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync("instance_repeat", true, true);
        await store.ApplyPersonalCloudChangePageAsync("instance_repeat", "device_repeat",
            PersonalCloudWorkspaceTests.Page(1, [PersonalCloudWorkspaceTests.Space()]));
        var cloud = new Openza.Tasks.Core.PersonalCloud.PersonalCloudConnectionProfile
        {
            InstanceId = "instance_repeat", DeviceId = "device_repeat", ArtifactVersion = "test",
            ConnectedAt = DateTimeOffset.UtcNow, ServiceOrigin = new Uri("https://synthetic.invalid"),
        };
        var service = new TaskApplicationService(store, () => cloud);
        var task = await CreateRepeatingAsync(service, RepeatRule.Daily(), Today);
        var queued = (await store.GetPendingPersonalCloudOutboxAsync("instance_repeat", "device_repeat")).Count;

        await service.SetCompletedAsync(task.Id, true);

        var nextId = TaskApplicationService.NextRoundId(task.Id);
        var pending = (await store.GetPendingPersonalCloudOutboxAsync("instance_repeat", "device_repeat")).Skip(queued).ToArray();
        Assert.Equal(["task.complete", "task.createRich"], pending.Select(entry => entry.Operation));
        Assert.Equal(nextId, pending[1].EntityId);
        Assert.Contains(RepeatRule.Daily().ToString(), pending[1].CanonicalJson);

        await service.SetCompletedAsync(task.Id, false);

        Assert.Null(await store.GetTaskAsync(nextId));
        Assert.Equal([task.Id], (await OpenRoundsAsync(service, "Repeat me")).Select(round => round.Id));

        // Finishing again makes a fresh next round rather than reusing the deleted one.
        await service.SetCompletedAsync(task.Id, true);
        var again = Assert.Single(await OpenRoundsAsync(service, "Repeat me"));
        Assert.Equal(TaskApplicationService.NextRoundId(task.Id, 1), again.Id);
        Assert.Equal(Today.AddDays(1), again.PlannedOn);
    }

    [Fact]
    public async Task Two_computers_finishing_the_same_round_offline_keep_one_next_round_without_a_conflict()
    {
        const string instance = "instance_repeat", device = "device_b";
        Directory.CreateDirectory(_directory);
        var store = new SqliteTaskStore(Path.Combine(_directory, "second-computer.db"));
        await store.InitializeAsync();
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(instance, true, true);
        var rule = RepeatRule.Daily().ToString();
        var today = Today.ToString("yyyy-MM-dd");
        await store.ApplyPersonalCloudChangePageAsync(instance, device, PersonalCloudWorkspaceTests.Page(1, [PersonalCloudWorkspaceTests.Space()],
            tasks: [CloudTask("task_round", 1, today, rule), CloudSubtask("task_step", "task_round", 1)]));
        var cloud = new Openza.Tasks.Core.PersonalCloud.PersonalCloudConnectionProfile
        {
            InstanceId = instance, DeviceId = device, ArtifactVersion = "test",
            ConnectedAt = DateTimeOffset.UtcNow, ServiceOrigin = new Uri("https://synthetic.invalid"),
        };
        var service = new TaskApplicationService(store, () => cloud);

        // This computer finishes the round while offline.
        await service.SetCompletedAsync("task_round", true);
        var nextId = TaskApplicationService.NextRoundId("task_round");
        var stepCopyId = TaskApplicationService.NextRoundId("task_step");

        // The other computer finished it first; its changes arrive.
        await store.ApplyPersonalCloudChangePageAsync(instance, device, PersonalCloudWorkspaceTests.Page(2,
            tasks: [CloudTask("task_round", 2, today, rule, completedAt: "2026-12-24T06:00:00.000Z"),
                CloudTask(nextId, 1, Today.AddDays(1).ToString("yyyy-MM-dd"), rule, createdAt: "2026-12-24T06:00:00.000Z"),
                CloudSubtask(stepCopyId, nextId, 1)]));

        // Personal Cloud refuses this computer's copies of the same changes.
        var pending = await store.GetPendingPersonalCloudOutboxAsync(instance, device);
        Assert.True(await store.ParkRejectedPersonalCloudTaskAsync(pending.Single(entry => entry.Operation == "task.complete"), "invalid_transition", CancellationToken.None));
        pending = await store.GetPendingPersonalCloudOutboxAsync(instance, device);
        while (pending.FirstOrDefault(entry => entry.Operation == "task.createRich") is { } create)
        {
            Assert.True(await store.ParkRejectedPersonalCloudTaskAsync(create, "entity_exists", CancellationToken.None));
            pending = await store.GetPendingPersonalCloudOutboxAsync(instance, device);
        }

        await store.AutoResolvePersonalCloudTaskConflictsAsync(instance);

        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(instance));
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(instance, device));
        Assert.True((await store.GetTaskAsync("task_round"))!.IsCompleted);
        var open = await OpenRoundsAsync(service, "Round");
        Assert.Equal([nextId], open.Select(round => round.Id));
        Assert.Equal(Today.AddDays(1), open[0].PlannedOn);
        Assert.Equal(nextId, (await store.GetTaskAsync(stepCopyId))!.ParentId);
    }

    private static Dictionary<string, object?> CloudSubtask(string id, string parentId, long version)
    {
        var record = CloudTask(id, version, "", "", createdAt: "2026-12-24T06:00:00.000Z");
        record["parentId"] = parentId; record["title"] = "Step"; record["plannedOn"] = null; record["recurrenceRule"] = null;
        return record;
    }

    private static Dictionary<string, object?> CloudTask(string id, long version, string plannedOn, string rule,
        string? completedAt = null, string createdAt = "2026-12-20T00:00:00.000Z") => new()
    {
        ["id"] = id, ["spaceId"] = "space_test", ["projectId"] = null, ["parentId"] = null, ["title"] = "Round",
        ["completionState"] = completedAt is null ? "open" : "completed", ["workflowStatus"] = "inbox", ["priority"] = 3,
        ["plannedOn"] = plannedOn, ["plannedAt"] = null, ["deadlineOn"] = null, ["deadlineAt"] = null,
        ["scheduledStart"] = null, ["scheduledEnd"] = null, ["durationMinutes"] = null, ["recurrenceRule"] = rule,
        ["notes"] = null, ["completedAt"] = completedAt, ["createdAt"] = createdAt, ["entityVersion"] = version,
        ["deletedAt"] = null, ["labels"] = Array.Empty<object>(), ["source"] = null, ["sourceOwnerDeviceId"] = null,
    };

    private static async Task<TaskItem> CreateRepeatingAsync(TaskApplicationService service, RepeatRule rule, DateOnly date, DateOnly? deadline = null)
    {
        var task = await service.CreateTaskAsync(new CreateTaskRequest { Title = "Repeat me", PlannedOn = date, DeadlineOn = deadline });
        return await service.UpdateTaskAsync(new UpdateTaskRequest { TaskId = task.Id, RecurrenceRule = OptionalValue<string?>.Set(rule.ToString()) });
    }

    private static async Task<IReadOnlyList<TaskItem>> OpenRoundsAsync(TaskApplicationService service, string title) =>
        (await service.Store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All, IncludeSubtasks = true }))
            .Where(task => task.Title == title && task.IsOpen).OrderBy(task => task.PlannedOn).ToArray();

    private async Task<(SqliteTaskStore Store, TaskApplicationService Service)> CreateAsync()
    {
        Directory.CreateDirectory(_directory);
        var store = new SqliteTaskStore(Path.Combine(_directory, "tasks.db"));
        await store.InitializeAsync();
        return (store, new TaskApplicationService(store));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}
