using System.Text.Json;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Tests;

public sealed class TaskListProjectionTests
{
    private static readonly DateOnly Today = new(2026, 6, 17);
    private static DateTimeOffset Moment(DateOnly day) => TaskDateValues.ToLocalDateTime(day)!.Value;
    private static TaskItem Row(string id) => new() { Id = id, Title = id, CreatedAt = Moment(Today) };
    private static string[] Ids(IReadOnlyList<TaskItem> rows, TaskListKind kind, TaskRepeatScope repeat = TaskRepeatScope.Include) =>
        TaskListProjection.Build(rows, new() { Kind = kind, RepeatScope = repeat, IncludeSubtasks = true }, Today)
            .Select(task => task.Id).Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public void No_project_matches_open_unfiled_tasks_and_groups_by_workflow_in_the_selected_space()
    {
        TaskItem[] rows =
        [
            Row("no-status") with { SpaceId = "home", WorkflowStatus = TaskWorkflowStatus.None, ParentId = "filed" },
            Row("inbox") with { SpaceId = "home" },
            Row("adopted") with { SpaceId = "home", WorkflowStatus = TaskWorkflowStatus.Waiting, SourceIntegrationId = IntegrationIds.Todoist, SourceExternalId = "source" },
            Row("filed") with { SpaceId = "home", ProjectId = "garden" },
            Row("done") with { SpaceId = "home", CompletionState = TaskCompletionState.Completed },
            Row("cancelled") with { SpaceId = "home", CompletionState = TaskCompletionState.Cancelled },
            Row("other-space") with { SpaceId = "work" },
            Row("provider-cache") with { SpaceId = "home", IntegrationId = IntegrationIds.Todoist },
        ];
        var query = new TaskQuery { Kind = TaskListKind.NoProject, SpaceId = "home" };
        var visible = TaskListProjection.Build(rows, query, Today);
        // "no-status" is a checklist item of "filed": it counts as part of its task, not on its own.
        Assert.Equal(new[] { "adopted", "inbox" }, visible.Select(task => task.Id).Order());
        Assert.Equal(new[] { "status:inbox", "status:waiting" },
            visible.Select(task => Assert.Single(TaskGroupBuilder.GetAssignments(task, null, TaskGroupMode.Status)).Key).Order());
        var counts = TaskListProjection.CountProjectTasks(rows.Where(task => task.SpaceId == query.SpaceId).ToArray());
        Assert.Equal(visible.Count, counts.NoProject);
        Assert.Equal(new OpenWorkflowCounts(None: 0, Inbox: 1, Next: 0, Waiting: 0, Someday: 0), counts.ByProject["garden"]);
        Assert.Equal(new[] { "inbox" }, Ids(rows.Where(task => task.SpaceId == "home").ToArray(), TaskListKind.Inbox));
    }

    [Theory]
    [InlineData(TaskWorkflowStatus.None)]
    [InlineData(TaskWorkflowStatus.Inbox)]
    [InlineData(TaskWorkflowStatus.Next)]
    [InlineData(TaskWorkflowStatus.Waiting)]
    [InlineData(TaskWorkflowStatus.Someday)]
    public void Dated_views_show_a_task_whatever_its_status(TaskWorkflowStatus status)
    {
        TaskItem[] rows =
        [
            Row("today") with { WorkflowStatus = status, PlannedOn = Today, RecurrenceRule = "every day" },
            Row("missed") with { WorkflowStatus = status, PlannedOn = Today.AddDays(-2) },
        ];
        Assert.Equal(new[] { "today" }, Ids(rows, TaskListKind.Today));
        Assert.Equal(new[] { "missed" }, Ids(rows, TaskListKind.Overdue));
        Assert.Equal(new[] { "missed", "today" }, Ids(rows, TaskListKind.Calendar));
    }

