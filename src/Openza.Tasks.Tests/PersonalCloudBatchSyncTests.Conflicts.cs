using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Core.Sync;

namespace Openza.Tasks.Tests;

public sealed partial class PersonalCloudBatchSyncTests
{
    [Fact]
    public async Task Permanent_delete_retry_purges_only_the_tasks_in_its_preview()
    {
        var (store, _) = await ConflictStoreAsync();
        var childRecord = JsonSerializer.SerializeToNode(PersonalCloudWorkspaceTests.TaskRecord("trash_child"))!;
        childRecord["parentId"] = "task_test";
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, PersonalCloudWorkspaceTests.Page(2,
            tasks: [childRecord]));
        var parent = (await store.GetTaskAsync("task_test"))!;
        var child = (await store.GetTaskAsync("trash_child"))!;
        var deletes = await store.DeleteTaskSubtreeWithPersonalCloudIntentAsync(parent.Id, [parent, child],
            new Dictionary<string, long> { [parent.Id] = 1, [child.Id] = 1 }, DateTimeOffset.UtcNow, Instance, Device);
        Assert.True(await store.ParkPersonalCloudTaskConflictAsync(deletes.Single(entry => entry.EntityId == parent.Id)));
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, PersonalCloudWorkspaceTests.Page(3, tasks: [CloudTask()]));
        await store.ResolvePersonalCloudTaskConflictAsync(Instance, parent.Id, keepDesktop: false);
        var service = new TaskApplicationService(store, () => new PersonalCloudConnectionProfile
        {
            InstanceId = Instance, DeviceId = Device, ServiceOrigin = new("https://synthetic.invalid"),
            ArtifactVersion = "test", ConnectedAt = DateTimeOffset.UtcNow,
        });

        Assert.Equal(0, (await service.GetTaskDeletionPreviewAsync(parent.Id)).SubtaskCount);
        await service.DeleteTaskSubtreeWithSummaryAsync(parent.Id, permanently: true);

        Assert.Equal(child.Id, Assert.Single(await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Deleted, IncludeSubtasks = true })).Id);
        Assert.Equal(parent.Id, Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device),
            entry => entry.Operation == "task.purge").EntityId);
    }

    [Fact]
    public async Task Keeping_the_cloud_version_applies_the_deferred_cloud_deletion()
    {
        var (store, _) = await ConflictStoreAsync();
        var task = (await store.GetTaskAsync("task_test"))!;
        var now = DateTimeOffset.UtcNow;
        var delete = Assert.Single(await store.DeleteTaskSubtreeWithPersonalCloudIntentAsync(task.Id, [task],
            new Dictionary<string, long> { [task.Id] = 1 }, now, Instance, Device));
        var stamp = PersonalCloudK0Mapper.FormatTimestamp(now.AddMinutes(-1));
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, PersonalCloudK0Codec.Serialize(new
        {
            protocolVersion = 1, product = "tasks", nextCheckpoint = 2,
            changes = new[] { new PersonalCloudTaskDeletedChange
            {
                ProtocolVersion = 1, Product = "tasks", ChangeSeq = 2, MutationId = "mutation_remote_delete",
                Operation = "task.deleted", EntityKind = "task", EntityId = task.Id, EntityVersion = 2, ServerAcceptedAt = stamp,
                Payload = new() { Task = new() { Id = task.Id, DeletedAt = stamp }, Restorable = true },
            } },
        }));
        Assert.Equal(1, await store.GetDeferredPersonalCloudChangeCountAsync(Instance));
        Assert.True(await store.ParkPersonalCloudTaskConflictAsync(delete));

        await store.ResolvePersonalCloudTaskConflictAsync(Instance, task.Id, keepDesktop: false);

        Assert.Null(await store.GetTaskAsync(task.Id));
        Assert.Equal(0, await store.GetDeferredPersonalCloudChangeCountAsync(Instance));
        Assert.Equal(task.Id, Assert.Single(await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Deleted })).Id);
        Assert.Equal(1, await store.ChangeRecentlyDeletedAsync(task.Id, permanently: false, Instance, Device));
        var restore = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        Assert.Equal("task.restore", restore.Operation);
        Assert.Equal(2, JsonNode.Parse(restore.CanonicalJson)!["baseEntityVersion"]!.GetValue<long>());
    }

    [Fact]
    public async Task Keeping_the_cloud_version_after_a_delete_conflict_unhides_the_task()
    {
        var (store, _) = await ConflictStoreAsync();
        var task = (await store.GetTaskAsync("task_test"))!;
        var delete = Assert.Single(await store.DeleteTaskSubtreeWithPersonalCloudIntentAsync(task.Id, [task],
            new Dictionary<string, long> { [task.Id] = 1 }, DateTimeOffset.UtcNow, Instance, Device));
        Assert.True(await store.ParkPersonalCloudTaskConflictAsync(delete));
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, PersonalCloudWorkspaceTests.Page(2, tasks: [CloudTask()]));
        Assert.Null(await store.GetTaskAsync(task.Id));
        await store.ResolvePersonalCloudTaskConflictAsync(Instance, task.Id, keepDesktop: false);
        Assert.Equal("Cloud title", (await store.GetTaskAsync(task.Id))!.Title);
        Assert.Empty(await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Deleted }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Definitive_rejection_keeps_local_edits_and_uploads_unrelated_suffix(bool batch)
    {
        var (store, handler) = await ConflictStoreAsync(batch);
        var prefix = await PatchAsync(store, "task_second", "notes", "First upload");
        var rejected = await PatchAsync(store, "task_test", "title", "Keep this edit");
        await PatchAsync(store, "task_test", "priority", 1);
        var suffix = await PatchAsync(store, "task_third", "notes", "Later upload");
        handler.ConflictEntity = rejected.EntityId;
        handler.ConflictCode = "invalid_transition";

        var result = await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.Null(result.BlockedCode);
        Assert.Equal(2, result.PushedMutations);
        Assert.Equal(prefix.CanonicalJson, handler.Envelopes[0]);
        Assert.NotEqual(suffix.CanonicalJson, handler.Envelopes[1]);
        Assert.Equal(2, handler.LastAcceptedSequence);
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        var reopened = new SqliteTaskStore(store.DatabasePath);
        var conflict = Assert.Single(await reopened.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.False(conflict.CanKeepDesktop);
        Assert.Contains("invalid_transition", conflict.ResolutionNotice);
        Assert.Equal("Keep this edit", (await reopened.GetTaskAsync(rejected.EntityId))!.Title);
        Assert.Equal(1, (await reopened.GetTaskAsync(rejected.EntityId))!.Priority);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retryable_rejection_does_not_rewrite_the_queue(bool batch)
    {
        var (store, handler) = await ConflictStoreAsync(batch);
        await PatchAsync(store, "task_test", "title", "Still pending");
        await PatchAsync(store, "task_second", "notes", "Still behind first");
        var original = await store.GetPendingPersonalCloudOutboxAsync(Instance, Device);
        handler.ConflictEntity = "task_test";
        handler.ConflictCode = "invalid_transition";
        handler.ConflictRetryable = true;

        Assert.Equal("invalid_transition", (await (await CreateClientAsync(store, handler)).SyncAsync()).BlockedCode);
        Assert.Equal(original, await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resolving_a_rejected_create_keeps_a_recovery_copy_without_staging_it_again(bool providerTaskMissing)
    {
        var (store, handler) = await ConflictStoreAsync();
        var task = new TaskItem
        {
            Id = "task_rejected_create", Title = "Local recovery copy", SpaceId = "space_test", ParentId = "task_test",
            SourceIntegrationId = IntegrationIds.Todoist, SourceExternalId = "duplicate", SourceProviderTaskId = "duplicate",
            ReminderAt = DateTimeOffset.Parse("2027-07-01T09:30:00Z"), SourceMetadataJson = "{\"msToDoReminderApplied\":true}",
        };
        await store.CreateRichTaskWithPersonalCloudIntentAsync(task, Instance, Device);
        var source = new ProviderSourceItem
        {
            Id = "provider_rejected_create", IntegrationId = IntegrationIds.Todoist, ProviderConnectionId = "todoist_default",
            ExternalId = "duplicate", ProviderTaskId = "duplicate", Title = "Source title",
            AdoptionState = ProviderSourceAdoptionStates.Adopted, AdoptedTaskId = task.Id,
            PlannedOn = new DateOnly(2026, 10, 15), RecurrenceRule = "FREQ=DAILY",
        };
        await store.UpsertProviderSourceItemAsync(source);
        Assert.Equal(source.RecurrenceRule, (await store.GetTaskAsync(task.Id))!.EffectiveRecurrenceRule);
        handler.ConflictEntity = task.Id;
        handler.ConflictCode = "source_identity_conflict";
        await (await CreateClientAsync(store, handler)).SyncAsync();
        var card = Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.Equal(task.Id, card.TaskId);
        Assert.Equal("Local recovery copy", card.Title);
        Assert.EndsWith("no longer linked to its connected app.", card.ResolutionNotice);
        await store.StageUnpublishedTasksForPersonalCloudAsync(Instance, Device);
        Assert.DoesNotContain(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device), entry => entry.EntityId == task.Id);
        if (providerTaskMissing)
            await store.DetachProviderSourceItemAsync(source.Id);
        await store.ResolvePersonalCloudTaskConflictAsync(Instance, task.Id, keepDesktop: false);

        var reopened = new SqliteTaskStore(store.DatabasePath);
        await reopened.StageUnpublishedTasksForPersonalCloudAsync(Instance, Device);
        Assert.Empty(await reopened.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.DoesNotContain(await reopened.GetPendingPersonalCloudOutboxAsync(Instance, Device), entry => entry.EntityId == task.Id);
        Assert.Equal(source.Title, (await reopened.GetTaskAsync(task.Id))!.Title);
        Assert.Equal(task.ReminderAt, (await reopened.GetTaskAsync(task.Id))!.ReminderAt);
        Assert.Contains("\"msToDoReminderApplied\":true", (await reopened.GetTaskAsync(task.Id))!.SourceMetadataJson);

        var actions = new TaskApplicationService(reopened, () => new PersonalCloudConnectionProfile
        {
            InstanceId = Instance, DeviceId = Device, ServiceOrigin = new("https://synthetic.example.test/"),
            ArtifactVersion = "1.2.3", ConnectedAt = DateTimeOffset.UtcNow,
        });
        var updated = await actions.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = task.Id, Title = OptionalValue<string?>.Set("Editable local copy"),
            PlannedOn = OptionalValue<DateOnly?>.Set(new DateOnly(2026, 10, 16)), Completed = OptionalValue<bool>.Set(true),
        });
        Assert.Equal("Editable local copy", updated.Title);
        Assert.True(updated.IsCompleted);
        if (!providerTaskMissing)
            await reopened.UpsertProviderSourceItemAsync(source);
        var refreshed = (await reopened.GetTaskAsync(task.Id))!;
        Assert.True(refreshed.IsCompleted);
        Assert.Equal(new DateOnly(2026, 10, 16), refreshed.PlannedOn);
        Assert.Null(refreshed.SourceIntegrationId);
        Assert.Null(refreshed.EffectiveRecurrenceRule);
        var sources = await reopened.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true, includeIgnored: true);
        if (providerTaskMissing)
            Assert.Empty(sources);
        else
        {
            var originalSource = Assert.Single(sources);
            Assert.Equal(ProviderSourceAdoptionStates.Ignored, originalSource.AdoptionState);
            Assert.Null(originalSource.AdoptedTaskId);
            Assert.Equal(source.RecurrenceRule, originalSource.RecurrenceRule);
        }
        Assert.DoesNotContain(await reopened.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All, IncludeSubtasks = true }),
            item => item.SourceExternalId == source.ExternalId);
        Assert.False((await actions.SetCompletedAsync(task.Id, false)).IsCompleted);
        Assert.Empty(await reopened.GetPendingCompletionsAsync(IntegrationIds.Todoist));
        Assert.Empty(await reopened.GetPendingTaskDateUpdatesAsync(IntegrationIds.Todoist));
        Assert.Equal("task_test", updated.ParentId);
        var moved = await actions.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = task.Id, Space = OptionalValue<string?>.Set("space_destination"),
        });
        Assert.Equal("space_destination", moved.SpaceId);
        Assert.Null(moved.ParentId);
        Assert.Contains(await reopened.GetTasksAsync(new TaskQuery { SpaceId = "space_destination", Kind = TaskListKind.All }),
            item => item.Id == task.Id);
        Assert.Equal("space_test", (await actions.MoveTaskToSpaceAsync(task.Id, "space_test")).SpaceId);
        await reopened.StageUnpublishedTasksForPersonalCloudAsync(Instance, Device);
        Assert.DoesNotContain(await reopened.GetPendingPersonalCloudOutboxAsync(Instance, Device), entry => entry.EntityId == task.Id);
        await actions.DeleteTaskAsync(task.Id);
        Assert.Null(await reopened.GetTaskAsync(task.Id));
        await actions.ChangeRecentlyDeletedAsync(task.Id, permanently: true);
        Assert.False(await reopened.IsPersonalCloudTaskRecoveryCopyAsync(Instance, task.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recovery_copy_choice_clears_pending_or_failed_provider_writes(bool failed)
    {
        var (store, handler) = await ConflictStoreAsync();
        var task = new TaskItem
        {
            Id = "task_recovery_title", Title = "Synthetic recovery title", SpaceId = "space_test",
            SourceIntegrationId = IntegrationIds.Todoist, SourceExternalId = "synthetic-recovery-source",
            SourceProviderTaskId = "synthetic-recovery-provider-task",
        };
        await store.CreateRichTaskWithPersonalCloudIntentAsync(task, Instance, Device);
        var source = new ProviderSourceItem
        {
            Id = "provider_recovery_title", IntegrationId = IntegrationIds.Todoist, ProviderConnectionId = "todoist_default",
            ExternalId = "synthetic-recovery-source", ProviderTaskId = "synthetic-recovery-provider-task", Title = task.Title,
            AdoptionState = ProviderSourceAdoptionStates.Adopted, AdoptedTaskId = task.Id,
        };
        await store.UpsertProviderSourceItemAsync(source);
        var update = new PendingTaskTitleUpdate
        {
            Id = "pending_recovery_title", TaskId = task.Id, Provider = IntegrationIds.Todoist,
            ProviderTaskId = source.ProviderTaskId, Title = "Synthetic pending provider title",
        };
        await store.QueueTaskTitleUpdateAsync(update);
        var dateUpdate = new PendingTaskDateUpdate
        {
            Id = "pending_recovery_date", TaskId = task.Id, Provider = IntegrationIds.Todoist,
            ProviderTaskId = source.ProviderTaskId, PlannedOn = new DateOnly(2026, 9, 20),
        };
        await store.QueueTaskDateUpdateAsync(dateUpdate);
        var completion = new PendingCompletion
        {
            Id = "pending_recovery_completion", TaskId = task.Id, Provider = IntegrationIds.Todoist,
            ProviderTaskId = source.ProviderTaskId, Completed = true,
        };
        await store.QueueCompletionAsync(completion);
        if (failed)
        {
            Assert.True(await store.TryUpdatePendingTaskTitleUpdateRetryCountAsync(update, TaskSyncEngine.MaxProviderWriteAttempts));
            Assert.True(await store.MovePendingTaskTitleUpdateToFailedAsync(
                update with { RetryCount = TaskSyncEngine.MaxProviderWriteAttempts }, "Synthetic provider failure.", DateTimeOffset.UtcNow));
            Assert.True(await store.TryUpdatePendingTaskDateUpdateRetryCountAsync(dateUpdate, TaskSyncEngine.MaxProviderWriteAttempts));
            Assert.True(await store.MovePendingTaskDateUpdateToFailedAsync(
                dateUpdate with { RetryCount = TaskSyncEngine.MaxProviderWriteAttempts }, "Synthetic provider failure.", DateTimeOffset.UtcNow));
            Assert.True(await store.TryUpdatePendingCompletionRetryCountAsync(completion, TaskSyncEngine.MaxProviderWriteAttempts));
            Assert.True(await store.MovePendingCompletionToFailedAsync(
                completion with { RetryCount = TaskSyncEngine.MaxProviderWriteAttempts }, "Synthetic provider failure.", DateTimeOffset.UtcNow));
        }

        handler.ConflictEntity = task.Id;
        handler.ConflictCode = "source_identity_conflict";
        await (await CreateClientAsync(store, handler)).SyncAsync();
        Assert.Equal(task.Id, Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance)).TaskId);
        await store.StageUnpublishedTasksForPersonalCloudAsync(Instance, Device);
        await store.ResolvePersonalCloudTaskConflictAsync(Instance, task.Id, keepDesktop: false);

        var recoveryCopy = (await store.GetTaskAsync(task.Id))!;
        Assert.True(await store.IsPersonalCloudTaskRecoveryCopyAsync(Instance, task.Id));
        Assert.Null(recoveryCopy.SourceIntegrationId);
        Assert.Empty(await store.GetPendingTaskTitleUpdatesAsync(IntegrationIds.Todoist));
        Assert.Empty(await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.Todoist));
        Assert.Empty(await store.GetPendingCompletionsAsync(IntegrationIds.Todoist));
        Assert.Empty(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_step_survives_remote_parent_deletion_even_with_an_already_staged_relationship(bool alreadyStaged)
    {
        var (store, handler) = await ConflictStoreAsync();
        var child = new TaskItem { Id = "task_step", Title = "Keep this step", ParentId = "task_test", SpaceId = "space_test", Notes = "Step details" };
        if (alreadyStaged)
            await store.CreateRichTaskWithPersonalCloudIntentAsync(child, Instance, Device);
        else
            await store.UpsertTaskAsync(child);

        var removed = JsonSerializer.SerializeToNode(CloudTask())!;
        removed["deletedAt"] = "2026-10-14T00:00:00.000Z";
        handler.CurrentCheckpoint = 2;
        handler.ChangePageJson = PersonalCloudWorkspaceTests.Page(2, tasks: [removed]);
        handler.ConflictEntity = child.Id;
        handler.ConflictOperation = "task.setParent";
        handler.ConflictCode = "parent_not_found";
        handler.ConflictRetryable = true;
        if (alreadyStaged)
            await PatchAsync(store, "task_second", "notes", "Must upload behind the rejected relationship");

        var result = await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.Null(result.BlockedCode);
        Assert.Null(await store.GetTaskAsync("task_test"));
        var step = Assert.Single(await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All }), x => x.Id == child.Id);
        Assert.Null(step.ParentId);
        Assert.Equal(child.Notes, step.Notes);
        if (alreadyStaged)
        {
            Assert.Equal(2, result.PushedMutations);
            Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
            Assert.Equal(child.Id, Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance)).TaskId);
        }
        else
        {
            await store.StageUnpublishedTasksForPersonalCloudAsync(Instance, Device);
            var create = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device), entry => entry.EntityId == child.Id);
            Assert.Equal("task.createRich", create.Operation);
        }
    }

    [Fact]
    public async Task A_rejected_parent_deletion_does_not_change_the_step_relationship()
    {
        var (store, handler) = await ConflictStoreAsync();
        var step = new TaskItem { Id = "task_step", Title = "Keep the relationship", SpaceId = "space_test", ParentId = "task_test" };
        await store.UpsertTaskAsync(step);
        await store.DeleteTaskWithPersonalCloudIntentAsync("task_test", DateTimeOffset.UtcNow, 1, Instance, Device);
        handler.ConflictEntity = "task_test";
        handler.ConflictOperation = "task.delete";

        await (await CreateClientAsync(store, handler)).SyncAsync();
        Assert.Equal(step.ParentId, (await store.GetTaskAsync(step.Id))!.ParentId);
        await store.ResolvePersonalCloudTaskConflictAsync(Instance, "task_test", keepDesktop: false);
        Assert.NotNull(await store.GetTaskAsync("task_test"));
        Assert.Equal(step.ParentId, (await store.GetTaskAsync(step.Id))!.ParentId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_step_is_staged_as_top_level_when_the_old_clouds_parent_is_hidden(bool workspace)
    {
        const string replacement = "instance_replacement";
        var (store, _) = await ConflictStoreAsync();
        var step = new TaskItem { Id = "task_step", Title = "Send to replacement", SpaceId = "space_test", ParentId = "task_test" };
        await store.UpsertTaskAsync(step);
        var deletion = await store.DeleteTaskWithPersonalCloudIntentAsync("task_test", DateTimeOffset.UtcNow, 1, Instance, Device);
        await store.ApplyPersonalCloudChangePageAsync(replacement, Device, PersonalCloudWorkspaceTests.Page(1,
            [PersonalCloudWorkspaceTests.Space()], [PersonalCloudWorkspaceTests.Project()]));
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(replacement, workspace, providerCatalog: false);

        await store.StageUnpublishedTasksForPersonalCloudAsync(replacement, Device);

        Assert.Null((await store.GetTaskAsync(step.Id))!.ParentId);
        var pending = await store.GetPendingPersonalCloudOutboxAsync(replacement, Device);
        Assert.Contains(pending, entry => entry.EntityId == step.Id && entry.Operation == (workspace ? "task.createRich" : "task.create"));
        Assert.DoesNotContain(pending, entry => entry.EntityId == step.Id && entry.Operation == "task.setParent");
        Assert.DoesNotContain(pending, entry => entry.EntityId == step.ParentId);
        Assert.Equal(deletion, Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Project_delete_predictions_exclude_parked_edits_and_cloud_choice_resets_the_next_base(bool deleteBeforeParking)
    {
        var (store, handler) = await ConflictStoreAsync();
        var rejected = await PatchAsync(store, "task_test", "title", "Desktop title");
        await PatchAsync(store, "task_test", "notes", "Desktop notes");
        await PatchAsync(store, "task_test", "priority", 4);
        if (deleteBeforeParking) await store.DeleteProjectWithPersonalCloudIntentAsync("project_test", Instance, Device);
        await store.ParkPersonalCloudTaskConflictAsync(rejected);
        if (!deleteBeforeParking) await store.DeleteProjectWithPersonalCloudIntentAsync("project_test", Instance, Device);
        await using var database = new SqliteConnection($"Data Source={store.DatabasePath}");
        await database.OpenAsync();
        var predictions = database.CreateCommand();
        predictions.CommandText = "SELECT MAX(entity_version) FROM personal_cloud_workspace_indirect_versions WHERE instance_id=@i AND kind='tasks' AND entity_id='task_test'";
        predictions.Parameters.AddWithValue("@i", Instance);
        Assert.Equal(2L, await predictions.ExecuteScalarAsync());
        var cloud = JsonSerializer.SerializeToNode(CloudTask(version: 3))!;
        cloud["projectId"] = null;
        handler.CurrentCheckpoint = 2;
        handler.ChangePageJson = PersonalCloudWorkspaceTests.Page(2, projects: [PersonalCloudWorkspaceTests.Project(2, "2026-10-14T00:00:00.000Z")], tasks: [cloud]);
        var client = await CreateClientAsync(store, handler);
        var result = await client.SyncAsync();
        Assert.Null(result.BlockedCode);
        Assert.Equal(1, result.PushedMutations);
        var card = Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        await store.ResolvePersonalCloudTaskConflictAsync(Instance, card.TaskId, false, expectedRevision: card.RevisionToken);
        Assert.Equal(3, await store.GetPersonalCloudEntityVersionAsync(Instance, "task_test"));
        predictions.CommandText = "SELECT COUNT(*) FROM personal_cloud_workspace_indirect_versions WHERE instance_id=@i AND kind='tasks' AND entity_id='task_test'";
        Assert.Equal(0L, await predictions.ExecuteScalarAsync());
        var next = await PatchAsync(store, "task_test", "notes", "New desktop notes");
        using var mutation = JsonDocument.Parse(next.CanonicalJson);
        Assert.Equal(3, mutation.RootElement.GetProperty("baseEntityVersion").GetInt64());
        result = await client.SyncAsync();
        Assert.Null(result.BlockedCode);
        Assert.Equal(1, result.PushedMutations);
        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
    }

    [Fact]
    public async Task A_rejected_new_task_is_named_by_its_title_and_says_it_was_added_here()
    {
        var (store, handler) = await ConflictStoreAsync();
        var task = new TaskItem { Id = "local_rejected_create", Title = "Call the plumber", SpaceId = "space_test" };
        await store.CreateRichTaskWithPersonalCloudIntentAsync(task, Instance, Device);
        handler.ConflictEntity = task.Id;
        handler.ConflictCode = "entity_exists";
        await (await CreateClientAsync(store, handler)).SyncAsync();

        var card = Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.Equal(task.Id, card.TaskId);
        Assert.Equal("Call the plumber", card.Title);
        Assert.Equal("Changed on this desktop: Added on this desktop", card.Changes);
        Assert.DoesNotContain(task.Id, card.Title + card.Changes + card.ResolutionNotice);
        Assert.Contains("your other computers and the web app don't have it", card.ResolutionNotice);
        Assert.Contains("it is not deleted", card.ResolutionNotice);
        Assert.False(card.CanKeepDesktop);
    }

    [Fact]
    public async Task A_conflict_without_any_saved_title_never_shows_the_internal_id()
    {
        var (store, _) = await ConflictStoreAsync();
        var task = (await store.GetTaskAsync("task_test"))!;
        var delete = Assert.Single(await store.DeleteTaskSubtreeWithPersonalCloudIntentAsync(task.Id, [task],
            new Dictionary<string, long> { [task.Id] = 1 }, DateTimeOffset.UtcNow, Instance, Device));
        Assert.True(await store.ParkPersonalCloudTaskConflictAsync(delete));
        await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM personal_cloud_workspace_records WHERE entity_id=@id; UPDATE personal_cloud_task_conflicts SET base_record_json=NULL; UPDATE tasks SET title='' WHERE id=@id";
            command.Parameters.AddWithValue("@id", task.Id);
            await command.ExecuteNonQueryAsync();
        }

        var card = Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.Equal("A task without a title", card.Title);
        Assert.Equal("Changed on this desktop: Delete task", card.Changes);
    }

    [Fact]
    public async Task Dependent_completion_is_named_on_the_card_before_cloud_choice_discards_it()
    {
        var (store, _) = await ConflictStoreAsync();
        var child = JsonSerializer.SerializeToNode(PersonalCloudWorkspaceTests.TaskRecord("task_child"))!;
        child["title"] = "Child to complete"; child["parentId"] = "task_test";
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, PersonalCloudWorkspaceTests.Page(2, tasks: [child]));
        var rejected = await PatchAsync(store, "task_test", "title", "Desktop parent");
        await store.MoveTaskTreeToSpaceWithPersonalCloudIntentAsync("task_test", "space_destination", "Destination",
            new Dictionary<string, long> { ["task_test"] = 2, ["task_child"] = 1 }, Instance, Device);
        await store.ParkPersonalCloudTaskConflictAsync(rejected);
        await store.CompleteTaskWithPersonalCloudIntentAsync("task_child", DateTimeOffset.UtcNow,
            (await store.GetPersonalCloudEntityVersionAsync(Instance, "task_child"))!.Value, Instance, Device);
        var card = Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.Contains("Complete task: Child to complete", card.ResolutionNotice);
        Assert.False(card.CanKeepDesktop);
        await store.ResolvePersonalCloudTaskConflictAsync(Instance, card.TaskId, false, expectedRevision: card.RevisionToken);
        Assert.False((await store.GetTaskAsync("task_child"))!.IsCompleted);
        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
    }

    [Fact]
    public async Task Child_edit_before_parked_move_uploads_and_survives_discarding_the_move()
    {
        var (store, handler) = await ConflictStoreAsync();
        var child = JsonSerializer.SerializeToNode(PersonalCloudWorkspaceTests.TaskRecord("task_child"))!;
        child["parentId"] = "task_test";
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, PersonalCloudWorkspaceTests.Page(2, tasks: [child]));
        var rejected = await PatchAsync(store, "task_test", "title", "Desktop parent");
        await PatchAsync(store, "task_child", "notes", "Independent child notes");
        await store.MoveTaskTreeToSpaceWithPersonalCloudIntentAsync("task_test", "space_destination", "Destination",
            new Dictionary<string, long> { ["task_test"] = 2, ["task_child"] = 2 }, Instance, Device);
        await store.ParkPersonalCloudTaskConflictAsync(rejected);
        Assert.Equal("task_child", Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device)).EntityId);
        child["entityVersion"] = 2; child["notes"] = "Independent child notes";
        handler.CurrentCheckpoint = 3;
        handler.ChangePageJson = PersonalCloudWorkspaceTests.Page(3, tasks: [CloudTask(), child]);
        var result = await (await CreateClientAsync(store, handler)).SyncAsync();
        Assert.Null(result.BlockedCode);
        Assert.Equal(1, result.PushedMutations);
        var card = Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        await store.ResolvePersonalCloudTaskConflictAsync(Instance, card.TaskId, false, expectedRevision: card.RevisionToken);
        var restored = (await store.GetTaskAsync("task_child"))!;
        Assert.Equal("Independent child notes", restored.Notes);
        Assert.Equal("space_test", restored.SpaceId);
        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        await store.EnsureNoPendingPersonalCloudIntentsAsync();
    }

    [Fact]
    public async Task Project_deletion_stays_uploadable_and_task_conflict_can_resolve_after_its_echo()
    {
        var (store, handler) = await ConflictStoreAsync();
        var rejected = await PatchAsync(store, "task_test", "title", "Desktop title");
        await store.DeleteProjectWithPersonalCloudIntentAsync("project_test", Instance, Device);
        await store.ParkPersonalCloudTaskConflictAsync(rejected);
        Assert.Equal("project.delete", Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device)).Operation);
        var card = Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        var pending = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() =>
            store.ResolvePersonalCloudTaskConflictAsync(Instance, card.TaskId, false, expectedRevision: card.RevisionToken));
        Assert.Equal("pending_intents", pending.Code);
        var cloud = JsonSerializer.SerializeToNode(CloudTask(version: 3))!;
        cloud["projectId"] = null;
        handler.CurrentCheckpoint = 2;
        handler.ChangePageJson = PersonalCloudWorkspaceTests.Page(2, projects: [PersonalCloudWorkspaceTests.Project(2, "2026-10-14T00:00:00.000Z")], tasks: [cloud]);
        var result = await (await CreateClientAsync(store, handler)).SyncAsync();
        Assert.Null(result.BlockedCode);
        Assert.Equal(1, result.PushedMutations);
        card = Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        await store.ResolvePersonalCloudTaskConflictAsync(Instance, card.TaskId, false, expectedRevision: card.RevisionToken);
        Assert.Null((await store.GetTaskAsync("task_test"))!.ProjectId);
        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        await store.EnsureNoPendingPersonalCloudIntentsAsync();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Dependent_child_edits_park_and_resolve_with_parent_move(bool editAfterParking, bool completeChild)
    {
        var (store, handler) = await ConflictStoreAsync();
        var child = JsonSerializer.SerializeToNode(PersonalCloudWorkspaceTests.TaskRecord("task_child"))!;
        child["parentId"] = "task_test";
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, PersonalCloudWorkspaceTests.Page(2, tasks: [child]));
        var rejected = await PatchAsync(store, "task_test", "title", "Desktop parent");
        await store.MoveTaskTreeToSpaceWithPersonalCloudIntentAsync("task_test", "space_destination", "Destination",
            new Dictionary<string, long> { ["task_test"] = 2, ["task_child"] = 1 }, Instance, Device);
        if (!editAfterParking) await PatchAsync(store, "task_child", "notes", "Desktop child notes");
        await store.ParkPersonalCloudTaskConflictAsync(rejected);
        if (editAfterParking) await PatchAsync(store, "task_child", "notes", "Desktop child notes");
        if (completeChild)
            await store.CompleteTaskWithPersonalCloudIntentAsync("task_child", DateTimeOffset.UtcNow,
                (await store.GetPersonalCloudEntityVersionAsync(Instance, "task_child"))!.Value, Instance, Device);
        await PatchAsync(store, "task_second", "notes", "Unrelated");
        Assert.Equal("task_second", Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device)).EntityId);
        var card = Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.False(card.CanKeepDesktop);
        Assert.Contains(card.Fields, f => f.DesktopValue == "Desktop child notes");
        handler.CurrentCheckpoint = 3;
        handler.ChangePageJson = PersonalCloudWorkspaceTests.Page(3, tasks: [CloudTask(), child]);
        var result = await (await CreateClientAsync(store, handler)).SyncAsync();
        Assert.Null(result.BlockedCode);
        Assert.Equal(1, result.PushedMutations);
        await store.ResolvePersonalCloudTaskConflictAsync(Instance, "task_test", false);
        Assert.Equal("space_test", (await store.GetTaskAsync("task_child"))!.SpaceId);
        Assert.Equal("Notes", (await store.GetTaskAsync("task_child"))!.Notes);
        Assert.False((await store.GetTaskAsync("task_child"))!.IsCompleted);
        Assert.Equal(1, await store.GetPersonalCloudEntityVersionAsync(Instance, "task_child"));
        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        await store.EnsureNoPendingPersonalCloudIntentsAsync();
        await store.CompleteTaskWithPersonalCloudIntentAsync("task_child", DateTimeOffset.UtcNow, 1, Instance, Device);
        Assert.Equal(2, Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device)).DeviceSequence);
        result = await (await CreateClientAsync(store, handler)).SyncAsync();
        Assert.Null(result.BlockedCode);
        Assert.Equal(1, result.PushedMutations);
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        await store.EnsureNoPendingPersonalCloudIntentsAsync();
    }

    [Fact]
    public async Task First_workspace_sync_pulls_comparison_records_without_replacing_parked_edits()
    {
        var (store, handler) = await ConflictStoreAsync();
        var rejected = await PatchAsync(store, "task_test", "title", "Desktop title");
        await store.ParkPersonalCloudTaskConflictAsync(rejected);
        await using var connection = new SqliteConnection($"Data Source={store.DatabasePath}");
        await connection.OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = "UPDATE personal_cloud_workspace_capabilities SET hydrated=0";
        await command.ExecuteNonQueryAsync();
        handler.WorkspaceBootstrapJson = PersonalCloudK0Codec.Serialize(new
        {
            protocolVersion = 1, product = "tasks", checkpoint = 2,
            snapshot = new { spaces = new[] { PersonalCloudWorkspaceTests.Space() }, projects = new[] { PersonalCloudWorkspaceTests.Project() },
                tasks = new[] { CloudTask() }, tombstones = Array.Empty<object>(), labels = Array.Empty<object>(),
                taskLabels = Array.Empty<object>(), sourceDescriptors = Array.Empty<object>(), externalCommands = Array.Empty<object>(),
                catalog = Array.Empty<object>(), intents = Array.Empty<object>(), routes = Array.Empty<object>() },
        });
        handler.CurrentCheckpoint = 2;
        handler.ChangePageJson = PersonalCloudWorkspaceTests.Page(2, tasks: [CloudTask()]);
        var result = await (await CreateClientAsync(store, handler)).SyncAsync();
        Assert.Null(result.BlockedCode);
        Assert.True(handler.ChangeRequests > 0);
        Assert.False(await store.HasPersonalCloudWorkspaceBaselineAsync(Instance));
        Assert.Equal("Desktop title", (await store.GetTaskAsync("task_test"))!.Title);
        Assert.Equal("Cloud title", Assert.Single(Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance)).Fields).CloudValue);
        await store.ResolvePersonalCloudTaskConflictAsync(Instance, "task_test", false);
        await (await CreateClientAsync(store, handler)).SyncAsync();
        Assert.True(await store.HasPersonalCloudWorkspaceBaselineAsync(Instance));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Card_revision_rejects_choices_after_cloud_or_parked_rows_change(bool changeCloud, bool keepDesktop)
    {
        var (store, _) = await ConflictStoreAsync();
        var rejected = await PatchAsync(store, "task_test", "title", "Desktop title");
        await store.ParkPersonalCloudTaskConflictAsync(rejected);
        var card = Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        if (changeCloud)
            await store.ApplyPersonalCloudChangePageAsync(Instance, Device, PersonalCloudWorkspaceTests.Page(2, tasks: [CloudTask()]));
        else
            await PatchAsync(store, "task_test", "title", "Later desktop title");
        var error = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() =>
            store.ResolvePersonalCloudTaskConflictAsync(Instance, card.TaskId, keepDesktop, expectedRevision: card.RevisionToken));
        Assert.Equal("conflict_changed", error.Code);
        var refreshed = Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.NotEqual(card.RevisionToken, refreshed.RevisionToken);
        Assert.Equal(changeCloud ? "Desktop title" : "Later desktop title", (await store.GetTaskAsync("task_test"))!.Title);
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        await store.ResolvePersonalCloudTaskConflictAsync(Instance, refreshed.TaskId, keepDesktop, expectedRevision: refreshed.RevisionToken);
        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "provider_rejected")]
    [InlineData(true, "provider_rejected")]
    public async Task Unversioned_provider_rows_upload_and_settle_whether_authored_before_or_after_parking(bool parkFirst, string? error)
    {
        var (store, handler) = await ConflictStoreAsync();
        var rejected = await PatchAsync(store, "task_test", "title", "Desktop title");
        if (parkFirst) await store.ParkPersonalCloudTaskConflictAsync(rejected);
        var source = new K0SafeSourceDescriptor { IntegrationKind = "todoist", ExternalIdHash = new string('a', 64),
            Title = "Source title", RefreshedAt = "2026-10-13T00:00:00.000Z" };
        await using var connection = new SqliteConnection($"Data Source={store.DatabasePath}");
        await connection.OpenAsync();
        var seed = connection.CreateCommand();
        seed.CommandText = """
            INSERT INTO personal_cloud_provider_sources(instance_id,task_id,source_json) VALUES(@i,'task_test',@j);
            INSERT INTO personal_cloud_provider_attempts(claim_id,instance_id,task_id,requested_seq,device_id,account_binding,command,source_json,state)
            VALUES('claim_conflict',@i,'task_test',42,@d,'synthetic_account','complete',@j,'dispatching');
            """;
        seed.Parameters.AddWithValue("@i", Instance); seed.Parameters.AddWithValue("@d", Device);
        seed.Parameters.AddWithValue("@j", PersonalCloudK0Codec.Serialize(source));
        await seed.ExecuteNonQueryAsync();
        await store.CompletePersonalCloudProviderAttemptAsync(Instance,
            new("claim_conflict", "task_test", 42, Device, "synthetic_account", "complete", "dispatching", source), error);
        await store.EnqueuePersonalCloudSourceSnapshotAsync(Instance, Device, "task_test",
            source with { Title = "Refreshed source title", RefreshedAt = "2026-10-13T01:00:00.000Z" });
        if (!parkFirst) await store.ParkPersonalCloudTaskConflictAsync(rejected);

        var pending = await store.GetPendingPersonalCloudOutboxAsync(Instance, Device);
        Assert.Equal(new long[] { 1, 2 }, pending.Select(r => r.DeviceSequence));
        Assert.Equal(new[] { error is null ? "externalCommand.confirm" : "externalCommand.reject", "source.refreshSnapshot" }, pending.Select(r => r.Operation));
        var attempt = connection.CreateCommand();
        attempt.CommandText = "SELECT result_mutation_id FROM personal_cloud_provider_attempts WHERE claim_id='claim_conflict'";
        Assert.Equal(pending[0].MutationId, await attempt.ExecuteScalarAsync());
        Assert.True(Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance)).CanKeepDesktop);
        handler.CurrentCheckpoint = 2;
        handler.ChangePageJson = PersonalCloudWorkspaceTests.Page(2, tasks: [CloudTask()]);
        var result = await (await CreateClientAsync(store, handler)).SyncAsync();
        Assert.Equal(2, result.PushedMutations);
        Assert.Null(result.BlockedCode);
        Assert.Equal(pending.Select(r => r.CanonicalJson), handler.Envelopes);
        attempt.CommandText = "SELECT state FROM personal_cloud_provider_attempts WHERE claim_id='claim_conflict'";
        Assert.Equal("settled", await attempt.ExecuteScalarAsync());
        await store.ResolvePersonalCloudTaskConflictAsync(Instance, "task_test", false);
        await store.EnsureNoPendingPersonalCloudIntentsAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Missing_cached_cloud_can_discard_conflict_and_restore_base_or_keep_recovery_copy(bool unknownBase)
    {
        var (store, _) = await ConflictStoreAsync();
        var rejected = await PatchAsync(store, "task_test", "title", "Desktop title");
        await store.ParkPersonalCloudTaskConflictAsync(rejected);
        await using var connection = new SqliteConnection($"Data Source={store.DatabasePath}");
        await connection.OpenAsync();
        var remove = connection.CreateCommand();
        remove.CommandText = "DELETE FROM personal_cloud_workspace_records WHERE kind='tasks' AND entity_id='task_test';" +
            (unknownBase ? "UPDATE personal_cloud_task_conflicts SET base_record_json=NULL;" : "");
        await remove.ExecuteNonQueryAsync();
        var conflict = Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.False(conflict.CanKeepDesktop);
        Assert.Contains("recovery copy", conflict.ResolutionNotice);
        await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => store.ResolvePersonalCloudTaskConflictAsync(Instance, "task_test", true));
        await store.ResolvePersonalCloudTaskConflictAsync(Instance, "task_test", false);
        Assert.Equal(unknownBase ? "Desktop title" : "Example", (await store.GetTaskAsync("task_test"))!.Title);
        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        await store.EnsureNoPendingPersonalCloudIntentsAsync();
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, PersonalCloudWorkspaceTests.Page(2, tasks: [CloudTask()]));
        Assert.Equal("Cloud title", (await store.GetTaskAsync("task_test"))!.Title);
    }

    [Fact]
    public async Task Project_conflict_values_show_names_including_deleted_projects()
    {
        var (store, _) = await ConflictStoreAsync();
        var project = JsonSerializer.SerializeToNode(PersonalCloudWorkspaceTests.Project())!;
        project["id"] = "project_destination"; project["name"] = "Destination project";
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, PersonalCloudWorkspaceTests.Page(2, projects: [project]));
        var rejected = await PatchAsync(store, "task_test", "projectId", "project_destination");
        await store.ParkPersonalCloudTaskConflictAsync(rejected);
        var field = Assert.Single(Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance)).Fields);
        Assert.Equal("Project", field.DisplayName);
        Assert.Equal("Destination project", field.DesktopValue);
        Assert.Equal("Project", field.CloudValue);
        project["entityVersion"] = 2; project["deletedAt"] = "2026-10-13T00:00:00.000Z";
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, PersonalCloudWorkspaceTests.Page(3, projects: [project]));
        Assert.Equal("Destination project", Assert.Single(Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance)).Fields).DesktopValue);
    }

    [Fact]
    public async Task Matching_values_explain_the_card_and_migration_index_survives_reopen()
    {
        var (store, _) = await ConflictStoreAsync();
        var rejected = await PatchAsync(store, "task_test", "title", "Example");
        await store.ParkPersonalCloudTaskConflictAsync(rejected);
        var reopened = new SqliteTaskStore(store.DatabasePath); await reopened.InitializeAsync();
        var conflict = Assert.Single(await reopened.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.Empty(conflict.Fields);
        Assert.Contains("already match the cloud", conflict.ResolutionNotice);
        await using var connection = new SqliteConnection($"Data Source={store.DatabasePath}"); await connection.OpenAsync();
        var index = connection.CreateCommand();
        index.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='ix_personal_cloud_task_conflicts_entity'";
        Assert.Equal(1L, await index.ExecuteScalarAsync());
        Assert.Equal(1, await reopened.AutoResolvePersonalCloudTaskConflictsAsync(Instance));
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("reopen")]
    [InlineData("delete")]
    [InlineData("move")]
    [InlineData("label")]
    [InlineData("legacy")]
    public async Task New_operations_on_parked_tasks_never_upload_or_resequence_attempted_rows(string operation)
    {
        var (store, handler) = await ConflictStoreAsync();
        var rejected = await PatchAsync(store, "task_test", "title", "Desktop title");
        await store.ParkPersonalCloudTaskConflictAsync(rejected);
        if (operation == "reopen")
            await store.CompleteTaskWithPersonalCloudIntentAsync("task_test", DateTimeOffset.UtcNow, 2, Instance, Device);
        switch (operation)
        {
            case "complete": await store.CompleteTaskWithPersonalCloudIntentAsync("task_test", DateTimeOffset.UtcNow, 2, Instance, Device); break;
            case "reopen": await store.ReopenTaskWithPersonalCloudIntentAsync("task_test", DateTimeOffset.UtcNow, 3, Instance, Device); break;
            case "delete": await store.DeleteTaskWithPersonalCloudIntentAsync("task_test", DateTimeOffset.UtcNow, 2, Instance, Device); break;
            case "move": await store.MoveTaskTreeToSpaceWithPersonalCloudIntentAsync("task_test", "space_destination", "Destination", new Dictionary<string, long> { ["task_test"] = 2 }, Instance, Device); break;
            case "label": await store.MutateTaskRelationshipWithPersonalCloudIntentAsync("task_test", "task.addLabel", "label_new", "New label", 2, Instance, Device); break;
            case "legacy": await store.UpdateTaskPriorityWithPersonalCloudIntentAsync("task_test", 1, 2, Instance, Device); break;
        }
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        var conflict = Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        if (operation != "legacy")
        {
            Assert.False(conflict.CanKeepDesktop);
            Assert.Contains("discards all parked desktop changes", conflict.ResolutionNotice);
            Assert.NotEmpty(conflict.ResolutionNotice);
            var error = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => store.ResolvePersonalCloudTaskConflictAsync(Instance, "task_test", true));
            Assert.Equal("invalid_transition", error.Code);
        }
        await PatchAsync(store, "task_second", "notes", "Unrelated");
        await PatchAsync(store, "task_third", "notes", "More unrelated");
        var original = await store.GetPendingPersonalCloudOutboxAsync(Instance, Device);
        Assert.Equal(new long[] { 1, 2 }, original.Select(r => r.DeviceSequence));
        var client = await CreateClientAsync(store, handler);
        handler.CurrentCheckpoint = 2;
        handler.ChangePageJson = PersonalCloudWorkspaceTests.Page(2, tasks: [CloudTask()]);
        handler.LoseResponse = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => client.SyncAsync());
        Assert.Equal(original, await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        handler.LoseResponse = false;
        await client.SyncAsync();
        Assert.Equal(2, handler.DuplicateReceipts);
        Assert.Equal(original.Select(r => r.CanonicalJson), handler.Envelopes.Skip(2));
        await store.ResolvePersonalCloudTaskConflictAsync(Instance, "task_test", false);
        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.False((await store.GetTaskAsync("task_test"))!.IsCompleted);
    }

    [Fact]
    public async Task Auto_resolution_skips_pending_uploads_and_commits_other_safe_tasks()
    {
        var (store, _) = await ConflictStoreAsync();
        var first = await PatchAsync(store, "task_test", "title", "Desktop title");
        await store.ParkPersonalCloudTaskConflictAsync(first);
        await using var connection = new SqliteConnection($"Data Source={store.DatabasePath}");
        await connection.OpenAsync();
        var insert = connection.CreateCommand();
        insert.CommandText = """
            INSERT INTO personal_cloud_outbox(mutation_id,product,instance_id,device_id,device_sequence,operation,entity_id,canonical_json,canonical_hash,created_at)
            VALUES(@m,'tasks',@i,@d,1,'task.patch','task_test',@j,@h,1);
            UPDATE personal_cloud_device_state SET next_device_sequence=2 WHERE instance_id=@i AND device_id=@d;
            """;
        insert.Parameters.AddWithValue("@m", first.MutationId); insert.Parameters.AddWithValue("@i", Instance); insert.Parameters.AddWithValue("@d", Device);
        insert.Parameters.AddWithValue("@j", first.CanonicalJson); insert.Parameters.AddWithValue("@h", first.CanonicalHash);
        await insert.ExecuteNonQueryAsync();
        var second = await PatchAsync(store, "task_second", "title", "Second desktop title");
        await store.ParkPersonalCloudTaskConflictAsync(second);
        // The refusal came because the cloud copy moved on, and a later download shows that it did, without touching the title:
        // safe to send again. (On a record no newer than the refused edit's base, it waits instead; see
        // A_refused_edit_is_not_settled_from_a_cloud_record_older_than_the_cloud_copy.)
        var moved = connection.CreateCommand();
        moved.CommandText = """
            UPDATE personal_cloud_workspace_records SET entity_version=entity_version+1,
              canonical_json=json_set(canonical_json,'$.entityVersion',entity_version+1)
            WHERE instance_id=@i AND kind='tasks' AND entity_id='task_second'
            """;
        moved.Parameters.AddWithValue("@i", Instance);
        Assert.Equal(1, await moved.ExecuteNonQueryAsync());
        Assert.Equal(1, await store.AutoResolvePersonalCloudTaskConflictsAsync(Instance));
        Assert.Equal("task_test", Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance)).TaskId);
        Assert.Contains(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device), r => r.MutationId == first.MutationId && r.CanonicalJson == first.CanonicalJson);
    }

    [Theory]
    [InlineData("provider")]
    [InlineData("deleted")]
    [InlineData("archived")]
    [InlineData("missing")]
    [InlineData("other-space")]
    public async Task Unsafe_replay_is_flagged_and_manual_keep_preserves_conflict_without_enqueuing(string reason)
    {
        var (store, _) = await ConflictStoreAsync();
        var rejected = await PatchAsync(store, "task_test", reason == "provider" ? "title" : "projectId", reason == "provider" ? "Desktop title" : "project_test");
        await store.ParkPersonalCloudTaskConflictAsync(rejected);
        var cloud = JsonSerializer.SerializeToNode(CloudTask())!;
        cloud["projectId"] = null;
        var project = JsonSerializer.SerializeToNode(PersonalCloudWorkspaceTests.Project(2))!;
        if (reason == "provider")
        {
            cloud["source"] = JsonNode.Parse(PersonalCloudK0Codec.Serialize(PersonalCloudK0Mapper.CreateSafeSourceDescriptor(new Openza.Tasks.Core.Models.TaskItem {
                Id = "task_test", Title = "Cloud title", SourceIntegrationId = Openza.Tasks.Core.Models.IntegrationIds.Todoist, SourceExternalId = "synthetic_source" })));
            cloud["sourceOwnerDeviceId"] = Device;
        }
        else if (reason == "deleted") project["deletedAt"] = "2026-10-13T00:00:00.000Z";
        else if (reason == "archived") project["status"] = "archived";
        else if (reason == "other-space") project["spaceId"] = "space_elsewhere";
        else
        {
            await using var connection = new SqliteConnection($"Data Source={store.DatabasePath}"); await connection.OpenAsync();
            var remove = connection.CreateCommand(); remove.CommandText = "DELETE FROM personal_cloud_workspace_records WHERE kind='projects'"; await remove.ExecuteNonQueryAsync();
        }
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, PersonalCloudWorkspaceTests.Page(2,
            spaces: reason == "other-space" ? [PersonalCloudWorkspaceTests.Space("space_elsewhere")] : [],
            projects: reason is "provider" or "missing" ? [] : [project], tasks: [cloud]));
        var conflict = Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.False(conflict.CanKeepDesktop);
        Assert.NotEmpty(conflict.ResolutionNotice);
        Assert.Equal(0, await store.AutoResolvePersonalCloudTaskConflictsAsync(Instance));
        var error = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => store.ResolvePersonalCloudTaskConflictAsync(Instance, "task_test", true));
        Assert.Equal("invalid_transition", error.Code);
        Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        await store.ResolvePersonalCloudTaskConflictAsync(Instance, "task_test", false);
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
    }

    private async Task<(SqliteTaskStore Store, Handler Handler)> ConflictStoreAsync(bool batch = true)
    {
        var (store, handler) = await FanoutStoreAsync(false);
        if (batch) handler.CapabilityOverride = handler.CapabilityOverride![..^1] + ",\"mutationBatch\":{\"protocolVersion\":1,\"path\":\"/v1/tasks/mutations/batch\",\"maxMutations\":2,\"maxRequestUtf8Bytes\":16384}}";
        handler.StrictSequencing = true;
        return (store, handler);
    }

    private static async Task<PersonalCloudK1OutboxEntry> PatchAsync(SqliteTaskStore store, string taskId, string field, object? value)
    {
        var task = (await store.GetTaskAsync(taskId))!;
        return await store.PatchTaskWithPersonalCloudIntentAsync(taskId, new Dictionary<string, object?> { [field] = value }, task.Revision, Instance, Device);
    }

    private static object CloudTask(long version = 2, string title = "Cloud title", string? notes = "Notes")
    {
        var node = JsonSerializer.SerializeToNode(PersonalCloudWorkspaceTests.TaskRecord(version: version))!;
        node["title"] = title; node["notes"] = notes;
        return node;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Conflict_parks_all_task_edits_and_unrelated_uploads_continue_contiguously_in_same_pass(bool batch)
    {
        var (store, handler) = await ConflictStoreAsync(batch);
        var first = await PatchAsync(store, "task_test", "title", "Desktop title");
        await PatchAsync(store, "task_test", "priority", 1);
        var unrelated = await PatchAsync(store, "task_second", "notes", "Unrelated");
        handler.ConflictEntity = "task_test";
        handler.CurrentCheckpoint = 2;
        handler.ChangePageJson = PersonalCloudWorkspaceTests.Page(2, tasks: [CloudTask()]);
        var result = await (await CreateClientAsync(store, handler)).SyncAsync();
        Assert.Null(result.BlockedCode);
        Assert.Equal(1, result.PushedMutations);
        Assert.Equal(1, result.TaskConflictCount);
        using var sent = JsonDocument.Parse(Assert.Single(handler.Envelopes));
        Assert.Equal("task_second", sent.RootElement.GetProperty("entityId").GetString());
        Assert.Equal(1, sent.RootElement.GetProperty("deviceSequence").GetInt64());
        Assert.NotEqual(unrelated.MutationId, sent.RootElement.GetProperty("mutationId").GetString());
        Assert.Equal("Desktop title", (await store.GetTaskAsync("task_test"))!.Title);
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        var reopened = new SqliteTaskStore(store.DatabasePath); await reopened.InitializeAsync();
        var conflict = Assert.Single(await reopened.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.Equal(2, conflict.Fields.Count);
        Assert.Contains(conflict.Fields, f => f.Name == "title" && f.DesktopValue == "Desktop title" && f.CloudValue == "Cloud title");
        Assert.True(await reopened.GetPersonalCloudEntityVersionAsync(Instance, first.EntityId) >= 3);
        var guard = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => reopened.EnsureNoPendingPersonalCloudIntentsAsync());
        Assert.Equal("pending_intents", guard.Code);
        await PatchAsync(reopened, "task_third", "notes", "Next unrelated");
        Assert.Equal(2, Assert.Single(await reopened.GetPendingPersonalCloudOutboxAsync(Instance, Device)).DeviceSequence);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Safe_field_conflict_auto_resolves_without_overwriting_cloud_fields(bool alreadyEqual)
    {
        var (store, handler) = await ConflictStoreAsync();
        await PatchAsync(store, "task_test", "title", "Desktop title");
        handler.ConflictEntity = "task_test"; handler.CurrentCheckpoint = 2;
        handler.ChangePageJson = PersonalCloudWorkspaceTests.Page(2, tasks: [CloudTask(title: alreadyEqual ? "Desktop title" : "Example", notes: "Cloud notes")]);
        var client = await CreateClientAsync(store, handler);
        var result = await client.SyncAsync();
        Assert.Equal(0, result.TaskConflictCount);
        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        var pending = await store.GetPendingPersonalCloudOutboxAsync(Instance, Device);
        Assert.Equal(alreadyEqual ? 0 : 1, pending.Count);
        Assert.Equal("Cloud notes", (await store.GetTaskAsync("task_test"))!.Notes);
        Assert.Equal("Desktop title", (await store.GetTaskAsync("task_test"))!.Title);
        if (!alreadyEqual)
        {
            using var patch = JsonDocument.Parse(pending[0].CanonicalJson);
            Assert.Equal(2, patch.RootElement.GetProperty("baseEntityVersion").GetInt64());
            Assert.Single(patch.RootElement.GetProperty("payload").GetProperty("fields").EnumerateObject());
            handler.ConflictEntity = null;
            Assert.Equal(1, (await client.SyncAsync()).PushedMutations);
        }
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
    }

    [Fact]
    public async Task A_card_shows_what_another_computer_wrote_in_the_older_one_field_form()
    {
        var (store, handler) = await ConflictStoreAsync();
        handler.CurrentCheckpoint = 2;
        handler.ChangePageJson = PersonalCloudK0Codec.Serialize(new
        {
            protocolVersion = 1, product = "tasks", nextCheckpoint = 2,
            changes = new[] { new { protocolVersion = 1, product = "tasks", changeSeq = 2, mutationId = "mutation_other_notes",
                operation = "task.updatedOpenzaFields", entityKind = "task", entityId = "task_test", entityVersion = 2,
                payload = new { task = new { id = "task_test", notes = "Other computer's notes" } }, serverAcceptedAt = "2026-10-15T00:00:02.000Z" } },
        });
        var client = await CreateClientAsync(store, handler);
        await client.SyncAsync();
        Assert.Equal("Other computer's notes", (await store.GetTaskAsync("task_test"))!.Notes);

        await PatchAsync(store, "task_test", "notes", "Desktop notes");
        handler.ConflictEntity = "task_test";
        handler.ChangePageJson = PersonalCloudK0Codec.Serialize(new { protocolVersion = 1, product = "tasks", nextCheckpoint = 2, changes = Array.Empty<object>() });
        await client.SyncAsync();

        var field = Assert.Single(Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance)).Fields);
        Assert.Equal(("notes", "Desktop notes", "Other computer's notes"), (field.Name, field.DesktopValue, field.CloudValue));
    }

    [Fact]
    public async Task A_refused_edit_is_not_settled_from_a_cloud_record_older_than_the_cloud_copy()
    {
        var (store, handler) = await ConflictStoreAsync();
        await PatchAsync(store, "task_test", "notes", "Desktop notes");
        handler.ConflictEntity = "task_test"; handler.CurrentCheckpoint = 2;
        // Another computer changed the title in the older one-field form: the version moves on, the record here does not.
        handler.ChangePageJson = PersonalCloudK0Codec.Serialize(new
        {
            protocolVersion = 1, product = "tasks", nextCheckpoint = 2,
            changes = new[] { new { protocolVersion = 1, product = "tasks", changeSeq = 2, mutationId = "mutation_other_title",
                operation = "task.updatedOpenzaFields", entityKind = "task", entityId = "task_test", entityVersion = 2,
                payload = new { task = new { id = "task_test", title = "Other computer's title" } }, serverAcceptedAt = "2026-10-15T00:00:02.000Z" } },
        });

        var result = await (await CreateClientAsync(store, handler)).SyncAsync();

        // Settling from the outdated record would send the edit again on the old version, to be refused again, with no card.
        Assert.Equal(1, result.TaskConflictCount);
        var card = Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));

        // Keeping this desktop's note sends it on the newest version, so the cloud takes it this time.
        await store.ResolvePersonalCloudTaskConflictAsync(Instance, card.TaskId, keepDesktop: true);
        var patch = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        using var sent = JsonDocument.Parse(patch.CanonicalJson);
        Assert.Equal(2, sent.RootElement.GetProperty("baseEntityVersion").GetInt64());
        Assert.Equal("Desktop notes", sent.RootElement.GetProperty("payload").GetProperty("fields").GetProperty("notes").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Same_field_conflict_requires_choice_and_both_choices_converge(bool keepDesktop)
    {
        var (store, handler) = await ConflictStoreAsync();
        await store.UpdateTaskTitleWithPersonalCloudIntentAsync("task_test", "Desktop title", 1, Instance, Device);
        handler.ConflictEntity = "task_test"; handler.CurrentCheckpoint = 2;
        handler.ChangePageJson = PersonalCloudWorkspaceTests.Page(2, tasks: [CloudTask(notes: "Cloud notes")]);
        var client = await CreateClientAsync(store, handler);
        Assert.Equal(1, (await client.SyncAsync()).TaskConflictCount);
        Assert.Equal(0, await store.AutoResolvePersonalCloudTaskConflictsAsync(Instance));
        await store.ResolvePersonalCloudTaskConflictAsync(Instance, "task_test", keepDesktop);
        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.Equal(keepDesktop ? "Desktop title" : "Cloud title", (await store.GetTaskAsync("task_test"))!.Title);
        Assert.Equal("Cloud notes", (await store.GetTaskAsync("task_test"))!.Notes);
        handler.ConflictEntity = null;
        Assert.Equal(keepDesktop ? 1 : 0, (await client.SyncAsync()).PushedMutations);
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        await store.EnsureNoPendingPersonalCloudIntentsAsync();
        var missing = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => store.ResolvePersonalCloudTaskConflictAsync(Instance, "task_test", keepDesktop));
        Assert.Equal("entity_not_found", missing.Code);
    }

    [Fact]
    public async Task Cloud_conflict_choice_preserves_provider_title_and_pending_title_write()
    {
        var (store, _) = await ConflictStoreAsync();
        var rejected = await PatchAsync(store, "task_test", "title", "Synthetic desktop title");
        await store.ParkPersonalCloudTaskConflictAsync(rejected);
        var task = (await store.GetTaskAsync("task_test"))!;
        await store.UpsertTaskAsync(task with
        {
            Title = "Synthetic provider title", SourceIntegrationId = IntegrationIds.Todoist,
            SourceConnectionId = "todoist_default", SourceExternalId = "synthetic_external",
            SourceProviderTaskId = "synthetic_provider_task", SourceTitle = "Synthetic old title",
        });
        var update = new PendingTaskTitleUpdate
        {
            Id = "pending_conflict_title", TaskId = task.Id, Provider = IntegrationIds.Todoist,
            ProviderTaskId = "synthetic_provider_task", Title = "Synthetic provider title",
        };
        await store.QueueTaskTitleUpdateAsync(update);

        await store.ResolvePersonalCloudTaskConflictAsync(Instance, task.Id, keepDesktop: false);

        Assert.Equal("Synthetic provider title", (await store.GetTaskAsync(task.Id))!.Title);
        Assert.Equal(update.Id, Assert.Single(await store.GetPendingTaskTitleUpdatesAsync(IntegrationIds.Todoist)).Id);
    }

    [Fact]
    public async Task Cloud_choice_accepts_provider_title_when_local_task_adopts_new_provider_link()
    {
        var (store, handler) = await ConflictStoreAsync();
        await store.UpdateTaskTitleWithPersonalCloudIntentAsync("task_test", "Synthetic desktop title", 1, Instance, Device);
        Assert.Null((await store.GetTaskAsync("task_test"))!.SourceIntegrationId);
        const string cloudTitle = "Synthetic Todoist title";
        var source = PersonalCloudK0Mapper.CreateSafeSourceDescriptor(new TaskItem
        {
            Id = "task_test", Title = cloudTitle, SourceIntegrationId = IntegrationIds.Todoist,
            SourceConnectionId = "todoist_default", SourceExternalId = "synthetic_external",
            SourceProviderTaskId = "synthetic_provider_task",
        })!;
        var cloudTask = JsonSerializer.SerializeToNode(CloudTask(title: cloudTitle))!.AsObject();
        cloudTask["source"] = JsonNode.Parse(PersonalCloudK0Codec.Serialize(source));
        handler.ConflictEntity = "task_test";
        handler.CurrentCheckpoint = 2;
        handler.ChangePageJson = PersonalCloudWorkspaceTests.Page(2, tasks: [cloudTask]);
        var client = await CreateClientAsync(store, handler);

        Assert.Equal(1, (await client.SyncAsync()).TaskConflictCount);
        await store.ResolvePersonalCloudTaskConflictAsync(Instance, "task_test", keepDesktop: false);

        var resolved = (await store.GetTaskAsync("task_test"))!;
        Assert.Equal(cloudTitle, resolved.Title);
        Assert.Equal(IntegrationIds.Todoist, resolved.SourceIntegrationId);
        Assert.Empty(await store.GetPendingTaskTitleUpdatesAsync(IntegrationIds.Todoist));
        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
    }

    [Fact]
    public async Task Unknown_base_is_conservative_and_later_desktop_patch_is_preserved()
    {
        var (store, _) = await ConflictStoreAsync();
        var rejected = await PatchAsync(store, "task_test", "title", "Desktop title");
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, PersonalCloudWorkspaceTests.Page(2, tasks: [CloudTask(title: "Example", notes: "Cloud notes")]));
        Assert.True(await store.ParkPersonalCloudTaskConflictAsync(rejected));
        Assert.Equal(0, await store.AutoResolvePersonalCloudTaskConflictsAsync(Instance));
        await PatchAsync(store, "task_test", "title", "Newest desktop title");
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        Assert.Equal("Newest desktop title", Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance)).Title);
        await store.ResolvePersonalCloudTaskConflictAsync(Instance, "task_test", true);
        Assert.Equal("Newest desktop title", (await store.GetTaskAsync("task_test"))!.Title);
    }

    [Fact]
    public async Task Parked_tree_intent_retains_indirect_overlays_and_cloud_choice_restores_affected_children()
    {
        var (store, _) = await ConflictStoreAsync();
        var child = JsonSerializer.SerializeToNode(PersonalCloudWorkspaceTests.TaskRecord("task_child"))!;
        child["parentId"] = "task_test";
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, PersonalCloudWorkspaceTests.Page(2, tasks: [child]));
        var rejected = await PatchAsync(store, "task_test", "title", "Desktop title");
        await store.MoveTaskTreeToSpaceWithPersonalCloudIntentAsync("task_test", "space_destination", "Destination", new Dictionary<string, long> { ["task_test"] = 2, ["task_child"] = 1 }, Instance, Device);
        await store.ParkPersonalCloudTaskConflictAsync(rejected);
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, PersonalCloudWorkspaceTests.Page(3, tasks: [CloudTask(), child]));
        Assert.Equal("space_destination", (await store.GetTaskAsync("task_child"))!.SpaceId);
        Assert.Equal(0, await store.AutoResolvePersonalCloudTaskConflictsAsync(Instance));
        await store.ResolvePersonalCloudTaskConflictAsync(Instance, "task_test", false);
        Assert.Equal("space_test", (await store.GetTaskAsync("task_test"))!.SpaceId);
        Assert.Equal("space_test", (await store.GetTaskAsync("task_child"))!.SpaceId);
        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
    }

    [Fact]
    public async Task Parking_failure_rolls_back_the_entire_queue_and_empty_resolution_is_a_noop()
    {
        var (store, _) = await ConflictStoreAsync();
        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.Equal(0, await store.AutoResolvePersonalCloudTaskConflictsAsync(Instance));
        var rejected = await PatchAsync(store, "task_test", "title", "Desktop title");
        await PatchAsync(store, "task_second", "notes", "Other");
        var original = await store.GetPendingPersonalCloudOutboxAsync(Instance, Device);
        await using var connection = new SqliteConnection($"Data Source={store.DatabasePath}"); await connection.OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = "CREATE TRIGGER fail_conflict BEFORE INSERT ON personal_cloud_task_conflicts BEGIN SELECT RAISE(ABORT,'injected'); END";
        await command.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<SqliteException>(() => store.ParkPersonalCloudTaskConflictAsync(rejected));
        Assert.Equal(original, await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
    }
}
