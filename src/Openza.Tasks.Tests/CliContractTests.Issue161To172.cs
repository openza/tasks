using System.Text.Json;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Tests;

public sealed partial class CliContractTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restore_reports_an_archived_project_only_in_an_active_space(bool archivedSpace)
    {
        var store = await CreateStoreAsync();
        var space = new SpaceItem { Id = "garden_space", Name = "Gardening" };
        var project = new ProjectItem { Id = "garden", Name = "Garden", SpaceId = space.Id };
        var task = new TaskItem { Id = "plant", Title = "Plant", ProjectId = project.Id, SpaceId = space.Id, WorkflowStatus = TaskWorkflowStatus.Next };
        await store.UpsertSpaceAsync(space);
        await store.UpsertProjectAsync(project);
        await store.UpsertTaskAsync(task);
        AssertSuccess(await RunAsync("task", "delete", task.Id, "--yes"));
        await store.UpsertProjectAsync(project with { IsArchived = true });
        if (archivedSpace)
            await store.UpsertSpaceAsync(space with { IsArchived = true });

        var result = await RunAsync("task", "restore", task.Id);
        AssertSuccess(result);
        var restored = (await store.GetTaskAsync(task.Id))!;
        if (archivedSpace)
            Assert.DoesNotContain("Restored to Garden (archived)", result.Stdout, StringComparison.Ordinal);
        else
            Assert.Contains("Restored to Garden (archived)", result.Stdout, StringComparison.Ordinal);
        Assert.Equal(archivedSpace ? null : project.Id, restored.ProjectId);
        Assert.Equal(archivedSpace ? SpaceIds.Default : space.Id, restored.SpaceId);
        Assert.Equal(archivedSpace ? TaskWorkflowStatus.Inbox : TaskWorkflowStatus.Next, restored.WorkflowStatus);
        AssertSuccess(await RunAsync("task", "delete", task.Id, "--yes"));
        var tsv = await RunAsync("task", "restore", task.Id, "--format", "tsv");
        AssertTsvSchema(tsv, "id", "restored");
        Assert.Contains($"{task.Id}\t1", tsv.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Task_and_search_json_include_source_capabilities_and_full_objects()
    {
        var store = await CreateStoreAsync();
        var localTask = new TaskItem
        {
            Id = "task_json_local",
            Title = "Synthetic local recurring task",
            RecurrenceRule = "daily",
        };
        var providerTask = new TaskItem
        {
            Id = "task_json_provider",
            Title = "Synthetic Todoist recurring task",
            SourceIntegrationId = IntegrationIds.Todoist,
            SourceExternalId = "synthetic_external_task",
            SourceMetadataJson = "{\"source\":{\"recurrenceRule\":\"daily\"}}",
            CreatedAt = new DateTimeOffset(2026, 2, 3, 4, 5, 6, TimeSpan.Zero),
            UpdatedAt = new DateTimeOffset(2026, 2, 4, 4, 5, 6, TimeSpan.Zero),
        };
        var localOverrideTask = new TaskItem
        {
            Id = "task_json_local_override",
            Title = "Synthetic local recurrence override",
            SourceIntegrationId = IntegrationIds.Todoist,
            SourceExternalId = "synthetic_override_external_task",
            SourceMetadataJson = "{\"source\":{\"recurrenceRule\":\"daily\"}}",
            RecurrenceRule = "weekly",
        };
        var providerSubtask = new TaskItem
        {
            Id = "task_json_provider_subtask",
            Title = "Synthetic Todoist subtask",
            ParentId = localTask.Id,
            SourceIntegrationId = IntegrationIds.Todoist,
            SourceExternalId = "synthetic_subtask_external_task",
        };
        await store.UpsertTaskAsync(localTask);
        await store.UpsertTaskAsync(providerTask);
        await store.UpsertTaskAsync(localOverrideTask);
        await store.UpsertTaskAsync(providerSubtask);
        await store.UpsertProjectAsync(new ProjectItem
        {
            Id = "project_json_search",
            Name = "Synthetic searchable project",
            SpaceId = SpaceIds.Default,
            ExternalId = "synthetic_project_external_id",
            ProviderMetadataJson = "{\"provider\":\"synthetic\"}",
        });

        var localShown = await RunAsync("task", "show", localTask.Id, "--format", "json");
        AssertSuccess(localShown);
        using (var json = JsonDocument.Parse(localShown.Stdout))
        {
            var task = json.RootElement.GetProperty("data");
            Assert.Equal("local", task.GetProperty("source").GetString());
            Assert.Contains("title", task.GetProperty("editableFields").EnumerateArray().Select(x => x.GetString()));
            Assert.Equal(
                ["title", "spaceId", "projectId", "parentId", "notes", "status", "priority", "plannedOn", "deadlineOn", "reminderAt", "scheduledStart", "durationMinutes", "labels", "completed", "recurrenceRule"],
                task.GetProperty("editableFields").EnumerateArray().Select(x => x.GetString()!).ToArray());
            Assert.Equal("local", task.GetProperty("recurrenceOwner").GetString());
            Assert.Equal(JsonValueKind.Null, task.GetProperty("updatedAt").ValueKind);
            Assert.Equal(JsonValueKind.Null, task.GetProperty("completedAt").ValueKind);
        }

        var shown = await RunAsync("task", "show", providerTask.Id, "--format", "json");
        AssertSuccess(shown);
        JsonElement shownProviderTask;
        using (var json = JsonDocument.Parse(shown.Stdout))
        {
            var task = json.RootElement.GetProperty("data");
            shownProviderTask = task.Clone();
            Assert.Equal(IntegrationIds.Todoist, task.GetProperty("source").GetString());
            Assert.Contains("notes", task.GetProperty("editableFields").EnumerateArray().Select(x => x.GetString()));
            Assert.Contains("spaceId", task.GetProperty("editableFields").EnumerateArray().Select(x => x.GetString()));
            Assert.Contains("title", task.GetProperty("editableFields").EnumerateArray().Select(x => x.GetString()));
            Assert.Equal(
                ["title", "spaceId", "projectId", "notes", "status", "priority", "plannedOn", "deadlineOn", "reminderAt", "scheduledStart", "durationMinutes", "labels", "completed"],
                task.GetProperty("editableFields").EnumerateArray().Select(x => x.GetString()!).ToArray());
            Assert.Equal(providerTask.CreatedAt, task.GetProperty("createdAt").GetDateTimeOffset());
            Assert.Equal(providerTask.UpdatedAt, task.GetProperty("updatedAt").GetDateTimeOffset());
            Assert.Equal(JsonValueKind.Null, task.GetProperty("completedAt").ValueKind);
            Assert.True(task.GetProperty("isRecurring").GetBoolean());
            Assert.Equal(IntegrationIds.Todoist, task.GetProperty("recurrenceOwner").GetString());
        }

        var subtaskShown = await RunAsync("task", "show", providerSubtask.Id, "--format", "json");
        AssertSuccess(subtaskShown);
        using (var json = JsonDocument.Parse(subtaskShown.Stdout))
        {
            var task = json.RootElement.GetProperty("data");
            Assert.Equal(IntegrationIds.Todoist, task.GetProperty("source").GetString());
            Assert.DoesNotContain("spaceId", task.GetProperty("editableFields").EnumerateArray().Select(x => x.GetString()));
            Assert.Equal(
                ["title", "projectId", "notes", "status", "priority", "plannedOn", "deadlineOn", "reminderAt", "scheduledStart", "durationMinutes", "labels", "completed"],
                task.GetProperty("editableFields").EnumerateArray().Select(x => x.GetString()!).ToArray());
        }

        var overrideShown = await RunAsync("task", "show", localOverrideTask.Id, "--format", "json");
        AssertSuccess(overrideShown);
        using (var json = JsonDocument.Parse(overrideShown.Stdout))
        {
            var task = json.RootElement.GetProperty("data");
            Assert.True(task.GetProperty("isRecurring").GetBoolean());
            Assert.Equal("weekly", task.GetProperty("recurrenceRule").GetString());
            Assert.Equal("local", task.GetProperty("recurrenceOwner").GetString());
        }

        var taskSearch = await RunAsync("search", "Synthetic Todoist recurring", "--format", "json");
        AssertSuccess(taskSearch);
        using (var json = JsonDocument.Parse(taskSearch.Stdout))
        {
            var hit = Assert.Single(json.RootElement.GetProperty("data").EnumerateArray());
            Assert.Equal("task", hit.GetProperty("kind").GetString());
            Assert.True(hit.TryGetProperty("snippet", out _));
            Assert.Equal(providerTask.Id, hit.GetProperty("task").GetProperty("id").GetString());
            Assert.Equal(IntegrationIds.Todoist, hit.GetProperty("task").GetProperty("source").GetString());
            Assert.Equal(JsonSerializer.Serialize(shownProviderTask), JsonSerializer.Serialize(hit.GetProperty("task")));
            Assert.Equal(providerTask.CreatedAt, hit.GetProperty("task").GetProperty("createdAt").GetDateTimeOffset());
            Assert.Equal(providerTask.UpdatedAt, hit.GetProperty("task").GetProperty("updatedAt").GetDateTimeOffset());
            Assert.Equal(JsonValueKind.Null, hit.GetProperty("task").GetProperty("completedAt").ValueKind);
        }

        var projectSearch = await RunAsync("search", "Synthetic searchable project", "--format", "json");
        AssertSuccess(projectSearch);
        using var projectJson = JsonDocument.Parse(projectSearch.Stdout);
        var projectHit = Assert.Single(projectJson.RootElement.GetProperty("data").EnumerateArray());
        Assert.Equal("project", projectHit.GetProperty("kind").GetString());
        var project = projectHit.GetProperty("project");
        Assert.Equal("Synthetic searchable project", project.GetProperty("name").GetString());
        Assert.Equal("project_json_search", project.GetProperty("id").GetString());
        Assert.Equal(SpaceIds.Default, project.GetProperty("spaceId").GetString());
        Assert.Equal(new[] { "id", "spaceId", "name", "description", "color", "icon", "status", "isArchived", "isFavorite" },
            project.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.False(project.TryGetProperty("externalId", out _));
        Assert.False(project.TryGetProperty("providerConnectionId", out _));
        Assert.False(project.TryGetProperty("providerMetadataJson", out _));
    }

    [Fact]
    public async Task Todoist_linked_title_update_succeeds_in_json_and_text_without_personal_cloud()
    {
        var store = await CreateStoreAsync();
        var task = new TaskItem
        {
            Id = "task_cli_provider_title",
            Title = "Synthetic Todoist title",
            SourceIntegrationId = IntegrationIds.Todoist,
            SourceExternalId = "synthetic_cli_title_source",
            SourceProviderTaskId = "synthetic_cli_title_provider_task",
        };
        await store.UpsertTaskAsync(task);

        var result = await RunAsync("task", "update", task.Id, "--title", "Synthetic local title", "--format", "json");

        AssertSuccess(result);
        using (var json = JsonDocument.Parse(result.Stdout))
        {
            var updated = json.RootElement.GetProperty("data");
            Assert.Equal("Synthetic local title", updated.GetProperty("title").GetString());
            Assert.Contains("title", updated.GetProperty("editableFields").EnumerateArray().Select(field => field.GetString()));
        }
        Assert.Equal("Synthetic local title", (await store.GetTaskAsync(task.Id))!.Title);
        Assert.Equal("Synthetic local title", Assert.Single(await store.GetPendingTaskTitleUpdatesAsync(IntegrationIds.Todoist)).Title);

        var textTask = task with
        {
            Id = "task_cli_provider_title_text",
            Title = "Synthetic original title",
            SourceExternalId = "synthetic_cli_title_text_source",
            SourceProviderTaskId = "synthetic_cli_title_text_provider_task",
        };
        await store.UpsertTaskAsync(textTask);
        var textResult = await RunAsync("task", "update", textTask.Id, "--title", "Synthetic text title");
        AssertSuccess(textResult);
        Assert.Contains("Synthetic text title", textResult.Stdout, StringComparison.Ordinal);
        Assert.Equal("Synthetic text title", (await store.GetTaskAsync(textTask.Id))!.Title);
    }

    [Fact]
    public async Task Microsoft_To_Do_title_is_editable_but_only_non_recurring_deadlines_write_back()
    {
        var store = await CreateStoreAsync();
        foreach (var recurring in new[] { false, true })
        {
            var task = new TaskItem
            {
                Id = $"task_cli_todo_{recurring}",
                Title = "Original title",
                DeadlineOn = new(2026, 5, 12),
                SourceIntegrationId = IntegrationIds.MicrosoftToDo,
                SourceExternalId = $"synthetic_cli_todo_{recurring}",
                SourceProviderTaskId = $"list|synthetic_cli_todo_{recurring}",
                SourceMetadataJson = recurring ? """{"recurrenceRule":"weekly"}""" : null,
            };
            await store.UpsertTaskAsync(task);

            var rename = await RunAsync("task", "update", task.Id, "--title", "Edited title", "--format", "json");
            AssertSuccess(rename);
            using var json = JsonDocument.Parse(rename.Stdout);
            var fields = json.RootElement.GetProperty("data").GetProperty("editableFields")
                .EnumerateArray().Select(field => field.GetString()).ToArray();
            Assert.Contains("title", fields);
            var edit = await RunAsync("task", "update", task.Id, "--deadline", "2026-05-20");
            if (recurring)
            {
                Assert.DoesNotContain("deadlineOn", fields);
                Assert.DoesNotContain("plannedOn", fields);
                Assert.Equal(6, edit.ExitCode);
                Assert.Equal(6, (await RunAsync("task", "update", task.Id, "--date", "2026-05-20")).ExitCode);
                Assert.Equal(task.DeadlineOn, (await store.GetTaskAsync(task.Id))!.DeadlineOn);
            }
            else
            {
                Assert.Contains("deadlineOn", fields);
                Assert.Contains("plannedOn", fields);
                AssertSuccess(edit);
                Assert.Equal(new DateOnly(2026, 5, 20), (await store.GetTaskAsync(task.Id))!.DeadlineOn);
            }
        }
        Assert.Equal(2, (await store.GetPendingTaskTitleUpdatesAsync(IntegrationIds.MicrosoftToDo)).Count);
        Assert.Equal(new DateOnly(2026, 5, 20), Assert.Single(await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.MicrosoftToDo)).PlannedOn);
    }

    [Fact]
    public async Task Failed_title_update_is_listed_and_discarded_by_cli()
    {
        var store = await CreateStoreAsync();
        var task = new TaskItem
        {
            Id = "task_cli_failed_title",
            Title = "Synthetic failed title task",
            SourceIntegrationId = IntegrationIds.Todoist,
            SourceExternalId = "synthetic_cli_failed_source",
            SourceProviderTaskId = "synthetic_cli_failed_remote",
        };
        await store.UpsertTaskAsync(task);
        var update = new PendingTaskTitleUpdate
        {
            Id = "title_cli_failed",
            TaskId = task.Id,
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "synthetic_cli_failed_remote",
            Title = "Synthetic failed title",
        };
        await store.QueueTaskTitleUpdateAsync(update);
        Assert.True(await store.RecordPendingProviderWriteErrorAsync(new FailedProviderWrite
        {
            Id = update.Id,
            Type = ProviderWriteTypes.TitleUpdate,
            TaskId = update.TaskId,
            Provider = update.Provider,
            ProviderTaskId = update.ProviderTaskId,
            Title = update.Title,
            CreatedAt = update.CreatedAt,
            FailedAt = DateTimeOffset.UtcNow,
            RetryCount = update.RetryCount,
            ErrorMessage = "Synthetic title failure.",
        }));

        var listed = await RunAsync("sync", "failed", "list", "--format", "json");
        AssertSuccess(listed);
        using (var json = JsonDocument.Parse(listed.Stdout))
        {
            var failed = Assert.Single(json.RootElement.GetProperty("data").EnumerateArray());
            Assert.Equal(ProviderWriteTypes.TitleUpdate, failed.GetProperty("type").GetString());
            Assert.Equal(task.Title, failed.GetProperty("taskTitle").GetString());
        }

        var discarded = await RunAsync("sync", "failed", "discard", update.Id, "--yes", "--format", "json");
        AssertSuccess(discarded);
        Assert.Empty(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
        Assert.Empty(await store.GetPendingTaskTitleUpdatesAsync(IntegrationIds.Todoist));
    }

    [Fact]
    public async Task Task_json_timestamps_are_present_on_single_task_writes()
    {
        _ = await CreateStoreAsync();
        var added = await RunAsync("task", "add", "Synthetic timestamp task", "--format", "json");
        AssertSuccess(added);
        string taskId;
        DateTimeOffset createdAt;
        using (var json = JsonDocument.Parse(added.Stdout))
        {
            var task = json.RootElement.GetProperty("data");
            taskId = task.GetProperty("id").GetString()!;
            createdAt = task.GetProperty("createdAt").GetDateTimeOffset();
            Assert.True(task.GetProperty("updatedAt").GetDateTimeOffset() >= createdAt);
            Assert.Equal(JsonValueKind.Null, task.GetProperty("completedAt").ValueKind);
        }

        var updated = await RunAsync("task", "update", taskId, "--notes", "Synthetic update", "--format", "json");
        AssertSuccess(updated);
        using (var json = JsonDocument.Parse(updated.Stdout))
        {
            var task = json.RootElement.GetProperty("data");
            Assert.Equal(createdAt, task.GetProperty("createdAt").GetDateTimeOffset());
            Assert.True(task.GetProperty("updatedAt").GetDateTimeOffset() >= createdAt);
            Assert.Equal(JsonValueKind.Null, task.GetProperty("completedAt").ValueKind);
        }

        var completed = await RunAsync("task", "complete", taskId, "--format", "json");
        AssertSuccess(completed);
        using (var json = JsonDocument.Parse(completed.Stdout))
        {
            var task = json.RootElement.GetProperty("data");
            Assert.True(task.GetProperty("completedAt").GetDateTimeOffset() >= createdAt);
            Assert.True(task.GetProperty("updatedAt").GetDateTimeOffset() >= createdAt);
        }

        var reopened = await RunAsync("task", "reopen", taskId, "--format", "json");
        AssertSuccess(reopened);
        using var reopenedJson = JsonDocument.Parse(reopened.Stdout);
        Assert.Equal(JsonValueKind.Null, reopenedJson.RootElement.GetProperty("data").GetProperty("completedAt").ValueKind);
    }

    [Fact]
    public async Task Provider_completedAt_projection_uses_the_stored_timestamp_and_help_clarifies_its_meaning()
    {
        var store = await CreateStoreAsync();
        var observedAt = new DateTimeOffset(2027, 4, 5, 6, 7, 8, TimeSpan.Zero);
        var providerTask = new TaskItem
        {
            Id = "task_provider_completion_observed",
            Title = "Synthetic provider-completed task",
            SourceIntegrationId = IntegrationIds.Todoist,
            SourceExternalId = "synthetic_completed_source",
            CompletionState = TaskCompletionState.Completed,
            CompletedAt = observedAt,
        };
        await store.UpsertTaskAsync(providerTask);
        var providerTaskWithoutTimestamp = providerTask with
        {
            Id = "task_provider_completion_without_timestamp",
            SourceExternalId = "synthetic_completion_without_timestamp",
            CompletedAt = null,
        };
        await store.UpsertTaskAsync(providerTaskWithoutTimestamp);

        var shown = await RunAsync("task", "show", providerTask.Id, "--format", "json");
        AssertSuccess(shown);
        using (var json = JsonDocument.Parse(shown.Stdout))
        {
            Assert.Equal(observedAt, json.RootElement.GetProperty("data").GetProperty("completedAt").GetDateTimeOffset());
        }

        var shownWithoutTimestamp = await RunAsync("task", "show", providerTaskWithoutTimestamp.Id, "--format", "json");
        AssertSuccess(shownWithoutTimestamp);
        using (var json = JsonDocument.Parse(shownWithoutTimestamp.Stdout))
        {
            Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("data").GetProperty("completedAt").ValueKind);
        }

        var help = await RunAsync("task", "show", "--help");
        AssertSuccess(help);
        Assert.Contains("sync observed completion", help.Stdout, StringComparison.Ordinal);
        Assert.Contains("null when unset", help.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Task_list_filters_and_sorts_by_created_utc_date_without_changing_tsv_v1()
    {
        var store = await CreateStoreAsync();
        var tieTimestamp = new DateTimeOffset(2027, 1, 1, 10, 0, 0, TimeSpan.Zero);
        var tasks = new[]
        {
            new TaskItem { Id = "task_created_before", Title = "Before UTC day", CreatedAt = new DateTimeOffset(2027, 1, 1, 0, 30, 0, TimeSpan.FromHours(2)) },
            new TaskItem { Id = "task_created_start", Title = "At lower boundary", CreatedAt = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero) },
            new TaskItem { Id = "task_created_tie_a", Title = "First tied task", CreatedAt = tieTimestamp },
            new TaskItem { Id = "task_created_tie_b", Title = "Provider tied task", CreatedAt = new DateTimeOffset(2027, 1, 1, 5, 0, 0, TimeSpan.FromHours(-5)), SourceIntegrationId = IntegrationIds.Todoist, SourceExternalId = "synthetic_tie_source" },
            new TaskItem { Id = "task_created_end", Title = "At upper UTC day", CreatedAt = new DateTimeOffset(2027, 1, 2, 23, 59, 59, TimeSpan.Zero).AddTicks(TimeSpan.TicksPerSecond - 1) },
            new TaskItem { Id = "task_created_after", Title = "After UTC day", CreatedAt = new DateTimeOffset(2027, 1, 3, 0, 0, 0, TimeSpan.Zero) },
        };
        foreach (var task in tasks) await store.UpsertTaskAsync(task);
        var providerRevision = (await store.GetTaskAsync("task_created_tie_b"))!.Revision;

        var oldestFirst = await RunAsync("task", "list", "--view", "all", "--sort", "created", "--created-after", "2027-01-01", "--created-before", "2027-01-02", "--format", "json");
        AssertSuccess(oldestFirst);
        using (var json = JsonDocument.Parse(oldestFirst.Stdout))
        {
            Assert.Equal(
                ["task_created_start", "task_created_tie_a", "task_created_tie_b", "task_created_end"],
                json.RootElement.GetProperty("data").EnumerateArray().Select(task => task.GetProperty("id").GetString()!).ToArray());
            Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("data")[0].GetProperty("updatedAt").ValueKind);
        }

        var newestFirst = await RunAsync("task", "list", "--view", "all", "--sort", "created", "--desc", "--created-after", "2027-01-01", "--created-before", "2027-01-02", "--format", "json");
        AssertSuccess(newestFirst);
        using (var json = JsonDocument.Parse(newestFirst.Stdout))
        {
            Assert.Equal(
                ["task_created_end", "task_created_tie_a", "task_created_tie_b", "task_created_start"],
                json.RootElement.GetProperty("data").EnumerateArray().Select(task => task.GetProperty("id").GetString()!).ToArray());
        }

        var oneUtcDay = await RunAsync("task", "list", "--view", "all", "--created-after", "2027-01-01", "--created-before", "2027-01-01", "--sort", "created", "--format", "json");
        AssertSuccess(oneUtcDay);
        using (var json = JsonDocument.Parse(oneUtcDay.Stdout))
        {
            Assert.Equal(
                ["task_created_start", "task_created_tie_a", "task_created_tie_b"],
                json.RootElement.GetProperty("data").EnumerateArray().Select(task => task.GetProperty("id").GetString()!).ToArray());
        }

        var help = await RunAsync("task", "list", "--help");
        AssertSuccess(help);
        Assert.Contains("--created-after", help.Stdout, StringComparison.Ordinal);
        Assert.Contains("UTC calendar-date", help.Stdout, StringComparison.Ordinal);
        var tsv = await RunAsync("task", "list", "--view", "all", "--format", "tsv");
        AssertSuccess(tsv);
        Assert.Equal("schema_version\tid\ttitle\tstatus\tpriority\tplanned_on\tcompleted", tsv.Stdout.Split('\n')[0].TrimEnd('\r'));
        Assert.Equal(tieTimestamp, (await store.GetTaskAsync("task_created_tie_a"))!.CreatedAt);
        Assert.Equal(providerRevision, (await store.GetTaskAsync("task_created_tie_b"))!.Revision);
    }

    [Fact]
    public async Task Task_delete_dry_run_is_read_only_and_delete_reports_title_and_subtask_count()
    {
        var store = await CreateStoreAsync();
        var parent = new TaskItem { Id = "task_delete_preview", Title = "Synthetic parent task" };
        var child = new TaskItem { Id = "task_delete_preview_child", Title = "Synthetic child task", ParentId = parent.Id };
        var grandchild = new TaskItem { Id = "task_delete_preview_grandchild", Title = "Synthetic grandchild task", ParentId = child.Id };
        await store.UpsertTaskAsync(parent);
        await store.UpsertTaskAsync(child);
        await store.UpsertTaskAsync(grandchild);

        var preview = await RunAsync("task", "delete", parent.Id, "--dry-run", "--format", "json");
        AssertSuccess(preview);
        using (var json = JsonDocument.Parse(preview.Stdout))
        {
            var data = json.RootElement.GetProperty("data");
            Assert.Equal(parent.Title, data.GetProperty("title").GetString());
            Assert.Equal(2, data.GetProperty("subtaskCount").GetInt32());
        }
        Assert.NotNull(await store.GetTaskAsync(parent.Id));
        Assert.NotNull(await store.GetTaskAsync(child.Id));
        Assert.NotNull(await store.GetTaskAsync(grandchild.Id));

        var staleRevision = await RunAsync("task", "delete", parent.Id, "--dry-run", "--revision", "999");
        Assert.NotEqual(0, staleRevision.ExitCode);
        Assert.NotNull(await store.GetTaskAsync(parent.Id));

        var deleted = await RunAsync("task", "delete", parent.Id, "--yes", "--format", "json");
        AssertSuccess(deleted);
        using var result = JsonDocument.Parse(deleted.Stdout);
        var deletedData = result.RootElement.GetProperty("data");
        Assert.Equal(parent.Title, deletedData.GetProperty("title").GetString());
        Assert.Equal(2, deletedData.GetProperty("deletedSubtaskCount").GetInt32());
        Assert.Null(await store.GetTaskAsync(parent.Id));
        Assert.Null(await store.GetTaskAsync(child.Id));
        Assert.Null(await store.GetTaskAsync(grandchild.Id));

        var trash = await RunAsync("task", "list", "--view", "deleted", "--format", "json");
        AssertSuccess(trash);
        using var trashJson = JsonDocument.Parse(trash.Stdout);
        Assert.Equal(3, trashJson.RootElement.GetProperty("data").GetArrayLength());
        AssertSuccess(await RunAsync("task", "restore", parent.Id));
        Assert.Equal(parent.Id, (await store.GetTaskAsync(child.Id))!.ParentId);
        Assert.Equal(child.Id, (await store.GetTaskAsync(grandchild.Id))!.ParentId);

        var textDeletedTask = new TaskItem { Id = "task_delete_text_id", Title = "Synthetic text deletion" };
        await store.UpsertTaskAsync(textDeletedTask);
        var textDeleted = await RunAsync("task", "delete", textDeletedTask.Id, "--yes");
        AssertSuccess(textDeleted);
        Assert.Contains($"id  {textDeletedTask.Id}", textDeleted.Stdout, StringComparison.Ordinal);

        var providerParent = new TaskItem { Id = "task_delete_provider_parent", Title = "Synthetic local parent" };
        var localGrandchild = new TaskItem
        {
            Id = "task_delete_provider_grandchild",
            Title = "Synthetic local grandchild",
        };
        await store.UpsertTaskAsync(providerParent);
        var providerSource = new ProviderSourceItem
        {
            Id = "source_delete_preview",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "synthetic_delete_provider_task",
            ProviderTaskId = "synthetic_delete_provider_task",
            Title = "Synthetic provider-linked task",
        };
        await store.UpsertProviderSourceItemAsync(providerSource);
        var providerTask = await store.AdoptProviderSourceItemAsync(providerSource.Id, SpaceIds.Default);
        Assert.NotNull(providerTask);
        await store.UpsertTaskAsync(providerTask with { ParentId = providerParent.Id });
        await store.UpsertTaskAsync(localGrandchild with { ParentId = providerTask.Id });
        var providerPreview = await RunAsync("task", "delete", providerParent.Id, "--dry-run");
        Assert.Equal(6, providerPreview.ExitCode);
        var providerDelete = await RunAsync("task", "delete", providerParent.Id, "--yes");
        Assert.Equal(6, providerDelete.ExitCode);
        Assert.NotNull(await store.GetTaskAsync(providerParent.Id));
        Assert.NotNull(await store.GetTaskAsync(providerTask.Id));
        Assert.NotNull(await store.GetTaskAsync(localGrandchild.Id));
    }

    [Fact]
    public async Task Space_project_and_label_list_text_rows_remain_unlabeled_while_mutations_have_field_labels()
    {
        var store = await CreateStoreAsync();
        await store.UpsertProjectAsync(new ProjectItem { Id = "project_text_test", Name = "Synthetic project", SpaceId = SpaceIds.Default });
        await store.UpsertLabelAsync(new LabelItem { Id = "label_text_test", Name = "Synthetic label" });
        foreach (var command in new[] { "space", "project", "label" })
        {
            var result = await RunAsync(command, "list");
            AssertSuccess(result);
            var lines = result.Stdout.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            Assert.NotEmpty(lines);
            Assert.All(lines, line => Assert.DoesNotContain("id  ", line, StringComparison.Ordinal));
            AssertTsvSchema(await RunAsync(command, "list", "--format", "tsv"),
                command == "label" ? ["id", "name", "detail", "space_id"] : ["id", "name", "detail"]);
        }
        var jsonList = await RunAsync("label", "list", "--format", "json");
        AssertSuccess(jsonList);
        using (var json = JsonDocument.Parse(jsonList.Stdout))
        {
            var row = Assert.Single(json.RootElement.GetProperty("data").EnumerateArray());
            Assert.True(row.TryGetProperty("id", out _));
            Assert.True(row.TryGetProperty("name", out _));
            Assert.True(row.TryGetProperty("detail", out _));
        }

        var createdSpace = await RunAsync("space", "create", "Synthetic space");
        AssertSuccess(createdSpace);
        AssertSeparateTextFields(createdSpace.Stdout, ["id", "name", "color", "icon", "sort order", "archived"]);
        var createdProject = await RunAsync("project", "create", "Synthetic created project", "--space", SpaceIds.Default);
        AssertSuccess(createdProject);
        AssertSeparateTextFields(createdProject.Stdout, ["id", "space", "name", "description", "color", "icon", "status", "archived", "favorite"]);
        var createdLabel = await RunAsync("label", "create", "Synthetic created label");
        AssertSuccess(createdLabel);
        AssertSeparateTextFields(createdLabel.Stdout, ["id", "name", "color", "description", "space"]);
        var createdLabelId = createdLabel.Stdout.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)[0][4..];
        var deletedLabel = await RunAsync("label", "delete", createdLabelId, "--yes");
        AssertSuccess(deletedLabel);
        AssertSeparateTextFields(deletedLabel.Stdout, ["deleted", "id"]);

        static void AssertSeparateTextFields(string output, IReadOnlyList<string> expectedFields)
        {
            var lines = output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(expectedFields, lines.Select(line => line.Split("  ", 2)[0]).ToArray());
            Assert.All(lines, line => Assert.Equal(2, line.Split("  ", 2).Length));
        }
    }

    [Fact]
    public async Task Root_help_documents_statuses_and_named_color_format()
    {
        var help = await RunAsync("--help");
        AssertSuccess(help);
        Assert.Contains("none (unassigned)", help.Stdout);
        Assert.Contains("#RRGGBB", help.Stdout);

        var showHelp = await RunAsync("task", "show", "--help");
        AssertSuccess(showHelp);
        Assert.Contains("editableFields", showHelp.Stdout, StringComparison.Ordinal);
        Assert.Contains("CLI-mutable task JSON fields", showHelp.Stdout, StringComparison.Ordinal);
        Assert.Contains("Todoist and Microsoft To Do titles can be edited and queued for sync", showHelp.Stdout, StringComparison.Ordinal);
        Assert.Contains("Provider-linked parent relationships are source-owned", showHelp.Stdout, StringComparison.Ordinal);

        var updateHelp = await RunAsync("task", "update", "--help");
        AssertSuccess(updateHelp);
        Assert.Contains("fields supported by task show editableFields", updateHelp.Stdout, StringComparison.Ordinal);
        Assert.Contains("Set task JSON status", updateHelp.Stdout, StringComparison.Ordinal);
        Assert.Contains("Todoist and Microsoft To Do title changes are queued for sync", updateHelp.Stdout, StringComparison.Ordinal);
        Assert.Contains("Dates on recurring Microsoft To Do tasks are read-only", updateHelp.Stdout, StringComparison.Ordinal);
        Assert.Contains("provider-linked subtasks cannot move alone", updateHelp.Stdout, StringComparison.Ordinal);
        Assert.Contains("Provider-linked parent relationships are source-owned", updateHelp.Stdout, StringComparison.Ordinal);
    }
}