    [Fact]
    public void Project_counts_include_open_dated_tasks_whatever_their_status()
    {
        TaskItem[] rows =
        [
            Row("bill") with { ProjectId = "home", WorkflowStatus = TaskWorkflowStatus.None, PlannedOn = Today, RecurrenceRule = "every month" },
            Row("deadline") with { ProjectId = "home", WorkflowStatus = TaskWorkflowStatus.Someday, DeadlineOn = Today.AddDays(5) },
            Row("block") with { ProjectId = "home", WorkflowStatus = TaskWorkflowStatus.Inbox, ScheduledStart = Moment(Today).AddHours(9) },
            Row("undated") with { ProjectId = "home", WorkflowStatus = TaskWorkflowStatus.Inbox },
            Row("done") with { ProjectId = "home", PlannedOn = Today, CompletionState = TaskCompletionState.Completed },
            Row("item") with { ProjectId = "home", PlannedOn = Today, ParentId = "bill" },
            Row("garden") with { ProjectId = "garden", WorkflowStatus = TaskWorkflowStatus.Next },
        ];
        var counts = TaskListProjection.CountProjectTasks(rows);
        Assert.Equal(new OpenWorkflowCounts(None: 1, Inbox: 2, Next: 0, Waiting: 0, Someday: 1, Dated: 3), counts.ByProject["home"]);
        Assert.Equal(0, counts.ByProject["garden"].Dated);
    }

    [Fact]
    public void Dated_views_use_each_local_day_and_scheduled_start_not_end_or_duration()
    {
        TaskItem[] rows =
        [
            Row("date") with { PlannedOn = Today },
            Row("instant") with { PlannedAt = Moment(Today).AddMinutes(10).ToOffset(TimeSpan.FromHours(-12)) },
            Row("deadline") with { DeadlineOn = Today },
            Row("scheduled") with { ScheduledStart = Moment(Today).AddHours(9), ScheduledEnd = Moment(Today.AddDays(1)) },
            Row("crossing") with { ScheduledStart = Moment(Today).AddMinutes(-10), ScheduledEnd = Moment(Today).AddMinutes(10) },
            Row("end-only") with { ScheduledEnd = Moment(Today), DurationMinutes = 30 },
            Row("duration-only") with { DurationMinutes = 45 },
            Row("past-planned") with { PlannedOn = Today.AddDays(-1), DeadlineOn = Today.AddDays(3) },
            Row("done") with { PlannedOn = Today, CompletionState = TaskCompletionState.Completed },
        ];
        Assert.Equal(new[] { "date", "deadline", "instant", "scheduled" }, Ids(rows, TaskListKind.Today));
        Assert.Equal(new[] { "past-planned" }, Ids(rows, TaskListKind.Overdue));
        Assert.Equal(new[] { "crossing", "date", "deadline", "instant", "past-planned", "scheduled" }, Ids(rows, TaskListKind.Calendar));
        Assert.Equal(new[] { "done" }, Ids(rows, TaskListKind.Completed));
        Assert.Equal(4, TaskListProjection.Counts(rows, null, Today).Today);
        Assert.Equal(1, TaskListProjection.Counts(rows, null, Today).Overdue);
    }

    [Theory]
    [InlineData(null, "every month", true)]
    [InlineData("", "every month", false)]
    [InlineData("  ", "every month", false)]
    [InlineData("local opaque rule", "every month", true)]
    [InlineData(null, null, false)]
    public void Repeat_filters_preserve_nonnull_local_precedence_and_do_not_parse_rules(string? local, string? source, bool repeating)
    {
        var task = Row("recurrence") with
        {
            PlannedOn = Today, RecurrenceRule = local,
            SourceIntegrationId = IntegrationIds.Todoist, SourceExternalId = "synthetic-source",
            SourceMetadataJson = JsonSerializer.Serialize(new { source = new { RecurrenceRule = source } }),
        };
        Assert.Equal(local ?? source, task.EffectiveRecurrenceRule);
        Assert.Equal(repeating ? new[] { task.Id } : [], Ids([task], TaskListKind.Today, TaskRepeatScope.Only));
        Assert.Equal(repeating ? [] : new[] { task.Id }, Ids([task], TaskListKind.Today, TaskRepeatScope.Exclude));
    }

