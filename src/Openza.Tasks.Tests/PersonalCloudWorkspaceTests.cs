using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Core.Sync;

namespace Openza.Tasks.Tests;

public sealed class PersonalCloudWorkspaceTests : IDisposable
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bulk_label_undo_after_own_echo_conflicts_only_when_task_was_edited_again(bool editedAgain)
    {
        var store = Store();
        await store.InitializeAsync();
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, true);
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Page(1, [Space()], [Project()], [TaskRecord()]));
        var cloud = new PersonalCloudConnectionProfile
        {
            InstanceId = Instance, DeviceId = Device, ArtifactVersion = "test",
            ConnectedAt = DateTimeOffset.UtcNow, ServiceOrigin = new Uri("https://synthetic.invalid"),
        };
        var service = new TaskApplicationService(store, () => cloud);
        var result = await service.EditTasksAsync(["task_test"], new UpdateTaskRequest
        {
            TaskId = "task_test", Labels = OptionalValue<IReadOnlyList<string>>.Set([]),
        });
        Assert.Null(Assert.Single(result.Items).Error);
        var patch = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        Assert.Equal("task.patch", patch.Operation);
        await AckAsync(store, patch);
        var echo = Page(2, tasks: [With(TaskRecord(version: 2), ("labels", Array.Empty<object>()), ("updatedAt", Stamp))])
            .Replace("mutation_workspace_2", patch.MutationId, StringComparison.Ordinal)
            .Replace("entity_workspace_test", patch.EntityId, StringComparison.Ordinal);
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, echo);
        if (editedAgain)
            await store.UpsertTaskAsync((await store.GetTaskAsync("task_test"))! with { Title = "An intervening edit" });

        var undone = Assert.Single(await service.UndoTasksAsync(result.Undo));
        Assert.Equal(editedAgain, undone.Error is not null);
        Assert.Equal(!editedAgain, (await store.GetTaskAsync("task_test"))!.Labels.Any());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bulk_space_move_undo_after_own_tree_echo_conflicts_only_when_a_subtask_changed(bool changedRemotely)
    {
        var store = Store();
        await store.InitializeAsync();
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, true);
        var child = With(TaskRecord("task_child"), ("parentId", "task_test"));
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device,
            Page(1, [Space(), Space("space_other", name: "Other")], [Project()], [TaskRecord(), child]));
        var cloud = new PersonalCloudConnectionProfile
        {
            InstanceId = Instance, DeviceId = Device, ArtifactVersion = "test",
            ConnectedAt = DateTimeOffset.UtcNow, ServiceOrigin = new Uri("https://synthetic.invalid"),
        };
        var service = new TaskApplicationService(store, () => cloud);
        var result = await service.EditTasksAsync(["task_test"], new UpdateTaskRequest
        {
            TaskId = "task_test", Space = OptionalValue<string?>.Set("space_other"),
        });
        Assert.Null(Assert.Single(result.Items).Error);
        var move = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        Assert.Equal("task.moveTree", move.Operation);
        await AckAsync(store, move);
        (string, object?)[] moved = [("spaceId", "space_other"), ("projectId", null), ("entityVersion", 2L), ("updatedAt", Stamp)];
        var movedChild = With(child, moved);
        if (changedRemotely) movedChild = With(movedChild, ("notes", "Changed on another device"));
        var echo = Page(2, tasks: [With(TaskRecord(), moved), movedChild])
            .Replace("mutation_workspace_2", move.MutationId, StringComparison.Ordinal)
            .Replace("entity_workspace_test", move.EntityId, StringComparison.Ordinal);
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, echo);

        var undone = await service.UndoTasksAsync(result.Undo);

        // A conflict on the subtask reports the root and the subtask as not undone.
        Assert.Equal(changedRemotely ? 2 : 1, undone.Count);
        Assert.All(undone, item => Assert.Equal(changedRemotely, item.Error is not null));
        foreach (var id in new[] { "task_test", "task_child" })
            Assert.Equal(changedRemotely ? "space_other" : "space_test", (await store.GetTaskAsync(id))!.SpaceId);
        if (!changedRemotely)
            Assert.Equal("project_test", (await store.GetTaskAsync("task_child"))!.ProjectId);
    }

    [Fact]
    public async Task Many_bulk_label_edits_fit_the_daily_budget_and_do_not_stall_a_later_edit()
    {
        var store = Store();
        await store.InitializeAsync();
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, true);
        var ids = Enumerable.Range(1, 25).Select(i => $"task_{i:00}").ToArray();
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Page(1, [Space()], [Project()],
            ids.Append("task_unrelated").Select(id => TaskRecord(id)).ToArray()));
        var cloud = new PersonalCloudConnectionProfile
        {
            InstanceId = Instance, DeviceId = Device, ArtifactVersion = "test",
            ConnectedAt = DateTimeOffset.UtcNow, ServiceOrigin = new Uri("https://synthetic.invalid"),
        };
        var service = new TaskApplicationService(store, () => cloud);
        var result = await service.EditTasksAsync(ids, new UpdateTaskRequest
        {
            TaskId = ids[0], Labels = OptionalValue<IReadOnlyList<string>>.Set([]),
        });
        Assert.All(result.Items, item => Assert.Null(item.Error));
        await service.UpdateTaskAsync(new UpdateTaskRequest { TaskId = "task_unrelated", Notes = OptionalValue<string?>.Set("Later edit") });

        var pending = await store.GetPendingPersonalCloudOutboxAsync(Instance, Device);

        Assert.Equal(26, pending.Count);
        Assert.Equal("task_unrelated", pending[^1].EntityId);
        var total = 0L;
        foreach (var entry in pending)
        {
            using var json = JsonDocument.Parse(entry.CanonicalJson);
            if (entry.EntityId != "task_unrelated")
                Assert.Equal(1, json.RootElement.GetProperty("payload").GetProperty("priorLabelBound").GetInt32());
            total += PersonalCloudMutationCost.ForBudget(json.RootElement, PersonalCloudMutationCost.DailyWriteCredits);
        }
        Assert.InRange(total, 1, PersonalCloudMutationCost.DailyWriteCredits);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bulk_deadline_undo_restores_the_exact_microsoft_to_do_deadline(bool clear)
    {
        var store = Store();
        await store.InitializeAsync();
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, true);
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Page(1, [Space()], [Project()], []));
        var exact = new DateTimeOffset(2026, 5, 10, 12, 30, 0, TimeSpan.Zero);
        await store.UpsertTaskAsync(new Openza.Tasks.Core.Models.TaskItem
        {
            Id = "task_todo", Title = "Synthetic To Do task", SpaceId = "space_test", DeadlineAt = exact,
            SourceIntegrationId = Openza.Tasks.Core.Models.IntegrationIds.MicrosoftToDo,
            SourceExternalId = "synthetic_source", SourceProviderTaskId = "synthetic_list|synthetic_task",
        });
        var cloud = new PersonalCloudConnectionProfile
        {
            InstanceId = Instance, DeviceId = Device, ArtifactVersion = "test",
            ConnectedAt = DateTimeOffset.UtcNow, ServiceOrigin = new Uri("https://synthetic.invalid"),
        };
        var service = new TaskApplicationService(store, () => cloud);
        var before = (await store.GetTaskAsync("task_todo"))!;
        var date = DateOnly.FromDateTime(exact.LocalDateTime).AddDays(2);
        var result = await service.EditTasksAsync([before.Id], new UpdateTaskRequest
        {
            TaskId = before.Id, DeadlineOn = OptionalValue<DateOnly?>.Set(clear ? null : date),
        });
        Assert.Null(Assert.Single(result.Items).Error);

        Assert.Null(Assert.Single(await service.UndoTasksAsync(result.Undo)).Error);

        var restored = (await store.GetTaskAsync(before.Id))!;
        Assert.Equal((before.DeadlineOn, before.DeadlineAt), (restored.DeadlineOn, restored.DeadlineAt));
        var write = Assert.Single(await store.GetPendingTaskDateUpdatesAsync(Openza.Tasks.Core.Models.IntegrationIds.MicrosoftToDo));
        Assert.Equal(exact, write.PlannedAt);
        var last = (await store.GetPendingPersonalCloudOutboxAsync(Instance, Device))[^1];
        using var json = JsonDocument.Parse(last.CanonicalJson);
        Assert.Equal("2026-05-10T12:30:00.000Z", json.RootElement.GetProperty("payload").GetProperty("fields").GetProperty("deadlineAt").GetString());
    }

    [Fact]
    public async Task Exact_deadline_undo_on_an_older_cloud_says_it_needs_updating()
    {
        var store = Store();
        await store.InitializeAsync();
        var exact = new DateTimeOffset(2026, 5, 10, 12, 30, 0, TimeSpan.Zero);
        await store.UpsertTaskAsync(new Openza.Tasks.Core.Models.TaskItem
        {
            Id = "task_exact", Title = "Synthetic exact deadline", SpaceId = "space_default", DeadlineAt = exact,
        });
        var cloud = new PersonalCloudConnectionProfile
        {
            InstanceId = Instance, DeviceId = Device, ArtifactVersion = "test",
            ConnectedAt = DateTimeOffset.UtcNow, ServiceOrigin = new Uri("https://synthetic.invalid"),
        };
        var service = new TaskApplicationService(store, () => cloud);
        var result = await service.EditTasksAsync(["task_exact"], new UpdateTaskRequest
        {
            TaskId = "task_exact",
            DeadlineOn = OptionalValue<DateOnly?>.Set(DateOnly.FromDateTime(exact.LocalDateTime).AddDays(2)),
        });
        Assert.Null(Assert.Single(result.Items).Error);
        var changed = (await store.GetTaskAsync("task_exact"))!;

        var undone = Assert.Single(await service.UndoTasksAsync(result.Undo));

        Assert.Equal("Your Personal Cloud needs updating before it can save an exact deadline time. Nothing was changed.", undone.Error);
        var after = (await store.GetTaskAsync("task_exact"))!;
        Assert.Equal((changed.DeadlineOn, changed.DeadlineAt), (after.DeadlineOn, after.DeadlineAt));
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    // A desktop that only received the linked task from the cloud holds the descriptor itself.
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    public async Task Own_tree_echo_keeps_the_revision_of_linked_tasks(bool linkedChild, bool sourceChanged, bool importedHere)
    {
        var store = Store();
        await store.InitializeAsync();
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, true);
        object Source(string external, string title) => new
        {
            integrationKind = "todoist",
            externalIdHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes($"todoist:{external}"))).ToLowerInvariant(),
            sourceUrl = (string?)null, title, description = (string?)null, projectName = (string?)null, priority = 2,
            plannedOn = (string?)null, plannedAt = (string?)null, deadlineOn = (string?)null, deadlineAt = (string?)null,
            recurrenceRule = (string?)null, refreshedAt = Stamp,
        };
        object Linked(string id, string external) =>
            With(TaskRecord(id), ("source", Source(external, "Provider title")), ("sourceOwnerDeviceId", Device));
        var root = Linked("task_test", "root_source");
        var records = new List<object> { root };
        if (linkedChild) records.Add(With(Linked("task_child", "child_source"), ("parentId", "task_test")));
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device,
            Page(1, [Space(), Space("space_other", name: "Other")], [Project()], records.ToArray()));
        var externals = new Dictionary<string, string> { ["task_test"] = "root_source" };
        if (linkedChild) externals["task_child"] = "child_source";
        // The shape this desktop writes when it imports or refreshes a provider task.
        foreach (var external in externals.Values.Where(_ => importedHere))
            await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
            {
                Id = $"source_{external}", IntegrationId = IntegrationIds.Todoist, ProviderConnectionId = "todoist_default",
                ExternalId = external, ProviderTaskId = external, Title = "Provider title", Priority = 2,
            });
        foreach (var (id, external) in externals.Where(_ => importedHere))
            await store.UpsertTaskAsync((await store.GetTaskAsync(id))! with
            {
                SourceConnectionId = "todoist_default", SourceExternalId = external, SourceProviderTaskId = external,
                SourceMetadataJson = System.Text.Json.JsonSerializer.Serialize(new
                {
                    source = new { IntegrationId = "todoist", ExternalId = external, RecurrenceRule = (string?)null, synced_at = Stamp },
                }),
            });
        var cloud = new PersonalCloudConnectionProfile
        {
            InstanceId = Instance, DeviceId = Device, ArtifactVersion = "test",
            ConnectedAt = DateTimeOffset.UtcNow, ServiceOrigin = new Uri("https://synthetic.invalid"),
        };
        var service = new TaskApplicationService(store, () => cloud);
        TaskBulkResult? result = null;
        // A linked subtask can only move with its parent, which bulk actions refuse.
        if (linkedChild) await service.MoveTaskToSpaceAsync("task_test", "space_other");
        else result = await service.EditTasksAsync(["task_test"], new UpdateTaskRequest
        {
            TaskId = "task_test", Space = OptionalValue<string?>.Set("space_other"),
        });
        var move = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        Assert.Equal("task.moveTree", move.Operation);
        await AckAsync(store, move);
        var moved = new Dictionary<string, long>();
        foreach (var id in externals.Keys) moved[id] = (await store.GetTaskAsync(id))!.Revision;
        var echoed = externals.Select(pair => With(pair.Key == "task_test" ? root : records[1],
            ("spaceId", "space_other"), ("projectId", null), ("entityVersion", 2L), ("updatedAt", Stamp),
            ("source", Source(pair.Value, sourceChanged ? "Renamed by the provider" : "Provider title")))).ToArray();
        var echo = Page(2, tasks: echoed)
            .Replace("mutation_workspace_2", move.MutationId, StringComparison.Ordinal)
            .Replace("entity_workspace_test", move.EntityId, StringComparison.Ordinal);

        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, echo);

        foreach (var id in externals.Keys)
            Assert.Equal(moved[id] + (sourceChanged ? 1 : 0), (await store.GetTaskAsync(id))!.Revision);
        if (result is null) return;
        var undone = Assert.Single(await service.UndoTasksAsync(result.Undo));
        Assert.Equal(sourceChanged, undone.Error is not null);
        Assert.Equal(sourceChanged ? "space_other" : "space_test", (await store.GetTaskAsync("task_test"))!.SpaceId);
    }

    [Fact]
    public async Task Stale_label_bound_conflict_parks_that_edit_and_later_edits_still_send()
    {
        var store = Store();
        await store.InitializeAsync();
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, true);
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device,
            Page(1, [Space()], [Project()], [TaskRecord(), TaskRecord("task_later")]));
        var cloud = new PersonalCloudConnectionProfile
        {
            InstanceId = Instance, DeviceId = Device, ArtifactVersion = "test",
            ConnectedAt = DateTimeOffset.UtcNow, ServiceOrigin = new Uri("https://synthetic.invalid"),
        };
        var service = new TaskApplicationService(store, () => cloud);
        await service.EditTasksAsync(["task_test"], new UpdateTaskRequest
        {
            TaskId = "task_test", Labels = OptionalValue<IReadOnlyList<string>>.Set([]),
        });
        var patch = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        await service.UpdateTaskAsync(new UpdateTaskRequest { TaskId = "task_later", Notes = OptionalValue<string?>.Set("Later edit") });

        // The Worker answers a bound below its stored label count with version_conflict.
        Assert.True(await store.ParkPersonalCloudTaskConflictAsync(patch));

        Assert.Equal("task_later", Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device)).EntityId);
        Assert.Empty((await store.GetTaskAsync("task_test"))!.Labels);
    }

    [Fact]
    public async Task Full_record_keeps_the_authoritative_cloud_modification_time()
    {
        var store = Store(); await store.InitializeAsync();
        const string updated = "2026-10-17T10:00:00.000Z";
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device,
            Page(1, [Space()], [Project()], [With(TaskRecord(), ("updatedAt", updated))]));
        Assert.Equal(DateTimeOffset.Parse(updated), (await store.GetTaskAsync("task_test"))!.UpdatedAt);
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device,
            Page(2, tasks: [With(TaskRecord(version: 2), ("updatedAt", (object?)null))]));
        Assert.Null((await store.GetTaskAsync("task_test"))!.UpdatedAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Workspace_echo_keeps_provider_owned_title_with_pending_or_failed_write(bool failed)
    {
        var store = Store(); await store.InitializeAsync();
        var task = new TaskItem
        {
            Id = "task_provider_title", Title = "Synthetic updated title", SpaceId = SpaceIds.Default,
            SourceIntegrationId = IntegrationIds.Todoist, SourceExternalId = "synthetic-source",
            SourceProviderTaskId = "synthetic-provider-task", SourceTitle = "Synthetic old title",
        };
        await store.UpsertTaskAsync(task);
        var update = new PendingTaskTitleUpdate
        {
            Id = "pending_provider_title", TaskId = task.Id, Provider = IntegrationIds.Todoist,
            ProviderTaskId = "synthetic-provider-task", Title = task.Title,
        };
        await store.QueueTaskTitleUpdateAsync(update);
        if (failed)
        {
            Assert.True(await store.TryUpdatePendingTaskTitleUpdateRetryCountAsync(update, TaskSyncEngine.MaxProviderWriteAttempts));
            Assert.True(await store.MovePendingTaskTitleUpdateToFailedAsync(
                update with { RetryCount = TaskSyncEngine.MaxProviderWriteAttempts }, "Synthetic provider failure.", DateTimeOffset.UtcNow));
        }

        var record = JsonSerializer.SerializeToNode(TaskRecord(task.Id))!.AsObject();
        record["title"] = "Synthetic old title";
        record["priority"] = 1;
        record["source"] = JsonNode.Parse(PersonalCloudK0Codec.Serialize(PersonalCloudK0Mapper.CreateSafeSourceDescriptor(task)!));
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device,
            Page(1, [Space()], [Project()], [record]));

        var updated = (await store.GetTaskAsync(task.Id))!;
        Assert.Equal("Synthetic updated title", updated.Title);
        Assert.Equal(1, updated.Priority);
        Assert.Equal(failed ? 0 : 1, (await store.GetPendingTaskTitleUpdatesAsync(IntegrationIds.Todoist)).Count);
        Assert.Equal(failed ? 1 : 0, (await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist)).Count);
    }

    [Fact]
    public async Task Workspace_echo_keeps_local_title_for_the_same_provider_source_without_pending_write()
    {
        var store = Store(); await store.InitializeAsync();
        var task = new TaskItem
        {
            Id = "task_same_source_title", Title = "Synthetic local title", SpaceId = SpaceIds.Default,
            SourceIntegrationId = IntegrationIds.Todoist, SourceExternalId = "synthetic-same-source",
            SourceProviderTaskId = "synthetic-same-provider-task", SourceTitle = "Synthetic old source title",
        };
        await store.UpsertTaskAsync(task);
        var record = JsonSerializer.SerializeToNode(TaskRecord(task.Id))!.AsObject();
        record["title"] = "Synthetic stale cloud title";
        record["source"] = JsonNode.Parse(PersonalCloudK0Codec.Serialize(PersonalCloudK0Mapper.CreateSafeSourceDescriptor(task)!));

        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Page(1, [Space()], [Project()], [record]));

        var updated = (await store.GetTaskAsync(task.Id))!;
        Assert.Equal("Synthetic local title", updated.Title);
        Assert.Equal(IntegrationIds.Todoist, updated.SourceIntegrationId);
    }

    [Fact]
    public async Task Workspace_echo_ignores_orphan_title_diagnostic_without_pending_intent()
    {
        var store = Store(); await store.InitializeAsync();
        var task = new TaskItem { Id = "task_orphan_title_diagnostic", Title = "Synthetic local title", IntegrationId = IntegrationIds.Local };
        await store.UpsertTaskAsync(task);
        var update = new PendingTaskTitleUpdate
        {
            Id = "orphan_title_diagnostic", TaskId = task.Id, Provider = IntegrationIds.Todoist,
            ProviderTaskId = "synthetic-orphan-provider-task", Title = "Synthetic local title",
        };
        await store.QueueTaskTitleUpdateAsync(update);
        Assert.True(await store.RecordPendingProviderWriteErrorAsync(new FailedProviderWrite
        {
            Id = update.Id, Type = ProviderWriteTypes.TitleUpdate, TaskId = update.TaskId,
            Provider = update.Provider, ProviderTaskId = update.ProviderTaskId, Title = update.Title,
            CreatedAt = update.CreatedAt, FailedAt = DateTimeOffset.UtcNow,
            ErrorMessage = "Authentication required (HTTP 401). Reconnect the provider account; this write remains queued.",
        }));
        await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync();
            var delete = connection.CreateCommand();
            delete.CommandText = "DELETE FROM pending_task_title_updates WHERE id=@id";
            delete.Parameters.AddWithValue("@id", update.Id);
            await delete.ExecuteNonQueryAsync();
        }

        var record = JsonSerializer.SerializeToNode(TaskRecord(task.Id))!.AsObject();
        record["title"] = "Synthetic cloud title";
        record["source"] = null;
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Page(1, [Space()], [Project()], [record]));

        Assert.Equal("Synthetic cloud title", (await store.GetTaskAsync(task.Id))!.Title);
        Assert.DoesNotContain("this write remains queued", Assert.Single(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist)).ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Workspace_unlink_applies_title_from_the_incoming_cloud_record()
    {
        var store = Store(); await store.InitializeAsync();
        var task = new TaskItem
        {
            Id = "task_unlinked_title", Title = "Synthetic old title", SpaceId = SpaceIds.Default,
            SourceIntegrationId = IntegrationIds.Todoist, SourceExternalId = "synthetic-linked-source",
            SourceProviderTaskId = "synthetic-linked-task", SourceTitle = "Synthetic old title",
        };
        await store.UpsertTaskAsync(task);
        var record = JsonSerializer.SerializeToNode(TaskRecord(task.Id))!.AsObject();
        record["title"] = "Synthetic phone rename";

        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Page(1, [Space()], [Project()], [record]));

        var updated = (await store.GetTaskAsync(task.Id))!;
        Assert.Equal("Synthetic phone rename", updated.Title);
        Assert.Null(updated.SourceIntegrationId);
        Assert.Null(updated.SourceProviderTaskId);
    }

    [Fact]
    public async Task Workspace_relink_applies_title_from_the_different_provider_source()
    {
        var store = Store(); await store.InitializeAsync();
        var task = new TaskItem
        {
            Id = "task_relinked_title", Title = "Synthetic old title", SpaceId = SpaceIds.Default,
            SourceIntegrationId = IntegrationIds.Todoist, SourceExternalId = "synthetic-old-source",
            SourceProviderTaskId = "synthetic-old-provider-task", SourceTitle = "Synthetic old title",
        };
        await store.UpsertTaskAsync(task);
        var newSourceTask = new TaskItem
        {
            Id = task.Id, Title = "Synthetic new-source title", SourceIntegrationId = IntegrationIds.Todoist,
            SourceExternalId = "synthetic-new-source", SourceProviderTaskId = "synthetic-new-provider-task",
        };
        var source = PersonalCloudK0Mapper.CreateSafeSourceDescriptor(newSourceTask)!;
        var record = JsonSerializer.SerializeToNode(TaskRecord(task.Id))!.AsObject();
        record["title"] = source.Title;
        record["source"] = JsonNode.Parse(PersonalCloudK0Codec.Serialize(source));

        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Page(1, [Space()], [Project()], [record]));

        var updated = (await store.GetTaskAsync(task.Id))!;
        Assert.Equal("Synthetic new-source title", updated.Title);
        Assert.Equal(IntegrationIds.Todoist, updated.SourceIntegrationId);
        Assert.NotNull(updated.SourceMetadataJson);
        Assert.Contains(source.ExternalIdHash, updated.SourceMetadataJson);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Workspace_unlink_keeps_title_while_provider_write_is_pending_or_failed(bool failed)
    {
        var store = Store(); await store.InitializeAsync();
        var task = new TaskItem
        {
            Id = "task_unlinked_pending_title", Title = "Synthetic local title", SpaceId = SpaceIds.Default,
            SourceIntegrationId = IntegrationIds.Todoist, SourceExternalId = "synthetic-pending-source",
            SourceProviderTaskId = "synthetic-pending-provider-task", SourceTitle = "Synthetic old source title",
        };
        await store.UpsertTaskAsync(task);
        var update = new PendingTaskTitleUpdate
        {
            Id = "pending_unlinked_title", TaskId = task.Id, Provider = IntegrationIds.Todoist,
            ProviderTaskId = "synthetic-pending-provider-task", Title = task.Title,
        };
        await store.QueueTaskTitleUpdateAsync(update);
        if (failed)
        {
            Assert.True(await store.TryUpdatePendingTaskTitleUpdateRetryCountAsync(update, TaskSyncEngine.MaxProviderWriteAttempts));
            Assert.True(await store.MovePendingTaskTitleUpdateToFailedAsync(
                update with { RetryCount = TaskSyncEngine.MaxProviderWriteAttempts }, "Synthetic provider failure.", DateTimeOffset.UtcNow));
        }
        var record = JsonSerializer.SerializeToNode(TaskRecord(task.Id))!.AsObject();
        record["title"] = "Synthetic phone rename";

        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Page(1, [Space()], [Project()], [record]));

        var updated = (await store.GetTaskAsync(task.Id))!;
        Assert.Equal("Synthetic local title", updated.Title);
        Assert.Null(updated.SourceIntegrationId);
        Assert.Equal(failed ? 0 : 1, (await store.GetPendingTaskTitleUpdatesAsync(IntegrationIds.Todoist)).Count);
        Assert.Equal(failed ? 1 : 0, (await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist)).Count);
    }

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "openza-workspace-tests", Guid.NewGuid().ToString("N"));
    private const string Instance = "instance_workspace_test";
    private const string Device = "device_workspace_test";
    private const string Stamp = "2026-10-13T00:00:00.000Z";
    private SqliteTaskStore Store() { Directory.CreateDirectory(_directory); return new(Path.Combine(_directory, "tasks.db")); }

    internal static object Space(string id = "space_test", long version = 1, string name = "Example") => new
    {
        id, name, color = (string?)null, icon = "folder", sortOrder = 2, isArchived = false,
        createdAt = Stamp, updatedAt = Stamp, deletedAt = (string?)null, entityVersion = version,
    };
    internal static object Project(long version = 1, string? deletedAt = null) => new
    {
        id = "project_test", spaceId = "space_test", name = "Project", description = "Description", color = "#123456", icon = "folder",
        parentId = (string?)null, sortOrder = 4, status = "active", isFavorite = true, createdAt = Stamp, updatedAt = Stamp, deletedAt, entityVersion = version,
    };
    internal static object TaskRecord(string id = "task_test", long version = 1, string? projectId = "project_test") => new
    {
        id, spaceId = "space_test", projectId, parentId = (string?)null, title = "Example", completionState = "open", workflowStatus = "none", priority = 3,
        plannedOn = (string?)null, plannedAt = Stamp, deadlineOn = (string?)null, deadlineAt = Stamp, scheduledStart = Stamp, scheduledEnd = Stamp,
        durationMinutes = 30, recurrenceRule = "weekly", notes = "Notes", completedAt = (string?)null, createdAt = Stamp, entityVersion = version,
        deletedAt = (string?)null, labels = new[] { new { id = "label_test", name = "Example label" } }, source = (object?)null, sourceOwnerDeviceId = (string?)null,
    };
    internal static string Page(long seq, object[]? spaces = null, object[]? projects = null, object[]? tasks = null, object[]? catalog = null, object[]? intents = null, object[]? routes = null, object[]? scopes = null, object[]? labels = null)
    {
        var payload = new Dictionary<string, object?> { ["spaces"] = spaces ?? [], ["projects"] = projects ?? [], ["tasks"] = tasks ?? [], ["catalog"] = catalog ?? [], ["intents"] = intents ?? [], ["routes"] = routes ?? [] };
        if (scopes is not null) payload["scopes"] = scopes;
        if (labels is not null) payload["labels"] = labels;
        return PersonalCloudK0Codec.Serialize(new {
        protocolVersion = 1, product = "tasks", nextCheckpoint = seq,
        changes = new[] { new { protocolVersion = 1, product = "tasks", changeSeq = seq, mutationId = $"mutation_workspace_{seq}", operation = "workspace.changed", entityKind = "workspace",
            entityId = "entity_workspace_test", entityVersion = seq, serverAcceptedAt = Stamp,
            payload } },
        });
    }

    [Fact]
    public async Task Remote_subtree_deletion_preserves_the_group_across_change_pages()
    {
        var store = Store(); await store.InitializeAsync();
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Page(1, [Space()], [Project()],
            [TaskRecord(), With(TaskRecord("child"), ("parentId", "task_test"))]));
        var stamp = PersonalCloudK0Mapper.FormatTimestamp(DateTimeOffset.UtcNow);
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, DeletedPage(2, "child"));
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, DeletedPage(3, "task_test"));

        Assert.Equal(2, await store.ChangeRecentlyDeletedAsync("task_test", permanently: false, Instance, Device));
        Assert.Equal("task_test", (await store.GetTaskAsync("child"))!.ParentId);

        string DeletedPage(int seq, string id) => PersonalCloudK0Codec.Serialize(new
        {
            protocolVersion = 1, product = "tasks", nextCheckpoint = seq,
            changes = new[] { new
            {
                protocolVersion = 1, product = "tasks", changeSeq = seq, mutationId = $"mutation_delete_{seq}",
                operation = "task.deleted", entityKind = "task", entityId = id, entityVersion = 2, serverAcceptedAt = stamp,
                payload = new { task = new { id, deletedAt = stamp }, restorable = true },
            } },
        });
    }

    [Fact]
    public async Task Complete_workspace_applies_metadata_and_checkpoint_in_one_transaction()
    {
        var store = Store(); await store.InitializeAsync();
        var page = Page(1, [Space()], [Project()], [TaskRecord()]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ApplyPersonalCloudChangePageAsync(Instance, Device, page, failAfterTaskWrite: true));
        Assert.Null(await store.GetTaskAsync("task_test"));
        Assert.Equal(0, await store.GetPersonalCloudCheckpointAsync(Instance, Device));
        Assert.Empty(await store.GetPersonalCloudWorkspaceRecordsAsync(Instance, "spaces"));
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, page);
        var task = (await store.GetTaskAsync("task_test"))!;
        Assert.Equal(DateTimeOffset.Parse(Stamp), task.DeadlineAt); Assert.Equal(DateTimeOffset.Parse(Stamp), task.ScheduledStart);
        Assert.Equal(30, task.DurationMinutes); Assert.Equal("weekly", task.RecurrenceRule); Assert.Single(task.Labels);
        var project = Assert.Single(await store.GetProjectsAsync("space_test"));
        Assert.Equal("Description", project.Description); Assert.True(project.IsFavorite); Assert.Equal("folder", project.Icon);
        Assert.Equal(1, await store.GetPersonalCloudCheckpointAsync(Instance, Device));
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, page);
        Assert.Single(await store.GetPersonalCloudWorkspaceRecordsAsync(Instance, "tasks"));
    }

    [Fact]
    public async Task Invalid_complete_task_cannot_commit_earlier_reference_arrays()
    {
        var store = Store(); await store.InitializeAsync();
        var json = Page(1, [Space()], [Project()], [TaskRecord()]).Replace("\"durationMinutes\": 30", "\"durationMinutes\": -1", StringComparison.Ordinal);
        var error = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => store.ApplyPersonalCloudChangePageAsync(Instance, Device, json));
        Assert.Equal("invalid_request", error.Code); Assert.Empty(await store.GetPersonalCloudWorkspaceRecordsAsync(Instance, "spaces"));
        Assert.Equal(0, await store.GetPersonalCloudCheckpointAsync(Instance, Device));
    }

    [Fact]
    public async Task Reference_tombstone_survives_stale_workspace_record_and_new_seed()
    {
        var store = Store(); await store.InitializeAsync(); await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, true);
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Page(1, [Space()], [Project()], [TaskRecord()]));
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Page(2, projects: [Project(2, Stamp)], tasks: [TaskRecord(version: 2, projectId: null)]));
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Page(3, projects: [Project()]));
        Assert.Empty(await store.GetProjectsAsync("space_test", includeArchived: true));
        Assert.Null((await store.GetTaskAsync("task_test"))!.ProjectId);
        await store.StageUnpublishedTasksForPersonalCloudAsync(Instance, Device);
        Assert.DoesNotContain(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device), e => e.EntityId == "project_test");
    }

    [Fact]
    public async Task Empty_reference_and_rich_seed_are_immutable_and_idempotent()
    {
        var store = Store(); await store.InitializeAsync(); await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, true);
        await store.UpsertSpaceAsync(new() { Id = "space_empty", Name = "Empty", Icon = "folder", SortOrder = 8 });
        await store.UpsertProjectAsync(new() { Id = "project_empty", SpaceId = "space_empty", Name = "Empty project", Description = "Description", Icon = "folder" });
        await store.UpsertTaskAsync(new() { Id = "task_seed", Title = "Seed", SpaceId = "space_empty", ProjectId = "project_empty", DeadlineAt = DateTimeOffset.Parse(Stamp), ScheduledStart = DateTimeOffset.Parse(Stamp), RecurrenceRule = "weekly" });
        Assert.True(await store.StageUnpublishedTasksForPersonalCloudAsync(Instance, Device) > 0);
        var before = await store.GetPendingPersonalCloudOutboxAsync(Instance, Device);
        Assert.Equal(0, await store.StageUnpublishedTasksForPersonalCloudAsync(Instance, Device));
        Assert.Equal(before.Select(e => e.CanonicalJson), (await store.GetPendingPersonalCloudOutboxAsync(Instance, Device)).Select(e => e.CanonicalJson));
        var rich = Assert.Single(before, e => e.Operation == "task.createRich");
        using var document = JsonDocument.Parse(rich.CanonicalJson); var task = document.RootElement.GetProperty("payload").GetProperty("task");
        Assert.Equal(Stamp, task.GetProperty("deadlineAt").GetString()); Assert.Equal(Stamp, task.GetProperty("scheduledStart").GetString());
        Assert.Equal("weekly", task.GetProperty("recurrenceRule").GetString());
        Assert.Contains(before, e => e.Operation == "project.put" && e.EntityId == "project_empty");
        Assert.Contains(before, e => e.Operation == "space.put" && e.EntityId == "space_empty");
    }

    [Fact]
    public async Task Upgrade_separates_provider_recurrence_once_and_preserves_later_local_overlay()
    {
        var store = Store(); await store.InitializeAsync();
        await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath}"))
        {
            await connection.OpenAsync(); var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM personal_cloud_workspace_local_migration; PRAGMA user_version=10;"; await command.ExecuteNonQueryAsync();
        }
        await store.UpsertTaskAsync(new() { Id = "task_source", Title = "Source", SourceIntegrationId = IntegrationIds.Todoist, SourceExternalId = "private-example", RecurrenceRule = "daily" });
        await store.InitializeAsync();
        var task = (await store.GetTaskAsync("task_source"))!;
        Assert.Null(task.RecurrenceRule); Assert.Equal("daily", task.SourceRecurrenceRule);
        await store.UpsertTaskAsync(task with { RecurrenceRule = "weekly" }); await store.InitializeAsync();
        Assert.Equal("weekly", (await store.GetTaskAsync(task.Id))!.RecurrenceRule);
    }

    [Theory]
    [InlineData("[]")] [InlineData("null")] [InlineData("legacy text")]
    public async Task Upgrade_preserves_non_object_legacy_metadata_while_moving_provider_recurrence(string legacyMetadata)
    {
        var store = Store(); await store.InitializeAsync();
        await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath}"))
        {
            await connection.OpenAsync(); var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM personal_cloud_workspace_local_migration; PRAGMA user_version=10;"; await command.ExecuteNonQueryAsync();
        }
        await store.UpsertTaskAsync(new() { Id = "task_legacy_metadata", Title = "Example", SourceIntegrationId = IntegrationIds.Todoist, RecurrenceRule = "daily", SourceMetadataJson = legacyMetadata });
        await store.InitializeAsync(); var task = (await store.GetTaskAsync("task_legacy_metadata"))!;
        Assert.Null(task.RecurrenceRule); Assert.Equal("daily", task.SourceRecurrenceRule);
        using var metadata = JsonDocument.Parse(task.SourceMetadataJson!); var preserved = metadata.RootElement.GetProperty("legacySourceMetadata");
        Assert.Equal(legacyMetadata, preserved.ValueKind == JsonValueKind.String ? preserved.GetString() : preserved.GetRawText());
    }

    [Fact]
    public async Task Patch_metadata_is_atomic_and_date_alternatives_clear_without_provider_recurrence_changes()
    {
        var store = Store(); await store.InitializeAsync(); await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, true);
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Page(1, [Space()], [Project()], [TaskRecord()]));
        var before = (await store.GetTaskAsync("task_test"))!;
        await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => store.PatchTaskWithPersonalCloudIntentAsync(before.Id,
            new Dictionary<string, object?> { ["deadlineOn"] = "2026-10-20", ["durationMinutes"] = -1 }, before.Revision, Instance, Device));
        Assert.Equal(before.DeadlineAt, (await store.GetTaskAsync(before.Id))!.DeadlineAt); Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        await store.PatchTaskWithPersonalCloudIntentAsync(before.Id, new Dictionary<string, object?> { ["deadlineOn"] = "2026-10-20", ["scheduledEnd"] = "2026-10-13T01:00:00.000Z", ["durationMinutes"] = 60, ["recurrenceRule"] = "monthly" }, before.Revision, Instance, Device);
        var after = (await store.GetTaskAsync(before.Id))!;
        Assert.Null(after.DeadlineAt); Assert.Equal(new DateOnly(2026, 10, 20), after.DeadlineOn); Assert.Equal(60, after.DurationMinutes); Assert.Equal("monthly", after.RecurrenceRule);
        var entry = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device)); Assert.Equal("task.patch", entry.Operation);
        using var document = JsonDocument.Parse(entry.CanonicalJson); Assert.Equal(4, document.RootElement.GetProperty("payload").GetProperty("fields").EnumerateObject().Count());
    }
    [Fact]
    public async Task Reference_edits_preserve_canonical_creation_time_and_nullable_color_and_reject_deleted_identity()
    {
        var store = Store(); await store.InitializeAsync(); await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, true);
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Page(1, [Space()], [Project()]).Replace(".000Z", ".789Z", StringComparison.Ordinal));
        var space = (await store.GetSpacesAsync()).Single(s => s.Id == "space_test");
        await store.UpsertSpaceWithPersonalCloudIntentAsync(space with { Name = "Renamed", CreatedAt = DateTimeOffset.UtcNow }, Instance, Device);
        var entry = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        using var json = JsonDocument.Parse(entry.CanonicalJson); var facts = json.RootElement.GetProperty("payload").GetProperty("space");
        Assert.Equal(Stamp.Replace(".000Z", ".789Z", StringComparison.Ordinal), facts.GetProperty("createdAt").GetString()); Assert.Equal(JsonValueKind.Null, facts.GetProperty("color").ValueKind);
        var project = (await store.GetProjectsAsync()).Single(p => p.Id == "project_test");
        await store.UpsertProjectWithPersonalCloudIntentAsync(project with { Name = "Renamed project", CreatedAt = DateTimeOffset.UtcNow }, Instance, Device);
        using var projectJson = JsonDocument.Parse((await store.GetPendingPersonalCloudOutboxAsync(Instance, Device)).Single(e => e.Operation == "project.put").CanonicalJson);
        Assert.Equal(Stamp.Replace(".000Z", ".789Z", StringComparison.Ordinal), projectJson.RootElement.GetProperty("payload").GetProperty("project").GetProperty("createdAt").GetString());
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Page(2, projects: [Project(2, Stamp)]));
        var rejected = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => store.UpsertProjectWithPersonalCloudIntentAsync(new() { Id = "project_test", SpaceId = "space_test", Name = "Stale" }, Instance, Device));
        Assert.Equal("invalid_transition", rejected.Code); Assert.DoesNotContain(await store.GetProjectsAsync(includeArchived: true), p => p.Id == "project_test");
    }
    [Fact]
    public async Task Rich_creation_rejects_invalid_metadata_and_existing_identity_without_overwriting_task()
    {
        var store = Store(); await store.InitializeAsync(); await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, true);
        var invalid = new TaskItem { Id = "task_invalid", Title = "Example", DurationMinutes = -1 };
        await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => store.CreateRichTaskWithPersonalCloudIntentAsync(invalid, Instance, Device));
        Assert.Null(await store.GetTaskAsync(invalid.Id)); Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        await store.UpsertTaskAsync(invalid with { DurationMinutes = null, Title = "Preserved" });
        var error = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => store.CreateRichTaskWithPersonalCloudIntentAsync(invalid with { DurationMinutes = null }, Instance, Device));
        Assert.Equal("entity_exists", error.Code); Assert.Equal("Preserved", (await store.GetTaskAsync(invalid.Id))!.Title);
    }

    private static object With(object value, params (string Name, object? Value)[] fields)
    {
        using var document = JsonDocument.Parse(PersonalCloudK0Codec.Serialize(value));
        var result = document.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone());
        foreach (var field in fields) result[field.Name] = field.Value;
        return result;
    }

    private static async Task AckAsync(SqliteTaskStore store, PersonalCloudK1OutboxEntry entry)
    {
        DispatchCostAssertions.Known(entry);
        using var document = JsonDocument.Parse(entry.CanonicalJson);
        var basis = document.RootElement.GetProperty("baseEntityVersion");
        await store.AcknowledgePersonalCloudMutationAsync(Instance, Device, PersonalCloudK0Codec.Serialize(new K0MutationReceipt {
            ProtocolVersion = 1, Product = "tasks", MutationId = entry.MutationId, Outcome = "accepted", EntityId = entry.EntityId,
            EntityVersion = basis.ValueKind == JsonValueKind.Null ? 1 : basis.GetInt64() + 1, ChangeSeq = entry.DeviceSequence, ServerAcceptedAt = Stamp }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Link_removed_in_the_cloud_is_removed_here_behind_newer_local_edits(bool editsWereSent)
    {
        var store = Store(); await store.InitializeAsync(); await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, true);
        var source = PersonalCloudK0Mapper.CreateSafeSourceDescriptor(new TaskItem { Id = "task_test", Title = "Example",
            SourceIntegrationId = IntegrationIds.Todoist, SourceExternalId = "source_private_example" })!;
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Page(1, [Space()], [Project()], [With(TaskRecord(), ("source", source), ("sourceOwnerDeviceId", Device))]));
        Assert.Single(await store.GetPersonalCloudProviderSourcesAsync(Instance));
        foreach (var notes in new[] { "First", "Second" })
        {
            var task = (await store.GetTaskAsync("task_test"))!;
            var patch = await store.PatchTaskWithPersonalCloudIntentAsync(task.Id, new Dictionary<string, object?> { ["notes"] = notes }, task.Revision, Instance, Device);
            if (editsWereSent) await AckAsync(store, patch);
        }

        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Page(2, tasks: [With(TaskRecord(version: 2), ("source", null))]));

        Assert.Empty(await store.GetPersonalCloudProviderSourcesAsync(Instance));
        Assert.Equal("Second", (await store.GetTaskAsync("task_test"))!.Notes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Link_added_in_the_cloud_is_kept_behind_newer_local_edits_so_a_completion_reaches_the_app(bool editsWereSent)
    {
        var store = Store(); await store.InitializeAsync(); await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, true);
        var source = PersonalCloudK0Mapper.CreateSafeSourceDescriptor(new TaskItem { Id = "task_test", Title = "Example",
            SourceIntegrationId = IntegrationIds.MicrosoftToDo, SourceExternalId = "source_private_example" })!;
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Page(1, [Space()], [Project()], [TaskRecord()]));
        var before = (await store.GetTaskAsync("task_test"))!;
        var patch = await store.PatchTaskWithPersonalCloudIntentAsync(before.Id, new Dictionary<string, object?> { ["notes"] = "Newer" }, before.Revision, Instance, Device);
        if (editsWereSent) await AckAsync(store, patch);

        // The download that first carries the link is older than this computer's own edit, as when a task is ticked right after it is added.
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Page(2, tasks: [With(TaskRecord(), ("source", source), ("sourceOwnerDeviceId", Device))]));
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, PersonalCloudK0Codec.Serialize(new
        {
            protocolVersion = 1, product = "tasks", nextCheckpoint = 3,
            changes = new[] { new PersonalCloudTaskCompletedChange
            {
                ProtocolVersion = 1, Product = "tasks", ChangeSeq = 3, MutationId = "mutation_complete",
                Operation = "task.completed", EntityKind = "task", EntityId = "task_test", EntityVersion = 3, ServerAcceptedAt = Stamp,
                Payload = new() { Task = new() { Id = "task_test", CompletionState = "completed", CompletedAt = Stamp } },
            } },
        }));

        Assert.Single(await store.GetPersonalCloudProviderSourcesAsync(Instance));
        // A change that waits behind unsent edits records its request when it is applied later.
        if (editsWereSent) Assert.Equal("complete", Assert.Single(await store.GetPendingPersonalCloudProviderCommandsAsync(Instance)).Command);
    }

    [Fact]
    public async Task Project_delete_predicts_task_and_detached_child_versions_across_restart_and_ack_without_echo()
    {
        var store = Store(); await store.InitializeAsync(); await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, true);
        var child = With(Project(), ("id", "project_child"), ("parentId", "project_test"));
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Page(1, [Space()], [Project(), child], [TaskRecord()]));
        await store.DeleteProjectWithPersonalCloudIntentAsync("project_test", Instance, Device);
        var deletion = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        Assert.Equal(2, await store.GetPersonalCloudFanoutBoundAsync(deletion)); // Task plus direct child project.
        // An older complete echo must not overwrite indirect optimistic changes.
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Page(2, tasks: [TaskRecord(version: 2)]));
        Assert.Null((await store.GetTaskAsync("task_test"))!.ProjectId);
        await AckAsync(store, deletion);
        store = Store(); await store.InitializeAsync();
        Assert.Equal(2, await store.GetPersonalCloudEntityVersionAsync(Instance, "task_test"));
        var task = (await store.GetTaskAsync("task_test"))!;
        var patch = await store.PatchTaskWithPersonalCloudIntentAsync(task.Id, new Dictionary<string, object?> { ["notes"] = "After delete" }, task.Revision, Instance, Device);
        using var taskEnvelope = JsonDocument.Parse(patch.CanonicalJson);
        Assert.Equal(2, taskEnvelope.RootElement.GetProperty("baseEntityVersion").GetInt64());
        var project = (await store.GetProjectsAsync()).Single(p => p.Id == "project_child");
        Assert.Null(project.ParentId);
        await store.UpsertProjectWithPersonalCloudIntentAsync(project with { Name = "Detached child" }, Instance, Device);
        var update = (await store.GetPendingPersonalCloudOutboxAsync(Instance, Device)).Single(e => e.EntityId == project.Id);
        using var projectEnvelope = JsonDocument.Parse(update.CanonicalJson);
        Assert.Equal(2, projectEnvelope.RootElement.GetProperty("baseEntityVersion").GetInt64());
    }

    [Fact]
    public async Task Tree_move_predicts_all_descendants_and_preserves_their_overlay_until_ack()
    {
        var store = Store(); await store.InitializeAsync(); await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, true);
        var child = With(TaskRecord("task_child"), ("parentId", "task_test"));
        var leaf = With(TaskRecord("task_leaf"), ("parentId", "task_child"));
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Page(1, [Space(), Space("space_destination", name: "Destination")], [Project()], [TaskRecord(), child, leaf]));
        var move = Assert.Single(await store.MoveTaskTreeToSpaceWithPersonalCloudIntentAsync("task_test", "space_destination", "Destination", new Dictionary<string, long> { ["task_test"] = 1 }, Instance, Device));
        Assert.Equal(3, await store.GetPersonalCloudFanoutBoundAsync(move));
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Page(2, tasks: [With(TaskRecord("task_leaf", 2), ("parentId", "task_child"))]));
        Assert.Equal("space_destination", (await store.GetTaskAsync("task_leaf"))!.SpaceId);
        await AckAsync(store, move);
        store = Store(); await store.InitializeAsync();
        foreach (var id in new[] { "task_child", "task_leaf" })
        {
            Assert.Equal(2, await store.GetPersonalCloudEntityVersionAsync(Instance, id));
            var task = (await store.GetTaskAsync(id))!;
            var patch = await store.PatchTaskWithPersonalCloudIntentAsync(id, new Dictionary<string, object?> { ["notes"] = "After move" }, task.Revision, Instance, Device);
            using var document = JsonDocument.Parse(patch.CanonicalJson);
            Assert.Equal(2, document.RootElement.GetProperty("baseEntityVersion").GetInt64());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bootstrap_retains_local_metadata_and_links_but_keeps_raw_source_identity_only_for_matching_binding(bool changedBinding)
    {
        var store = Store(); await store.InitializeAsync(); await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, true);
        var sourceTask = new TaskItem { Id = "task_test", Title = "Example", SourceIntegrationId = IntegrationIds.Todoist,
            SourceConnectionId = "todoist_default", SourceExternalId = "source_private_example", SourceProviderTaskId = "task_private_example" };
        var source = PersonalCloudK0Mapper.CreateSafeSourceDescriptor(sourceTask)!;
        var remote = With(TaskRecord(), ("source", source), ("sourceOwnerDeviceId", Device));
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Page(1, [Space()], [Project()], [remote, TaskRecord("task_removed")]));
        var task = (await store.GetTaskAsync("task_test"))!;
        await store.UpsertTaskAsync(task with { SourceExternalId = sourceTask.SourceExternalId, SourceConnectionId = sourceTask.SourceConnectionId,
            SourceProviderTaskId = sourceTask.SourceProviderTaskId, LocalMetadataJson = "{\"example\":true}" });
        await store.UpsertTaskExternalLinkAsync(new() { Id = "link_local_example", TaskId = task.Id, IntegrationId = IntegrationIds.Todoist, ExternalId = "linked_private_example" });
        await store.UpsertTaskAsync(new() { Id = "task_unpublished", Title = "Unpublished" });
        await store.UpsertSyncRouteAsync(new() { Id = "route_bootstrap_links", Name = "Synthetic", SourceConnectionId = "todoist_default" });
        await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync();
            var references = connection.CreateCommand();
            references.CommandText = """
                INSERT INTO provider_source_items(id,integration_id,provider_connection_id,external_id,provider_task_id,title,adoption_state,adopted_task_id)
                VALUES('source_removed','todoist','todoist_default','removed_external','removed_provider','Synthetic','adopted','task_removed'),
                      ('source_retained','todoist','todoist_default','retained_external','retained_provider','Synthetic','adopted','task_test');
                INSERT INTO sync_item_links(id,route_id,source_external_id,local_task_id)
                VALUES('link_removed','route_bootstrap_links','removed_external','task_removed'),
                      ('link_retained','route_bootstrap_links','retained_external','task_test');
                """;
            await references.ExecuteNonQueryAsync();
        }
        var removedTitle = new PendingTaskTitleUpdate
        {
            Id = "pending_removed_title", TaskId = "task_removed", Provider = IntegrationIds.Todoist,
            ProviderTaskId = "removed_provider", Title = "Synthetic queued title",
        };
        await store.QueueTaskTitleUpdateAsync(removedTitle);
        Assert.True(await store.RecordPendingProviderWriteErrorAsync(new FailedProviderWrite
        {
            Id = removedTitle.Id, Type = ProviderWriteTypes.TitleUpdate, TaskId = removedTitle.TaskId,
            Provider = removedTitle.Provider, ProviderTaskId = removedTitle.ProviderTaskId, Title = removedTitle.Title,
            CreatedAt = removedTitle.CreatedAt, FailedAt = DateTimeOffset.UtcNow, ErrorMessage = "Synthetic provider failure.",
        }));
        var removedCompletion = new PendingCompletion
        {
            Id = "pending_removed_completion", TaskId = "task_removed", Provider = IntegrationIds.Todoist,
            ProviderTaskId = "removed_provider", Completed = true,
        };
        await store.QueueCompletionAsync(removedCompletion);
        Assert.True(await store.RecordPendingProviderWriteErrorAsync(new FailedProviderWrite
        {
            Id = removedCompletion.Id, Type = ProviderWriteTypes.Completion, TaskId = removedCompletion.TaskId,
            Provider = removedCompletion.Provider, ProviderTaskId = removedCompletion.ProviderTaskId,
            Completed = removedCompletion.Completed, CompletedAt = removedCompletion.CompletedAt,
            CreatedAt = removedCompletion.CreatedAt, FailedAt = DateTimeOffset.UtcNow, ErrorMessage = "Synthetic completion failure.",
        }));
        var bootstrapSource = changedBinding ? PersonalCloudK0Mapper.CreateSafeSourceDescriptor(sourceTask with { SourceExternalId = "other_private_example" })! : source;
        var bootstrap = PersonalCloudK0Codec.Serialize(new { protocolVersion = 1, product = "tasks", checkpoint = 4, snapshot = new {
            spaces = new[] { Space() }, projects = new[] { Project() }, tasks = new[] { With(remote, ("source", bootstrapSource), ("entityVersion", 2)) },
            labels = Array.Empty<object>(), taskLabels = Array.Empty<object>(), tombstones = Array.Empty<object>(), sourceDescriptors = Array.Empty<object>(),
            externalCommands = Array.Empty<object>(), scopes = Array.Empty<object>(), catalog = Array.Empty<object>(), intents = Array.Empty<object>(), routes = Array.Empty<object>() } });
        await store.ReplacePersonalCloudWorkspaceFromBootstrapAsync(Instance, Device, bootstrap);
        store = Store(); await store.InitializeAsync(); task = (await store.GetTaskAsync(task.Id))!;
        Assert.Equal("{\"example\":true}", task.LocalMetadataJson);
        Assert.Single(await store.GetTaskExternalLinksAsync(task.Id));
        Assert.Equal(changedBinding ? null : sourceTask.SourceExternalId, task.SourceExternalId);
        Assert.Equal(changedBinding ? null : sourceTask.SourceConnectionId, task.SourceConnectionId);
        Assert.Equal(changedBinding ? null : sourceTask.SourceProviderTaskId, task.SourceProviderTaskId);
        Assert.Empty(await store.GetPendingTaskTitleUpdatesAsync(IntegrationIds.Todoist));
        Assert.Empty(await store.GetPendingCompletionsAsync(IntegrationIds.Todoist));
        Assert.Empty(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
        Assert.Null(await store.GetTaskAsync("task_removed")); Assert.NotNull(await store.GetTaskAsync("task_unpublished"));
        Assert.Equal(4, await store.GetPersonalCloudCheckpointAsync(Instance, Device));
        await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync(); var references = connection.CreateCommand();
            references.CommandText = "SELECT adopted_task_id,adoption_state FROM provider_source_items WHERE id='source_removed'";
            await using (var reader = await references.ExecuteReaderAsync()) { Assert.True(await reader.ReadAsync()); Assert.True(reader.IsDBNull(0)); Assert.Equal("missing", reader.GetString(1)); }
            references.CommandText = "SELECT local_task_id FROM sync_item_links WHERE id='link_removed'";
            Assert.IsType<DBNull>(await references.ExecuteScalarAsync());
            references.CommandText = "SELECT adopted_task_id FROM provider_source_items WHERE id='source_retained'"; Assert.Equal("task_test", await references.ExecuteScalarAsync());
            references.CommandText = "SELECT local_task_id FROM sync_item_links WHERE id='link_retained'"; Assert.Equal("task_test", await references.ExecuteScalarAsync());
            references.CommandText = "PRAGMA foreign_key_check"; await using var clean = await references.ExecuteReaderAsync(); Assert.False(await clean.ReadAsync());
        }
    }

    [Theory]
    [InlineData("planned", false, false)]
    [InlineData("planned", false, true)]
    [InlineData("planned", true, false)]
    [InlineData("planned", true, true)]
    [InlineData("deadline", false, false)]
    [InlineData("deadline", false, true)]
    [InlineData("deadline", true, false)]
    [InlineData("deadline", true, true)]
    public async Task Paired_date_patch_is_order_independent(string prefix, bool moment, bool reverse)
    {
        var store = Store(); await store.InitializeAsync(); await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, true);
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Page(1, [Space()], [Project()], [TaskRecord()]));
        var fields = new Dictionary<string, object?>();
        var pairs = new[] { (prefix + "On", moment ? null : "2026-10-20"), (prefix + "At", moment ? Stamp : null) };
        foreach (var (key, value) in reverse ? pairs.Reverse() : pairs) fields[key] = value;
        var task = (await store.GetTaskAsync("task_test"))!;
        await store.PatchTaskWithPersonalCloudIntentAsync(task.Id, fields, task.Revision, Instance, Device);
        task = (await store.GetTaskAsync(task.Id))!;
        // SQLite also stores the display day derived from an exact moment.
        Assert.Equal(moment ? TaskDateValues.FromDateTimeOffset(DateTimeOffset.Parse(Stamp)) : new DateOnly(2026, 10, 20), prefix == "planned" ? task.PlannedOn : task.DeadlineOn);
        Assert.Equal(moment ? DateTimeOffset.Parse(Stamp) : null, prefix == "planned" ? task.PlannedAt : task.DeadlineAt);
    }

    [Fact]
    public async Task Compound_bulk_edit_stays_pending_on_old_cloud_and_preserves_later_edits_on_undo()
    {
        var store = Store();
        await store.InitializeAsync();
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, true);
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Page(1, [Space()], [Project()], [TaskRecord()]));
        var connection = new PersonalCloudConnectionProfile
        {
            ServiceOrigin = new Uri("https://synthetic.invalid"), InstanceId = Instance, DeviceId = Device,
            ArtifactVersion = "test", ConnectedAt = DateTimeOffset.UtcNow,
        };
        var service = new Openza.Tasks.Application.Tasks.TaskApplicationService(store, () => connection);
        var before = (await store.GetTaskAsync("task_test"))!;
        var result = await service.EditTasksAsync([before.Id], new()
        {
            TaskId = before.Id,
            Priority = Openza.Tasks.Application.Tasks.OptionalValue<int>.Set(before.Priority == 1 ? 2 : 1),
            Labels = Openza.Tasks.Application.Tasks.OptionalValue<IReadOnlyList<string>>.Set(["Bulk label"]),
        });
        Assert.Null(Assert.Single(result.Items).Error);
        var entry = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device), item => item.EntityId == before.Id);
        Assert.Equal("task.patch", entry.Operation);
        using var json = JsonDocument.Parse(entry.CanonicalJson);
        Assert.Equal(45L, PersonalCloudMutationCost.Estimate(json.RootElement));
        var parked = await store.PreparePersonalCloudLabelQueueAsync(Instance, Device, true, true, default, true);
        Assert.True(parked.Deferred);
        Assert.DoesNotContain(parked.Pending, item => item.EntityId == before.Id);
        Assert.True(await store.HasDeferredBulkTaskEditsAsync(Instance, Device, default));
        var ready = await store.PreparePersonalCloudLabelQueueAsync(Instance, Device, true, true, default, true, true);
        Assert.False(ready.Deferred);
        Assert.Equal(entry.MutationId, Assert.Single(ready.Pending, item => item.EntityId == before.Id).MutationId);
        await service.UpdateTaskAsync(new() { TaskId = before.Id, Notes = Openza.Tasks.Application.Tasks.OptionalValue<string?>.Set("Later edit") });
        Assert.NotNull(Assert.Single(await service.UndoTasksAsync(result.Undo)).Error);
        Assert.Equal("Later edit", (await store.GetTaskAsync(before.Id))!.Notes);
    }

    [Fact]
    public async Task Connected_schedule_edit_queues_a_patch_of_the_interval_and_recalculated_duration()
    {
        var store = Store(); await store.InitializeAsync(); await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, true);
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Page(1, [Space()], [Project()], [TaskRecord()]));
        var before = (await store.GetTaskAsync("task_test"))!;
        var connection = new PersonalCloudConnectionProfile
        {
            ServiceOrigin = new Uri("https://openza-personal-test.workers.dev/"),
            InstanceId = Instance, DeviceId = Device, ArtifactVersion = "1.2.3", ConnectedAt = DateTimeOffset.UtcNow,
        };
        var service = new Openza.Tasks.Application.Tasks.TaskApplicationService(store, () => connection);
        var start = new DateTimeOffset(2026, 10, 13, 9, 0, 0, TimeSpan.Zero);

        var updated = await service.UpdateTaskAsync(new Openza.Tasks.Application.Tasks.UpdateTaskRequest
        {
            TaskId = before.Id, ExpectedRevision = before.Revision,
            ScheduledStart = Openza.Tasks.Application.Tasks.OptionalValue<DateTimeOffset?>.Set(start),
            ScheduledEnd = Openza.Tasks.Application.Tasks.OptionalValue<DateTimeOffset?>.Set(start.AddMinutes(90)),
        });

        Assert.Equal(start, updated.ScheduledStart); Assert.Equal(start.AddMinutes(90), updated.ScheduledEnd);
        Assert.Equal(before.WorkflowStatus, updated.WorkflowStatus); Assert.Equal(90, updated.DurationMinutes);
        var entry = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device)); Assert.Equal("task.patch", entry.Operation);
        using var document = JsonDocument.Parse(entry.CanonicalJson);
        var fields = document.RootElement.GetProperty("payload").GetProperty("fields");
        Assert.Equal(new[] { "durationMinutes", "scheduledEnd", "scheduledStart" }, fields.EnumerateObject().Select(field => field.Name).Order(StringComparer.Ordinal));
        Assert.Equal("2026-10-13T09:00:00.000Z", fields.GetProperty("scheduledStart").GetString());
        Assert.Equal("2026-10-13T10:30:00.000Z", fields.GetProperty("scheduledEnd").GetString());
        Assert.Equal(90, fields.GetProperty("durationMinutes").GetInt32());
    }

    [Fact]
    public async Task Connected_schedule_edit_with_invalid_priority_changes_nothing()
    {
        var store = Store(); await store.InitializeAsync(); await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, true);
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Page(1, [Space()], [Project()], [TaskRecord()]));
        var before = (await store.GetTaskAsync("task_test"))!;
        var connection = new PersonalCloudConnectionProfile
        {
            ServiceOrigin = new Uri("https://openza-personal-test.workers.dev/"),
            InstanceId = Instance, DeviceId = Device, ArtifactVersion = "1.2.3", ConnectedAt = DateTimeOffset.UtcNow,
        };
        var service = new Openza.Tasks.Application.Tasks.TaskApplicationService(store, () => connection);
        var start = new DateTimeOffset(2026, 10, 13, 9, 0, 0, TimeSpan.Zero);

        await Assert.ThrowsAnyAsync<ArgumentException>(() => service.UpdateTaskAsync(new Openza.Tasks.Application.Tasks.UpdateTaskRequest
        {
            TaskId = before.Id, ExpectedRevision = before.Revision,
            Priority = Openza.Tasks.Application.Tasks.OptionalValue<int>.Set(0),
            ScheduledStart = Openza.Tasks.Application.Tasks.OptionalValue<DateTimeOffset?>.Set(start),
            ScheduledEnd = Openza.Tasks.Application.Tasks.OptionalValue<DateTimeOffset?>.Set(start.AddHours(1)),
        }));

        var after = (await store.GetTaskAsync(before.Id))!;
        Assert.Equal(before.ScheduledStart, after.ScheduledStart); Assert.Equal(before.ScheduledEnd, after.ScheduledEnd); Assert.Equal(before.Revision, after.Revision);
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
    }

    public void Dispose() { SqliteConnection.ClearAllPools(); if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true); }
}
