using System.Net;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.Sync;

namespace Openza.Tasks.Tests;

public sealed class TodoistTitleWriteBackTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "openza-title-write-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Sync_sends_pending_title_and_accepts_provider_renames_after_acknowledgement()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var provider = new TitleProvider { Title = "Synthetic Todoist title" };
        var engine = new TaskSyncEngine(store);
        var task = await CreateAdoptedTaskAsync(store, provider, engine);
        Assert.Equal(task.Id, Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true)).AdoptedTaskId);
        await QueueTitleAsync(store, task, "Synthetic Openza title");

        var result = await engine.SyncAsync(provider);

        Assert.True(result.Success);
        Assert.Equal(1, result.TitleUpdatesSynced);
        Assert.Equal("Synthetic Openza title", Assert.Single(provider.TitleUpdates).Title);
        Assert.Empty(await store.GetPendingTaskTitleUpdatesAsync(IntegrationIds.Todoist));
        Assert.Equal("Synthetic Openza title", (await store.GetTaskAsync(task.Id))!.Title);

        provider.Title = "Synthetic provider rename";
        Assert.True((await engine.SyncAsync(provider)).Success);
        Assert.Equal("Synthetic provider rename", (await store.GetTaskAsync(task.Id))!.Title);
    }

    [Fact]
    public async Task Pending_and_retry_exhausted_title_updates_protect_local_title_until_discard()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var provider = new TitleProvider { Title = "Synthetic Todoist title" };
        var engine = new TaskSyncEngine(store);
        var task = await CreateAdoptedTaskAsync(store, provider, engine);
        Assert.Equal(task.Id, Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true)).AdoptedTaskId);
        await QueueTitleAsync(store, task, "Synthetic Openza title");
        Assert.Equal("Synthetic Openza title", Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true)).Title);
        provider.TitleUpdateFailure = _ => new HttpRequestException("Synthetic provider failure.", null, HttpStatusCode.InternalServerError);

        var first = await engine.SyncAsync(provider);
        Assert.False(first.Success);
        Assert.Equal("Synthetic Openza title", (await store.GetTaskAsync(task.Id))!.Title);
        Assert.Equal("Synthetic Openza title", Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true)).Title);
        Assert.Single(await store.GetPendingTaskTitleUpdatesAsync(IntegrationIds.Todoist));

        for (var attempt = 1; attempt < TaskSyncEngine.MaxProviderWriteAttempts; attempt++)
            await engine.SyncAsync(provider);

        Assert.Empty(await store.GetPendingTaskTitleUpdatesAsync(IntegrationIds.Todoist));
        var failed = Assert.Single(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
        Assert.Equal(ProviderWriteTypes.TitleUpdate, failed.Type);
        Assert.Equal(TaskSyncEngine.MaxProviderWriteAttempts, failed.RetryCount);
        Assert.Equal("Synthetic Openza title", (await store.GetTaskAsync(task.Id))!.Title);
        Assert.Equal("Synthetic Openza title", Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true)).Title);

        Assert.True(await store.DiscardFailedProviderWriteAsync(failed.Id));
        Assert.Empty(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
        Assert.True((await engine.SyncAsync(provider)).Success);
        Assert.Equal("Synthetic Todoist title", (await store.GetTaskAsync(task.Id))!.Title);
        Assert.Equal("Synthetic Todoist title", Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true)).Title);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Non_auth_title_failure_clears_stale_authorization_diagnostic(HttpStatusCode authorizationStatus)
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var provider = new TitleProvider();
        var engine = new TaskSyncEngine(store);
        var task = await CreateAdoptedTaskAsync(store, provider, engine);
        await QueueTitleAsync(store, task, "Synthetic title retry");
        provider.TitleUpdateFailure = _ => new HttpRequestException("Synthetic authorization response.", null, authorizationStatus);

        await engine.SyncPendingProviderWritesWithOutcomeAsync(provider);
        var authorization = Assert.Single(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
        Assert.Contains(authorizationStatus == HttpStatusCode.Unauthorized ? "HTTP 401" : "HTTP 403", authorization.ErrorMessage, StringComparison.Ordinal);

        provider.TitleUpdateFailure = _ => new HttpRequestException("Synthetic server error.", null, HttpStatusCode.InternalServerError);
        await engine.SyncPendingProviderWritesWithOutcomeAsync(provider);

        Assert.Empty(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
        Assert.Equal(1, Assert.Single(await store.GetPendingTaskTitleUpdatesAsync(IntegrationIds.Todoist)).RetryCount);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "HTTP 401")]
    [InlineData(HttpStatusCode.Forbidden, "HTTP 403")]
    public async Task Authorization_failures_are_visible_and_remain_queued(HttpStatusCode statusCode, string expectedMessage)
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.QueueTaskTitleUpdateAsync(new PendingTaskTitleUpdate
        {
            Id = "synthetic_title_auth",
            TaskId = "synthetic_local_task",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "synthetic_remote_task",
            Title = "Synthetic Openza title",
        });
        var provider = new TitleProvider
        {
            TitleUpdateFailure = _ => new HttpRequestException("Synthetic authorization failure.", null, statusCode),
        };

        await new TaskSyncEngine(store).SyncPendingTaskTitleUpdatesAsync(provider);

        Assert.Single(await store.GetPendingTaskTitleUpdatesAsync(IntegrationIds.Todoist));
        var failed = Assert.Single(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
        Assert.Equal(ProviderWriteTypes.TitleUpdate, failed.Type);
        Assert.Contains(expectedMessage, failed.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(0, failed.RetryCount);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Gone)]
    public async Task Missing_remote_task_drops_pending_title_update(HttpStatusCode statusCode)
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.QueueTaskTitleUpdateAsync(new PendingTaskTitleUpdate
        {
            Id = "synthetic_title_missing",
            TaskId = "synthetic_local_task",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "synthetic_remote_task",
            Title = "Synthetic Openza title",
        });
        var provider = new TitleProvider
        {
            TitleUpdateFailure = _ => new HttpRequestException("Synthetic missing task.", null, statusCode),
        };

        await new TaskSyncEngine(store).SyncPendingTaskTitleUpdatesAsync(provider);

        Assert.Empty(await store.GetPendingTaskTitleUpdatesAsync(IntegrationIds.Todoist));
        Assert.Empty(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
    }

    [Fact]
    public async Task Dropping_a_failed_title_intent_also_clears_its_diagnostic()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var update = new PendingTaskTitleUpdate
        {
            Id = "synthetic_title_obsolete",
            TaskId = "synthetic_local_task",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "synthetic_remote_task",
            Title = "Synthetic Openza title",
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
            ErrorMessage = "Synthetic authorization failure.",
        }));

        Assert.True(await store.TryDropPendingTaskTitleUpdateAsync(update));

        Assert.Empty(await store.GetPendingTaskTitleUpdatesAsync(IntegrationIds.Todoist));
        Assert.Empty(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
    }

    [Fact]
    public async Task Replacing_title_intent_clears_the_superseded_failure()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var oldUpdate = new PendingTaskTitleUpdate
        {
            Id = "synthetic_title_old",
            TaskId = "synthetic_local_task",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "synthetic_remote_task",
            Title = "Synthetic first title",
            RetryCount = TaskSyncEngine.MaxProviderWriteAttempts,
        };
        await store.QueueTaskTitleUpdateAsync(oldUpdate);
        Assert.True(await store.MovePendingTaskTitleUpdateToFailedAsync(oldUpdate, "Synthetic first failure.", DateTimeOffset.UtcNow));

        var newUpdate = oldUpdate with
        {
            Id = "synthetic_title_new",
            Title = "Synthetic replacement title",
        };
        await store.QueueTaskTitleUpdateAsync(newUpdate);

        Assert.Empty(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
        var pending = Assert.Single(await store.GetPendingTaskTitleUpdatesAsync(IntegrationIds.Todoist));
        Assert.Equal(newUpdate.Id, pending.Id);
        Assert.Equal(newUpdate.Title, pending.Title);

        Assert.True(await store.MovePendingTaskTitleUpdateToFailedAsync(newUpdate, "Synthetic replacement failure.", DateTimeOffset.UtcNow));
        var failed = Assert.Single(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
        Assert.Equal(newUpdate.Id, failed.Id);
        Assert.True(await store.DiscardFailedProviderWriteAsync(failed.Id));
        Assert.Empty(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
        Assert.Empty(await store.GetPendingTaskTitleUpdatesAsync(IntegrationIds.Todoist));
    }

    [Fact]
    public async Task Deleting_task_clears_pending_title_and_date_writes_and_diagnostics()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var task = new TaskItem
        {
            Id = "synthetic_delete_task", Title = "Synthetic task",
            SourceIntegrationId = IntegrationIds.Todoist, SourceProviderTaskId = "synthetic_remote_task",
        };
        await store.UpsertTaskAsync(task);
        var title = new PendingTaskTitleUpdate
        {
            Id = "synthetic_delete_title", TaskId = task.Id, Provider = IntegrationIds.Todoist,
            ProviderTaskId = "synthetic_remote_task", Title = "Synthetic updated title",
        };
        var date = new PendingTaskDateUpdate
        {
            Id = "synthetic_delete_date", TaskId = task.Id, Provider = IntegrationIds.Todoist,
            ProviderTaskId = "synthetic_remote_task", PlannedOn = new DateOnly(2026, 11, 30),
        };
        await store.QueueTaskTitleUpdateAsync(title);
        await store.QueueTaskDateUpdateAsync(date);
        foreach (var (id, type) in new[] { (title.Id, ProviderWriteTypes.TitleUpdate), (date.Id, ProviderWriteTypes.DateUpdate) })
            Assert.True(await store.RecordPendingProviderWriteErrorAsync(new FailedProviderWrite
            {
                Id = id, Type = type, TaskId = task.Id, Provider = IntegrationIds.Todoist,
                ProviderTaskId = "synthetic_remote_task", Title = type == ProviderWriteTypes.TitleUpdate ? title.Title : null,
                PlannedOn = type == ProviderWriteTypes.DateUpdate ? date.PlannedOn : null,
                CreatedAt = type == ProviderWriteTypes.TitleUpdate ? title.CreatedAt : date.CreatedAt,
                FailedAt = DateTimeOffset.UtcNow,
                ErrorMessage = "Synthetic provider failure.",
            }));

        await store.DeleteTaskAsync(task.Id);

        Assert.Null(await store.GetTaskAsync(task.Id));
        Assert.Empty(await store.GetPendingTaskTitleUpdatesAsync(IntegrationIds.Todoist));
        Assert.Empty(await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.Todoist));
        Assert.Empty(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
    }

    private SqliteTaskStore CreateStore()
    {
        Directory.CreateDirectory(_directory);
        return new SqliteTaskStore(Path.Combine(_directory, "openza_tasks.db"));
    }

    private static async Task<TaskItem> CreateAdoptedTaskAsync(SqliteTaskStore store, TitleProvider provider, TaskSyncEngine engine)
    {
        Assert.True((await engine.SyncAsync(provider)).Success);
        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist));
        return Assert.IsType<TaskItem>(await store.AdoptProviderSourceItemAsync(source.Id));
    }

    private static async Task QueueTitleAsync(SqliteTaskStore store, TaskItem task, string title)
    {
        await store.UpsertTaskAsync(task with { Title = title });
        await store.QueueTaskTitleUpdateAsync(new PendingTaskTitleUpdate
        {
            Id = "synthetic_title_update",
            TaskId = task.Id,
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote_1",
            Title = title,
        });
    }

    public void Dispose() => TestDirectory.Delete(_directory);

    private sealed class TitleProvider : ITaskTitleUpdateProvider
    {
        public string IntegrationId => IntegrationIds.Todoist;
        public string Title { get; set; } = "Synthetic Todoist title";
        public Func<PendingTaskTitleUpdate, Exception?>? TitleUpdateFailure { get; set; }
        public List<PendingTaskTitleUpdate> TitleUpdates { get; } = [];

        public Task<ProviderSnapshot> FetchSnapshotAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ProviderSnapshot(
                [new TaskItem
                {
                    Id = "todoist_remote_1",
                    ExternalId = "remote_1",
                    IntegrationId = IntegrationIds.Todoist,
                    Title = Title,
                }],
                [],
                []));

        public Task CompleteTaskAsync(PendingCompletion completion, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task UpdateTaskTitleAsync(PendingTaskTitleUpdate update, CancellationToken cancellationToken = default)
        {
            TitleUpdates.Add(update);
            if (TitleUpdateFailure?.Invoke(update) is { } exception)
                throw exception;
            Title = update.Title;
            return Task.CompletedTask;
        }
    }
}