    [Fact]
    public void Canonical_day_wins_a_mismatched_instant_and_null_dates_sort_last_in_both_directions()
    {
        var mismatch = Row("mismatch") with { PlannedOn = Today, PlannedAt = Moment(Today.AddDays(-1)).AddHours(12) };
        Assert.Equal(Moment(Today), mismatch.PlannedMoment);
        var earlier = Row("earlier") with { PlannedOn = Today.AddDays(3), DeadlineOn = Today.AddDays(-2) };
        var undated = Row("undated");
        var ascending = TaskListProjection.Build([mismatch, earlier, undated], new() { Kind = TaskListKind.Open, SortMode = TaskSortMode.Date }, Today);
        var descending = TaskListProjection.Build([mismatch, earlier, undated], new() { Kind = TaskListKind.Open, SortMode = TaskSortMode.Date, SortDirection = TaskSortDirection.Descending }, Today);
        Assert.Equal(new[] { "earlier", "mismatch", "undated" }, ascending.Select(task => task.Id));
        Assert.Equal(new[] { "mismatch", "earlier", "undated" }, descending.Select(task => task.Id));
    }

    [Fact]
    public void Matching_child_keeps_parent_context_and_its_descendants_without_unmatched_sibling()
    {
        TaskItem[] rows =
        [
            Row("parent"), Row("matching") with { ParentId = "parent", Title = "needle" },
            Row("sibling") with { ParentId = "parent" }, Row("grandchild") with { ParentId = "matching" },
        ];
        var visible = TaskListProjection.Build(rows, new() { SearchText = "needle", Kind = TaskListKind.Open }, Today);
        Assert.Equal(new[] { "parent", "matching", "grandchild" }, visible.Select(task => task.Id));
        Assert.Equal(1, TaskListProjection.Counts(rows, null, Today).All);
    }

    [Theory]
    [InlineData(TaskWorkflowStatus.Next, null)]
    [InlineData(TaskWorkflowStatus.Inbox, "garden")]
    public void Inbox_subtask_does_not_pull_a_parent_that_is_not_in_inbox(TaskWorkflowStatus status, string? project)
    {
        TaskItem[] rows =
        [
            Row("parent") with { WorkflowStatus = status, ProjectId = project },
            Row("child") with { ParentId = "parent" },
        ];
        var visible = TaskListProjection.Build(rows, new() { Kind = TaskListKind.Inbox }, Today);
        Assert.Empty(visible);
    }

    [Fact]
    public void Completed_subtask_does_not_pull_an_open_parent_into_completed()
    {
        TaskItem[] rows =
        [
            Row("parent"), Row("child") with { ParentId = "parent", CompletionState = TaskCompletionState.Completed },
        ];
        var visible = TaskListProjection.Build(rows, new() { Kind = TaskListKind.Completed }, Today);
        Assert.Empty(visible);
    }

    [Theory]
    [InlineData(TaskListKind.Inbox, TaskWorkflowStatus.Inbox)]
    [InlineData(TaskListKind.NextActions, TaskWorkflowStatus.Next)]
    [InlineData(TaskListKind.Waiting, TaskWorkflowStatus.Waiting)]
    [InlineData(TaskListKind.Someday, TaskWorkflowStatus.Someday)]
    public void Item_status_never_brings_its_task_into_a_status_list(TaskListKind kind, TaskWorkflowStatus itemStatus)
    {
        var parentStatus = itemStatus == TaskWorkflowStatus.Next ? TaskWorkflowStatus.Someday : TaskWorkflowStatus.Next;
        TaskItem[] rows =
        [
            Row("parent") with { WorkflowStatus = parentStatus },
            Row("item") with { ParentId = "parent", WorkflowStatus = itemStatus },
        ];
        Assert.Empty(TaskListProjection.Build(rows, new() { Kind = kind }, Today));
        var counts = TaskListProjection.Counts(rows, null, Today);
        Assert.Equal(0, kind switch
        {
            TaskListKind.Inbox => counts.Inbox,
            TaskListKind.NextActions => counts.NextActions,
            TaskListKind.Waiting => counts.Waiting,
            _ => counts.Someday,
        });
    }

