using System.Text.Json;
using System.Text.Json.Nodes;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Core.Sync;

namespace Openza.Tasks.Tests;

public sealed class PersonalCloudSourceLinkedOpenzaTaskTests : IDisposable
{
    [Fact]
    public async Task Adopted_task_title_refreshes_from_provider_rename()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var source = new ProviderSourceItem
        {
            Id = "source_title_refresh",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "synthetic_title_refresh_external",
            ProviderTaskId = "synthetic_title_refresh_provider_task",
            Title = "Synthetic old provider title",
        };
        await store.UpsertProviderSourceItemAsync(source);
        var adopted = (await store.AdoptProviderSourceItemAsync(source.Id))!;

        await store.UpsertProviderSourceItemAsync(source with
        {
            Title = "Synthetic renamed provider title",
            LastSeenAt = DateTimeOffset.UtcNow.AddMinutes(1),
        });

        Assert.Equal("Synthetic renamed provider title", (await store.GetTaskAsync(adopted.Id))!.Title);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Conflict_cloud_choice_discards_provider_date_write_while_keep_retains_it(bool keepDesktop)
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_conflicted_date", IntegrationId = IntegrationIds.Todoist, ProviderConnectionId = "todoist_default",
            ExternalId = "conflicted_external", ProviderTaskId = "conflicted_provider_task", Title = "Provider title",
        });
        var task = (await store.AdoptProviderSourceItemAsync("source_conflicted_date"))!;
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(InstanceId, true, true);
        var cloud = JsonSerializer.SerializeToNode(PersonalCloudWorkspaceTests.TaskRecord(task.Id, projectId: null))!;
        cloud["spaceId"] = task.SpaceId;
        cloud["source"] = JsonNode.Parse(PersonalCloudK0Codec.Serialize(PersonalCloudK0Mapper.CreateSafeSourceDescriptor(task)));
        cloud["sourceOwnerDeviceId"] = DeviceId;
        await store.ApplyPersonalCloudChangePageAsync(InstanceId, DeviceId, PersonalCloudWorkspaceTests.Page(1,
            spaces: [PersonalCloudWorkspaceTests.Space(task.SpaceId)], tasks: [cloud]));
        var rejected = await store.UpdateTaskPlannedOnWithPersonalCloudIntentAsync(task.Id, new DateOnly(2026, 9, 20), 1, InstanceId, DeviceId);
        Assert.Equal(task.Id, Assert.Single(await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.Todoist)).TaskId);
        await store.ParkPersonalCloudTaskConflictAsync(rejected);
        await store.QueueTaskDateUpdateAsync(new PendingTaskDateUpdate
        {
            Id = "date_unrelated", TaskId = "task_unrelated", Provider = IntegrationIds.Todoist,
            ProviderTaskId = "unrelated_provider_task", PlannedOn = new DateOnly(2026, 9, 22),
        });
        cloud["entityVersion"] = 2; cloud["plannedOn"] = "2026-09-21"; cloud["plannedAt"] = null;
        await store.ApplyPersonalCloudChangePageAsync(InstanceId, DeviceId, PersonalCloudWorkspaceTests.Page(2, tasks: [cloud]));
        var card = Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(InstanceId));
        await store.ResolvePersonalCloudTaskConflictAsync(InstanceId, card.TaskId, keepDesktop, expectedRevision: card.RevisionToken);
        Assert.Equal(new DateOnly(2026, 9, keepDesktop ? 20 : 21), (await store.GetTaskAsync(task.Id))!.PlannedOn);
        var provider = new RecordingTodoistProvider();
        Assert.Equal(keepDesktop ? 2 : 1, await new TaskSyncEngine(store).SyncPendingTaskDateUpdatesAsync(provider));
        Assert.Equal(keepDesktop ? 1 : 0, provider.DateUpdates.Count(update => update.TaskId == task.Id));
        Assert.Contains(provider.DateUpdates, update => update.TaskId == "task_unrelated");
        Assert.Empty(await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.Todoist));
    }

    [Fact]
    public async Task Failed_date_write_preserves_local_planned_date_during_provider_refresh()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var source = new ProviderSourceItem
        {
            Id = "source_failed_date_guard",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "synthetic_failed_date_source",
            ProviderTaskId = "synthetic_failed_date_provider_task",
            Title = "Synthetic provider task",
            PlannedOn = new DateOnly(2026, 9, 8),
        };
        await store.UpsertProviderSourceItemAsync(source);
        var adopted = (await store.AdoptProviderSourceItemAsync(source.Id))!;
        var localDate = new DateOnly(2026, 9, 12);
        var failedUpdate = new PendingTaskDateUpdate
        {
            Id = "date_failed_pull_guard",
            TaskId = adopted.Id,
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = source.ProviderTaskId,
            PlannedOn = localDate,
        };
        await store.UpsertTaskAsync(adopted with { PlannedOn = localDate });
        await store.QueueTaskDateUpdateAsync(failedUpdate);
        Assert.True(await store.TryUpdatePendingTaskDateUpdateRetryCountAsync(failedUpdate, TaskSyncEngine.MaxProviderWriteAttempts));
        Assert.True(await store.MovePendingTaskDateUpdateToFailedAsync(
            failedUpdate with { RetryCount = TaskSyncEngine.MaxProviderWriteAttempts },
            "Synthetic exhausted date update.", DateTimeOffset.UtcNow));

        await store.UpsertProviderSourceItemAsync(source with
        {
            PlannedOn = new DateOnly(2026, 9, 20),
            LastSeenAt = DateTimeOffset.UtcNow.AddMinutes(1),
        });

        Assert.Equal(localDate, (await store.GetTaskAsync(adopted.Id))!.PlannedOn);
        Assert.Equal(ProviderWriteTypes.DateUpdate,
            Assert.Single(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist)).Type);
    }

    [Fact]
    public async Task Discarded_failed_date_converges_when_provider_remains_undated()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var source = new ProviderSourceItem
        {
            Id = "source_discarded_failed_date",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "synthetic_discarded_date_external",
            ProviderTaskId = "synthetic_discarded_date_provider_task",
            Title = "Synthetic discarded date task",
            PlannedOn = new DateOnly(2026, 9, 8),
        };
        await store.UpsertProviderSourceItemAsync(source);
        var adopted = (await store.AdoptProviderSourceItemAsync(source.Id))!;
        var localDate = new DateOnly(2026, 9, 12);
        var failedUpdate = new PendingTaskDateUpdate
        {
            Id = "discarded_failed_date_intent",
            TaskId = adopted.Id,
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = source.ProviderTaskId,
            PlannedOn = localDate,
        };
        await store.UpsertTaskAsync(adopted with { PlannedOn = localDate });
        await store.QueueTaskDateUpdateAsync(failedUpdate);
        Assert.True(await store.TryUpdatePendingTaskDateUpdateRetryCountAsync(failedUpdate, TaskSyncEngine.MaxProviderWriteAttempts));
        Assert.True(await store.MovePendingTaskDateUpdateToFailedAsync(
            failedUpdate with { RetryCount = TaskSyncEngine.MaxProviderWriteAttempts }, "Synthetic failure.", DateTimeOffset.UtcNow));

        var firstUndatedObservation = DateTimeOffset.UtcNow.AddMinutes(1);
        await store.UpsertProviderSourceItemAsync(source with { PlannedOn = null, LastSeenAt = firstUndatedObservation });
        Assert.Equal(localDate, (await store.GetTaskAsync(adopted.Id))!.PlannedOn);
        var failed = Assert.Single(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
        Assert.True(await store.DiscardFailedProviderWriteAsync(failed.Id));

        await store.UpsertProviderSourceItemAsync(source with
        {
            PlannedOn = null,
            LastSeenAt = firstUndatedObservation.AddMinutes(1),
        });

        Assert.Null((await store.GetTaskAsync(adopted.Id))!.PlannedOn);
    }

    [Fact]
    public async Task Newer_successful_date_write_clears_older_failed_pull_guard()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var source = new ProviderSourceItem
        {
            Id = "source_superseded_failed_date",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "synthetic_superseded_date_external",
            ProviderTaskId = "synthetic_superseded_date_provider_task",
            Title = "Synthetic date task",
            PlannedOn = new DateOnly(2026, 9, 8),
        };
        await store.UpsertProviderSourceItemAsync(source);
        var adopted = (await store.AdoptProviderSourceItemAsync(source.Id))!;
        var olderDate = new PendingTaskDateUpdate
        {
            Id = "older_failed_date_intent",
            TaskId = adopted.Id,
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = source.ProviderTaskId,
            PlannedOn = new DateOnly(2026, 9, 12),
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
            RetryCount = TaskSyncEngine.MaxProviderWriteAttempts,
        };
        await store.QueueTaskDateUpdateAsync(olderDate);
        Assert.True(await store.MovePendingTaskDateUpdateToFailedAsync(olderDate, "Synthetic failure.", DateTimeOffset.UtcNow.AddMinutes(-1)));

        var newerDate = olderDate with
        {
            Id = "newer_successful_date_intent",
            PlannedOn = new DateOnly(2026, 9, 22),
            CreatedAt = DateTimeOffset.UtcNow,
            RetryCount = 0,
        };
        await store.UpsertTaskAsync(adopted with { PlannedOn = newerDate.PlannedOn });
        await store.QueueTaskDateUpdateAsync(newerDate);
        Assert.Equal(1, await new TaskSyncEngine(store).SyncPendingTaskDateUpdatesAsync(new RecordingTodoistProvider()));

        Assert.Empty(await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.Todoist));
        Assert.Empty(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
        await store.UpsertProviderSourceItemAsync(source with
        {
            PlannedOn = new DateOnly(2026, 9, 25),
            LastSeenAt = DateTimeOffset.UtcNow.AddMinutes(1),
        });
        Assert.Equal(new DateOnly(2026, 9, 25), (await store.GetTaskAsync(adopted.Id))!.PlannedOn);
    }

    [Fact]
    public async Task Newer_successful_completion_clears_older_failed_pull_guard()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var source = new ProviderSourceItem
        {
            Id = "source_superseded_failed_completion",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "synthetic_superseded_completion_external",
            ProviderTaskId = "synthetic_superseded_completion_provider_task",
            Title = "Synthetic completion task",
            CompletionState = TaskCompletionState.Open,
        };
        await store.UpsertProviderSourceItemAsync(source);
        var adopted = (await store.AdoptProviderSourceItemAsync(source.Id))!;
        var now = DateTimeOffset.UtcNow;
        var olderCompletion = new PendingCompletion
        {
            Id = "older_failed_completion_intent",
            TaskId = adopted.Id,
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = source.ProviderTaskId,
            Completed = true,
            CompletedAt = now.AddMinutes(-2),
            CreatedAt = now.AddMinutes(-2),
            RetryCount = TaskSyncEngine.MaxProviderWriteAttempts,
        };
        await store.UpsertTaskAsync(adopted with { CompletionState = TaskCompletionState.Completed, CompletedAt = olderCompletion.CompletedAt });
        await store.QueueCompletionAsync(olderCompletion);
        Assert.True(await store.MovePendingCompletionToFailedAsync(olderCompletion, "Synthetic failure.", now.AddMinutes(-1)));

        var newerCompletion = olderCompletion with
        {
            Id = "newer_successful_completion_intent",
            CompletedAt = now,
            CreatedAt = now,
            RetryCount = 0,
        };
        await store.QueueCompletionAsync(newerCompletion);
        Assert.Equal(1, await new TaskSyncEngine(store).SyncPendingCompletionsAsync(new RecordingTodoistProvider()));

        Assert.Empty(await store.GetPendingCompletionsAsync(IntegrationIds.Todoist));
        Assert.Empty(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
        await store.UpsertProviderSourceItemAsync(source with
        {
            CompletionState = TaskCompletionState.Open,
            LastSeenAt = DateTimeOffset.UtcNow.AddDays(1),
        });
        Assert.Equal(TaskCompletionState.Open, (await store.GetTaskAsync(adopted.Id))!.CompletionState);
    }

    private const string InstanceId = "instance_source_linked_000000000000001";
    private const string DeviceId = "device_source_linked_000000000000001";
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "openza-personal-cloud-source-linked-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Adopted_cloud_row_uses_claimed_completion_delivery_and_preserves_date_write_back()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_todoist_cloud_1",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "todoist_private_external_id",
            ProviderTaskId = "todoist_private_command_id",
            Title = "Provider-owned title",
            Description = "Safe source description",
            SourceProjectName = "Provider Inbox",
            SnapshotJson = "{\"accessToken\":\"never-upload-this\"}",
            CompletionState = TaskCompletionState.Open,
        });

        var adopted = await store.AdoptProviderSourceItemAsync("source_todoist_cloud_1");
        Assert.NotNull(adopted);
        Assert.Equal(IntegrationIds.Local, adopted.IntegrationId);
        Assert.True(adopted.HasProviderSource);

        var create = await store.EnqueueExistingTaskForPersonalCloudAsync(
            adopted.Id, InstanceId, DeviceId);
        var mutation = PersonalCloudK0Codec.ParseTaskCreateMutation(create.CanonicalJson, InstanceId);
        Assert.Equal(adopted.Id, mutation.Payload.Task.Id);
        Assert.Equal(IntegrationIds.Todoist, mutation.Payload.Source?.IntegrationKind);
        Assert.Equal(64, mutation.Payload.Source?.ExternalIdHash.Length);
        Assert.DoesNotContain("todoist_default", create.CanonicalJson, StringComparison.Ordinal);
        Assert.DoesNotContain("todoist_private_external_id", create.CanonicalJson, StringComparison.Ordinal);
        Assert.DoesNotContain("todoist_private_command_id", create.CanonicalJson, StringComparison.Ordinal);
        Assert.DoesNotContain("never-upload-this", create.CanonicalJson, StringComparison.Ordinal);

        var titleError = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() =>
            store.UpdateTaskTitleWithPersonalCloudIntentAsync(
                adopted.Id, "Cloud title", 1, InstanceId, DeviceId));
        Assert.Equal("provider_restricted", titleError.Code);
        Assert.Contains("Todoist owns this task's title", titleError.Message);
        Assert.Contains("rename it in Todoist", titleError.Message);
        Assert.Contains("put the note in Openza's notes", titleError.Message);

        await store.UpdateTaskWorkflowStatusWithPersonalCloudIntentAsync(
            adopted.Id, TaskWorkflowStatus.Next, 1, InstanceId, DeviceId);
        await store.UpdateTaskPriorityWithPersonalCloudIntentAsync(
            adopted.Id, 1, 2, InstanceId, DeviceId);
        await store.UpdateTaskPlannedOnWithPersonalCloudIntentAsync(
            adopted.Id, new DateOnly(2026, 9, 20), 3, InstanceId, DeviceId);

        var pendingDate = Assert.Single(await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.Todoist));
        Assert.Equal("todoist_private_command_id", pendingDate.ProviderTaskId);
        Assert.Equal(new DateOnly(2026, 9, 20), pendingDate.PlannedOn);

        await store.CompleteTaskWithPersonalCloudIntentAsync(
            adopted.Id, DateTimeOffset.Parse("2026-09-13T12:00:00Z"), 4, InstanceId, DeviceId);
        await store.ReopenTaskWithPersonalCloudIntentAsync(
            adopted.Id, DateTimeOffset.Parse("2026-09-13T12:01:00Z"), 5, InstanceId, DeviceId);

        var pendingCompletions = await store.GetPendingCompletionsAsync(IntegrationIds.Todoist);
        Assert.Empty(pendingCompletions);
        Assert.Equal(6, (await store.GetPendingPersonalCloudOutboxAsync(InstanceId, DeviceId)).Count);

        var provider = new RecordingTodoistProvider();
        var engine = new TaskSyncEngine(store);
        Assert.Equal(1, await engine.SyncPendingTaskDateUpdatesAsync(provider));
        Assert.Equal(0, await engine.SyncPendingCompletionsAsync(provider));
        Assert.Equal(new DateOnly(2026, 9, 20), Assert.Single(provider.DateUpdates).PlannedOn);
        Assert.Empty(provider.Completions);
        Assert.Empty(await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.Todoist));
        Assert.Empty(await store.GetPendingCompletionsAsync(IntegrationIds.Todoist));
    }

    [Fact]
    public async Task Duplicate_adopted_task_create_is_rejected_without_advancing_the_device_sequence()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_todoist_cloud_2",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "todoist_private_external_id_2",
            ProviderTaskId = "todoist_private_command_id_2",
            Title = "Second provider task",
        });
        var adopted = await store.AdoptProviderSourceItemAsync("source_todoist_cloud_2");
        Assert.NotNull(adopted);

        await store.EnqueueExistingTaskForPersonalCloudAsync(adopted.Id, InstanceId, DeviceId);
        var error = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() =>
            store.EnqueueExistingTaskForPersonalCloudAsync(adopted.Id, InstanceId, DeviceId));

        Assert.Equal("entity_exists", error.Code);
        var onlyEntry = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(InstanceId, DeviceId));
        Assert.Equal(1, onlyEntry.DeviceSequence);
    }

    [Fact]
    public async Task Replica_applies_source_refresh_and_command_result_without_inventing_writable_provider_identity()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        const string taskId = "local_source_replica_000000000000000001";
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = taskId,
            IntegrationId = IntegrationIds.Local,
            Title = "Source-linked replica",
            SourceIntegrationId = IntegrationIds.Todoist,
            SourceDescription = "Old safe description",
            CreatedAt = DateTimeOffset.Parse("2026-09-13T09:00:00Z"),
        });
        var descriptor = new K0SafeSourceDescriptor
        {
            IntegrationKind = IntegrationIds.Todoist,
            ExternalIdHash = new string('a', 64),
            SourceUrl = "https://todoist.com/app/task/opaque",
            Title = "Refreshed source title",
            Description = "Refreshed safe description",
            ProjectName = "Operations",
            Priority = 2,
            PlannedOn = null,
            PlannedAt = null,
            DeadlineOn = null,
            DeadlineAt = null,
            RecurrenceRule = null,
            RefreshedAt = "2026-09-13T09:05:00.000Z",
        };
        var page = PersonalCloudK0Codec.Serialize(new
        {
            protocolVersion = 1,
            product = "tasks",
            changes = new object[]
            {
                new
                {
                    protocolVersion = 1, product = "tasks", changeSeq = 1,
                    mutationId = "mutation_source_refresh_1", operation = "task.updatedOpenzaFields",
                    entityKind = "task", entityId = taskId, entityVersion = 1,
                    payload = new { task = new { id = taskId, source = descriptor } },
                    serverAcceptedAt = "2026-09-13T09:05:01.000Z",
                },
                new
                {
                    protocolVersion = 1, product = "tasks", changeSeq = 2,
                    mutationId = "mutation_external_confirm_1", operation = "task.updatedOpenzaFields",
                    entityKind = "task", entityId = taskId, entityVersion = 1,
                    payload = new { task = new { id = taskId, externalCommand = new
                    {
                        command = "complete", state = "confirmed", errorCode = (string?)null,
                    } } },
                    serverAcceptedAt = "2026-09-13T09:05:02.000Z",
                },
            },
            nextCheckpoint = 2,
        });

        Assert.Equal(2, await store.ApplyPersonalCloudChangePageAsync(InstanceId, DeviceId, page));
        var task = await store.GetTaskAsync(taskId);
        Assert.Equal("Refreshed safe description", task?.SourceDescription);
        Assert.Contains("Refreshed source title", task?.SourceMetadataJson, StringComparison.Ordinal);
        Assert.Null(task?.SourceExternalId);
        Assert.Null(task?.SourceProviderTaskId);
        Assert.Empty(await store.GetPendingCompletionsAsync(IntegrationIds.Todoist));
    }

    private SqliteTaskStore CreateStore()
    {
        Directory.CreateDirectory(_directory);
        return new SqliteTaskStore(Path.Combine(_directory, $"{Guid.NewGuid():N}.db"));
    }

    private sealed class RecordingTodoistProvider : ITaskDateUpdateProvider
    {
        public string IntegrationId => IntegrationIds.Todoist;
        public List<PendingTaskDateUpdate> DateUpdates { get; } = [];
        public List<PendingCompletion> Completions { get; } = [];

        public Task<ProviderSnapshot> FetchSnapshotAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ProviderSnapshot([], [], []));

        public Task CompleteTaskAsync(PendingCompletion completion, CancellationToken cancellationToken = default)
        {
            Completions.Add(completion);
            return Task.CompletedTask;
        }

        public Task UpdateTaskDateAsync(PendingTaskDateUpdate update, CancellationToken cancellationToken = default)
        {
            DateUpdates.Add(update);
            return Task.CompletedTask;
        }
    }

    public void Dispose() => TestDirectory.Delete(_directory);
}
