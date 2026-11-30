using System.Net;
using Openza.Tasks.Application.Sync;
using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.Sync;

namespace Openza.Tasks.Tests;

public sealed class ProviderSyncApplicationServiceTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "openza-provider-sync-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Preflight_is_read_only_and_reports_connection_and_pending_counts()
    {
        var store = await CreateReadyStoreAsync();
        await QueuePendingWritesAsync(store);
        var credentials = new InMemoryCredentialStore();
        await credentials.SaveAsync(ProviderCredentialKeys.TodoistToken, "test-token");
        var providerCreated = false;
        var service = new ProviderSyncApplicationService(store, credentials, (_, _) =>
        {
            providerCreated = true;
            return new FakeProvider();
        });

        var preflight = await service.GetPreflightAsync("todoist", "push", "pending");

        Assert.True(preflight.Ready);
        Assert.Equal(1, preflight.Pending.Completions);
        Assert.Equal(1, preflight.Pending.Reopens);
        Assert.Equal(1, preflight.Pending.DateUpdates);
        Assert.Equal(3, preflight.Pending.Total);
        Assert.False(providerCreated);
    }

    [Fact]
    public async Task Push_sends_dates_before_completions_and_clears_only_successful_rows()
    {
        var store = await CreateReadyStoreAsync();
        await QueuePendingWritesAsync(store);
        var credentials = new InMemoryCredentialStore();
        await credentials.SaveAsync(ProviderCredentialKeys.TodoistToken, "test-token");
        var provider = new FakeProvider();
        var service = new ProviderSyncApplicationService(store, credentials, (_, _) => provider);

        var result = await service.PushPendingAsync("todoist", "push", "pending");

        Assert.True(result.Success);
        Assert.Equal(["date", "completion", "reopen"], provider.Calls);
        Assert.Equal(3, result.Applied.Total);
        Assert.Equal(0, result.Remaining.Total);
    }

    [Theory]
    [InlineData("push")]
    [InlineData("both")]
    public async Task Sync_succeeds_when_new_rows_are_queued_during_provider_write(string direction)
    {
        var store = await CreateReadyStoreAsync();
        await QueuePendingWritesAsync(store);
        var credentials = new InMemoryCredentialStore();
        await credentials.SaveAsync(ProviderCredentialKeys.TodoistToken, "test-token");
        var provider = new FakeProvider
        {
            AllowSnapshot = direction == "both",
            DateUpdateCallback = (update, cancellationToken) => store.QueueTaskDateUpdateAsync(new PendingTaskDateUpdate
            {
                Id = "date_queued_during_push",
                TaskId = "task_queued_during_push",
                Provider = IntegrationIds.Todoist,
                ProviderTaskId = "remote_queued_during_push",
                PlannedOn = new DateOnly(2026, 8, 19),
            }, cancellationToken),
        };
        var service = new ProviderSyncApplicationService(store, credentials, (_, _) => provider);

        var result = direction == "push"
            ? await service.PushPendingAsync("todoist", direction, "pending")
            : await service.SyncBothAsync("todoist", direction, "all");

        Assert.True(result.Success);
        Assert.Equal(1, result.Remaining.DateUpdates);
        Assert.Equal(0, Assert.Single(await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.Todoist)).RetryCount);
    }

    [Theory]
    [InlineData("push")]
    [InlineData("both")]
    public async Task Sync_succeeds_when_personal_cloud_manages_a_queued_completion(string direction)
    {
        var store = await CreateReadyStoreAsync();
        const string instance = "instance_managed_completion_push";
        const string device = "device_managed_completion_push";
        const string taskId = "task_managed_completion_push";
        await store.CreateTaskWithPersonalCloudIntentAsync(new TaskItem { Id = taskId, Title = "Synthetic managed completion" }, instance, device);
        await store.CompleteTaskWithPersonalCloudIntentAsync(taskId, DateTimeOffset.UtcNow, 1, instance, device);
        await store.QueueCompletionAsync(new PendingCompletion
        {
            Id = "completion_managed_by_personal_cloud",
            TaskId = taskId,
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "synthetic_managed_provider_task",
            Completed = true,
        });
        var credentials = new InMemoryCredentialStore();
        await credentials.SaveAsync(ProviderCredentialKeys.TodoistToken, "test-token");
        var provider = new FakeProvider { AllowSnapshot = direction == "both" };
        var service = new ProviderSyncApplicationService(store, credentials, (_, _) => provider);

        var result = direction == "push"
            ? await service.PushPendingAsync("todoist", direction, "pending")
            : await service.SyncBothAsync("todoist", direction, "all");

        Assert.True(result.Success);
        Assert.Equal(0, result.Applied.Total);
        Assert.Equal(1, result.Remaining.Completions);
        Assert.Empty(provider.Calls);
    }

    [Fact]
    public async Task Full_sync_fetches_snapshot_and_applies_saved_todoist_routing()
    {
        var store = await CreateReadyStoreAsync();
        await store.UpsertSpaceAsync(new SpaceItem { Id = "space_work", Name = "Work" });
        await store.UpsertSyncRouteAsync(new SyncRouteInfo
        {
            Id = "route_todoist_work",
            Name = "Todoist Work",
            SourceConnectionId = "todoist_default",
            IsEnabled = true,
            SettingsJson = """
                { "labelRoutes": [{ "labels": ["work"], "spaceId": "space_work" }] }
                """,
        });
        var credentials = new InMemoryCredentialStore();
        await credentials.SaveAsync(ProviderCredentialKeys.TodoistToken, "synthetic-token");
        var provider = new FullSyncProvider();
        var service = new ProviderSyncApplicationService(store, credentials, (_, _) => provider);

        var result = await service.SyncBothAsync("todoist", "both", "all");

        Assert.True(result.Success);
        Assert.NotNull(result.FullSync);
        Assert.True(result.FullSync.Success);
        Assert.Equal(1, provider.FetchCount);
        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, spaceId: "space_work"));
        Assert.Equal("space_work", source.SuggestedSpaceId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Empty_push_succeeds_without_credentials_or_provider_calls(bool ready)
    {
        var store = ready ? await CreateReadyStoreAsync() : await CreateStoreAsync();
        var providerCreated = false;
        var service = new ProviderSyncApplicationService(store, new InMemoryCredentialStore(), (_, _) =>
        {
            providerCreated = true;
            return new FakeProvider();
        });

        var result = await service.PushPendingAsync("todoist", "push", "pending");

        Assert.True(result.Success);
        Assert.Equal(0, result.Planned.Total);
        Assert.Equal(0, result.Applied.Total);
        Assert.Equal(0, result.Remaining.Total);
        Assert.False(providerCreated);
    }

    [Theory]
    [InlineData("date", 2, 1, 0, 0)]
    [InlineData("completion", 2, 0, 1, 0)]
    [InlineData("reopen", 2, 0, 0, 1)]
    public async Task Push_failure_keeps_failed_row_for_retry_and_continues_queue(
        string failOn,
        int applied,
        int remainingDates,
        int remainingCompletions,
        int remainingReopens)
    {
        var store = await CreateReadyStoreAsync();
        await QueuePendingWritesAsync(store);
        var credentials = new InMemoryCredentialStore();
        await credentials.SaveAsync(ProviderCredentialKeys.TodoistToken, "test-token");
        var provider = new FakeProvider { FailOn = failOn };
        var service = new ProviderSyncApplicationService(store, credentials, (_, _) => provider);

        var result = await service.PushPendingAsync("todoist", "push", "pending");

        Assert.False(result.Success);
        Assert.Equal(["date", "completion", "reopen"], provider.Calls);
        Assert.Equal(applied, result.Applied.Total);
        Assert.Equal(remainingDates, result.Remaining.DateUpdates);
        Assert.Equal(remainingCompletions, result.Remaining.Completions);
        Assert.Equal(remainingReopens, result.Remaining.Reopens);
    }

    [Theory]
    [InlineData("push", 404)]
    [InlineData("push", 410)]
    [InlineData("both", 404)]
    [InlineData("both", 410)]
    public async Task Missing_provider_targets_are_not_counted_as_applied_writes(string direction, int statusCode)
    {
        var store = await CreateReadyStoreAsync();
        await QueuePendingWritesAsync(store);
        var credentials = new InMemoryCredentialStore();
        await credentials.SaveAsync(ProviderCredentialKeys.TodoistToken, "test-token");
        var provider = new StatusCodeProvider((HttpStatusCode)statusCode);
        var service = new ProviderSyncApplicationService(store, credentials, (_, _) => provider);

        var result = direction == "push"
            ? await service.PushPendingAsync("todoist", direction, "pending")
            : await service.SyncBothAsync("todoist", direction, "all");

        Assert.True(result.Success);
        Assert.Equal(2, result.Applied.Total);
        Assert.Equal(0, result.Remaining.Total);
    }

    [Theory]
    [InlineData("push")]
    [InlineData("both")]
    public async Task Writes_moved_to_failed_state_are_not_counted_as_applied(string direction)
    {
        var store = await CreateReadyStoreAsync();
        await QueuePendingWritesAsync(store);
        var credentials = new InMemoryCredentialStore();
        await credentials.SaveAsync(ProviderCredentialKeys.TodoistToken, "test-token");
        var provider = new StatusCodeProvider(HttpStatusCode.InternalServerError);
        var service = new ProviderSyncApplicationService(store, credentials, (_, _) => provider);
        ProviderPushResult? result = null;

        for (var attempt = 0; attempt < TaskSyncEngine.MaxProviderWriteAttempts; attempt++)
        {
            result = direction == "push"
                ? await service.PushPendingAsync("todoist", direction, "pending")
                : await service.SyncBothAsync("todoist", direction, "all");
        }

        Assert.NotNull(result);
        Assert.False(result.Success);
        Assert.Equal(0, result.Applied.Total);
        Assert.Equal(0, result.Remaining.Total);
        Assert.Single(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
    }

    [Theory]
    [InlineData("mstodo", "push", "pending")]
    [InlineData("todoist", "pull", "pending")]
    [InlineData("todoist", "push", "all")]
    public async Task Unsupported_contract_values_are_rejected_without_provider_calls(
        string provider,
        string direction,
        string scope)
    {
        var store = await CreateReadyStoreAsync();
        var credentials = new InMemoryCredentialStore();
        var providerCreated = false;
        var service = new ProviderSyncApplicationService(store, credentials, (_, _) =>
        {
            providerCreated = true;
            return new FakeProvider();
        });

        await Assert.ThrowsAsync<ArgumentException>(() => service.GetPreflightAsync(provider, direction, scope));
        Assert.False(providerCreated);
    }

    private async Task<SqliteTaskStore> CreateReadyStoreAsync()
    {
        var store = await CreateStoreAsync();
        await store.SetIntegrationConfiguredAsync(IntegrationIds.Todoist, true);
        await store.SetIntegrationActiveAsync(IntegrationIds.Todoist, true);
        return store;
    }

    private async Task<SqliteTaskStore> CreateStoreAsync()
    {
        Directory.CreateDirectory(_directory);
        var store = new SqliteTaskStore(Path.Combine(_directory, "tasks.db"));
        await store.InitializeAsync();
        return store;
    }

    private static async Task QueuePendingWritesAsync(SqliteTaskStore store)
    {
        var now = DateTimeOffset.UtcNow;
        await store.QueueTaskDateUpdateAsync(new PendingTaskDateUpdate
        {
            Id = "date-1",
            TaskId = "task-date",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote-date",
            PlannedOn = new DateOnly(2026, 8, 16),
            CreatedAt = now.AddMinutes(-3),
        });
        await store.QueueCompletionAsync(new PendingCompletion
        {
            Id = "completion-1",
            TaskId = "task-complete",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote-complete",
            Completed = true,
            CreatedAt = now.AddMinutes(-2),
        });
        await store.QueueCompletionAsync(new PendingCompletion
        {
            Id = "reopen-1",
            TaskId = "task-reopen",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote-reopen",
            Completed = false,
            CreatedAt = now.AddMinutes(-1),
        });
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private sealed class FakeProvider : ITaskDateUpdateProvider
    {
        public string IntegrationId => IntegrationIds.Todoist;
        public List<string> Calls { get; } = [];
        public string? FailOn { get; init; }
        public bool AllowSnapshot { get; init; }
        public Func<PendingTaskDateUpdate, CancellationToken, Task>? DateUpdateCallback { get; init; }

        public Task<ProviderSnapshot> FetchSnapshotAsync(CancellationToken cancellationToken = default) => AllowSnapshot
            ? Task.FromResult(new ProviderSnapshot([], [], []))
            : throw new InvalidOperationException("Push-only sync must not fetch a snapshot.");

        public async Task UpdateTaskDateAsync(PendingTaskDateUpdate update, CancellationToken cancellationToken = default)
        {
            Calls.Add("date");
            if (DateUpdateCallback is not null)
                await DateUpdateCallback(update, cancellationToken);
            if (FailOn == "date")
            {
                throw new HttpRequestException("simulated provider failure");
            }
        }

        public Task CompleteTaskAsync(PendingCompletion completion, CancellationToken cancellationToken = default)
        {
            Calls.Add(completion.Completed ? "completion" : "reopen");
            if (FailOn == (completion.Completed ? "completion" : "reopen"))
            {
                throw new HttpRequestException("simulated provider failure");
            }
            return Task.CompletedTask;
        }
    }

    private sealed class FullSyncProvider : ISyncProvider
    {
        public string IntegrationId => IntegrationIds.Todoist;
        public int FetchCount { get; private set; }

        public Task<ProviderSnapshot> FetchSnapshotAsync(CancellationToken cancellationToken = default)
        {
            FetchCount++;
            var label = new LabelItem { Id = "todoist_label_work", IntegrationId = IntegrationIds.Todoist, Name = "work" };
            var task = new TaskItem
            {
                Id = "remote_work_task",
                ExternalId = "remote_work_task",
                IntegrationId = IntegrationIds.Todoist,
                ProviderConnectionId = "todoist_default",
                Title = "Routed work task",
                Labels = [label],
            };
            return Task.FromResult(new ProviderSnapshot([task], [], [label]));
        }

        public Task CompleteTaskAsync(PendingCompletion completion, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StatusCodeProvider(HttpStatusCode failureStatusCode) : ISyncProvider, ITaskDateUpdateProvider
    {
        public string IntegrationId => IntegrationIds.Todoist;

        public Task<ProviderSnapshot> FetchSnapshotAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ProviderSnapshot([], [], []));

        public Task UpdateTaskDateAsync(PendingTaskDateUpdate update, CancellationToken cancellationToken = default) =>
            Task.FromException(new HttpRequestException("Synthetic provider response.", null, failureStatusCode));

        public Task CompleteTaskAsync(PendingCompletion completion, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