    [Fact]
    public void Task_in_a_status_list_shows_all_its_items_whatever_their_status()
    {
        TaskItem[] rows =
        [
            Row("parent") with { WorkflowStatus = TaskWorkflowStatus.Next },
            Row("inbox-item") with { ParentId = "parent", CreatedAt = Moment(Today).AddMinutes(1) },
            Row("next-item") with { ParentId = "parent", WorkflowStatus = TaskWorkflowStatus.Next, CreatedAt = Moment(Today).AddMinutes(2) },
        ];
        var visible = TaskListProjection.Build(rows, new() { Kind = TaskListKind.NextActions }, Today);
        Assert.Equal(new[] { "parent", "inbox-item", "next-item" }, visible.Select(task => task.Id));
    }

    [Fact]
    public void Item_project_never_brings_its_task_into_that_project_and_items_do_not_count()
    {
        TaskItem[] rows =
        [
            Row("parent") with { ProjectId = "home", WorkflowStatus = TaskWorkflowStatus.Next },
            Row("item") with { ParentId = "parent", ProjectId = "garden", WorkflowStatus = TaskWorkflowStatus.Next },
            Row("loose") with { ParentId = "parent" },
            Row("own") with { ParentId = "parent", ProjectId = "home" },
        ];
        Assert.Empty(TaskListProjection.Build(rows, new() { Kind = TaskListKind.Open, ProjectId = "garden" }, Today));
        Assert.Equal(new[] { "parent", "item", "loose", "own" },
            TaskListProjection.Build(rows, new() { Kind = TaskListKind.Open, ProjectId = "home" }, Today).Select(task => task.Id));
        Assert.Empty(TaskListProjection.Build(rows, new() { Kind = TaskListKind.NoProject }, Today));

        var counts = TaskListProjection.CountProjectTasks(rows);
        Assert.Equal(0, counts.NoProject);
        Assert.False(counts.ByProject.ContainsKey("garden"));
        Assert.Equal(new OpenWorkflowCounts(None: 0, Inbox: 0, Next: 1, Waiting: 0, Someday: 0), counts.ByProject["home"]);
        Assert.Equal(1, TaskListProjection.Counts(rows, null, Today).ActiveByProject["home"]);
    }

    [Fact]
    public void Completed_task_with_open_items_is_not_in_open_and_open_task_with_done_items_is_not_in_completed()
    {
        TaskItem[] rows =
        [
            Row("done") with { CompletionState = TaskCompletionState.Completed },
            Row("open-item") with { ParentId = "done" },
            Row("open") with { CreatedAt = Moment(Today).AddMinutes(-1) },
            Row("done-item") with { ParentId = "open", CompletionState = TaskCompletionState.Completed },
        ];
        Assert.Equal(new[] { "open", "done-item" },
            TaskListProjection.Build(rows, new() { Kind = TaskListKind.Open }, Today).Select(task => task.Id));
        Assert.Equal(new[] { "done", "open-item" },
            TaskListProjection.Build(rows, new() { Kind = TaskListKind.Completed }, Today).Select(task => task.Id));
        var counts = TaskListProjection.Counts(rows, null, Today);
        Assert.Equal((1, 1), (counts.Open, counts.Completed));
    }

    [Theory]
    [InlineData(TaskListKind.Inbox, false)]
    [InlineData(TaskListKind.Completed, true)]
    public void Subtask_search_match_still_shows_its_parent(TaskListKind kind, bool completed)
    {
        TaskItem[] rows =
        [
            Row("parent") with { WorkflowStatus = TaskWorkflowStatus.Next },
            Row("child") with { ParentId = "parent", Title = "needle", CompletionState = completed ? TaskCompletionState.Completed : TaskCompletionState.Open },
        ];
        var visible = TaskListProjection.Build(rows, new() { Kind = kind, SearchText = "needle" }, Today);
        Assert.Equal(new[] { "parent", "child" }, visible.Select(task => task.Id));
    }

    [Fact]
    public void Subtask_due_today_shows_and_counts_its_open_parent_in_the_date_lists()
    {
        TaskItem[] rows =
        [
            Row("parent"), Row("child") with { ParentId = "parent", PlannedOn = Today },
            Row("late") with { CreatedAt = Moment(Today).AddMinutes(-1) }, Row("late-item") with { ParentId = "late", DeadlineOn = Today.AddDays(-2) },
            Row("done") with { CompletionState = TaskCompletionState.Completed }, Row("done-item") with { ParentId = "done", PlannedOn = Today },
            Row("ticked-parent"), Row("ticked") with { ParentId = "ticked-parent", PlannedOn = Today, CompletionState = TaskCompletionState.Completed },
        ];
        Assert.Equal(new[] { "parent", "child" }, TaskListProjection.Build(rows, new() { Kind = TaskListKind.Today }, Today).Select(task => task.Id));
        Assert.Equal(new[] { "late", "late-item" }, TaskListProjection.Build(rows, new() { Kind = TaskListKind.Overdue }, Today).Select(task => task.Id));
        var counts = TaskListProjection.Counts(rows, null, Today);
        Assert.Equal((1, 1, 2), (counts.Today, counts.Overdue, counts.Calendar));
    }

    [Fact]
    public async Task Canonical_persisted_rows_reconcile_snapshot_counts_with_independent_sql_counts()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openza-query-contract-{Guid.NewGuid():N}");
        try
        {
            var store = new SqliteTaskStore(Path.Combine(root, "tasks.db"));
            await store.InitializeAsync();
            var today = DateOnly.FromDateTime(DateTimeOffset.Now.LocalDateTime);
            await store.UpsertProjectAsync(new() { Id = "project-test", Name = "Synthetic project" });
            TaskItem[] rows =
            [
                Row("inbox") with { PlannedOn = today },
                Row("project") with { ProjectId = "project-test", WorkflowStatus = TaskWorkflowStatus.Next, DeadlineOn = today.AddDays(-1) },
                Row("schedule") with { ScheduledStart = Moment(today).AddHours(12), WorkflowStatus = TaskWorkflowStatus.Waiting },
                Row("completed") with { CompletionState = TaskCompletionState.Completed },
                Row("child") with { ParentId = "project", PlannedOn = today },
            ];
            foreach (var row in rows) await store.UpsertTaskAsync(row);
            var snapshot = await store.GetTaskListRefreshSnapshotAsync(new() { Kind = TaskListKind.Today });
            var sql = await store.GetTaskCountsAsync();
            Assert.Equal(Scalars(sql), Scalars(snapshot.Counts));
            Assert.Equal(sql.ActiveByProject.OrderBy(pair => pair.Key), snapshot.Counts.ActiveByProject.OrderBy(pair => pair.Key));
            Assert.Equal(sql.NextByProject.OrderBy(pair => pair.Key), snapshot.Counts.NextByProject.OrderBy(pair => pair.Key));
            Assert.Equal(5, snapshot.AllSpaceTasks.Count);
            Assert.Equal(3, sql.Today); // inbox, schedule, and project through its dated item
        }
        finally { TestDirectory.Delete(root); }
    }

    private static int[] Scalars(TaskCountSummary value) =>
        [value.Inbox, value.NextActions, value.Waiting, value.Someday, value.Today, value.Calendar, value.Overdue, value.Open, value.All, value.Completed];
}
