using System.Net;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.Sync;

namespace Openza.Tasks.Tests;

public sealed class TaskSyncEngineObsoleteWriteTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "openza-obsolete-write-tests", Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(ProviderWriteTypes.Completion, 404)]
    [InlineData(ProviderWriteTypes.DateUpdate, 410)]
    public async Task Sync_dropping_an_obsolete_auth_write_also_drops_its_exact_diagnostic(string type, int statusCode)
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var provider = new MissingWriteProvider((HttpStatusCode)statusCode);
        var engine = new TaskSyncEngine(store);
        if (type == ProviderWriteTypes.Completion)
        {
            var completion = new PendingCompletion
            {
                Id = "completion_obsolete_auth",
                TaskId = "task_obsolete_auth_completion",
                Provider = IntegrationIds.Todoist,
                ProviderTaskId = "remote_obsolete_auth_completion",
                Completed = true,
            };
            await store.QueueCompletionAsync(completion);
            Assert.True(await store.RecordPendingProviderWriteErrorAsync(new FailedProviderWrite
            {
                Id = completion.Id,
                Type = type,
                TaskId = completion.TaskId,
                Provider = completion.Provider,
                ProviderTaskId = completion.ProviderTaskId,
                Completed = completion.Completed,
                CompletedAt = completion.CompletedAt,
                CreatedAt = completion.CreatedAt,
                FailedAt = DateTimeOffset.UtcNow,
                RetryCount = completion.RetryCount,
                ErrorMessage = "Authentication required (HTTP 401). Reconnect the provider account; this write remains queued.",
            }));

            await engine.SyncPendingCompletionsAsync(provider);
            Assert.Empty(await store.GetPendingCompletionsAsync(IntegrationIds.Todoist));
        }
        else
        {
            var dateUpdate = new PendingTaskDateUpdate
            {
                Id = "date_obsolete_auth",
                TaskId = "task_obsolete_auth_date",
                Provider = IntegrationIds.Todoist,
                ProviderTaskId = "remote_obsolete_auth_date",
                PlannedOn = new DateOnly(2026, 11, 3),
            };
            await store.QueueTaskDateUpdateAsync(dateUpdate);
            Assert.True(await store.RecordPendingProviderWriteErrorAsync(new FailedProviderWrite
            {
                Id = dateUpdate.Id,
                Type = type,
                TaskId = dateUpdate.TaskId,
                Provider = dateUpdate.Provider,
                ProviderTaskId = dateUpdate.ProviderTaskId,
                PlannedOn = dateUpdate.PlannedOn,
                PlannedAt = dateUpdate.PlannedAt,
                CreatedAt = dateUpdate.CreatedAt,
                FailedAt = DateTimeOffset.UtcNow,
                RetryCount = dateUpdate.RetryCount,
                ErrorMessage = "Permission denied (HTTP 403). Check provider access; this write remains queued.",
            }));

            await engine.SyncPendingTaskDateUpdatesAsync(provider);
            Assert.Empty(await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.Todoist));
        }

        Assert.Empty(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
    }

    private SqliteTaskStore CreateStore()
    {
        Directory.CreateDirectory(_directory);
        return new SqliteTaskStore(Path.Combine(_directory, "openza_tasks.db"));
    }

    public void Dispose() => TestDirectory.Delete(_directory);

    private sealed class MissingWriteProvider(HttpStatusCode statusCode) : ITaskDateUpdateProvider
    {
        public string IntegrationId => IntegrationIds.Todoist;

        public Task<ProviderSnapshot> FetchSnapshotAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ProviderSnapshot([], [], []));

        public Task CompleteTaskAsync(PendingCompletion completion, CancellationToken cancellationToken = default) =>
            Task.FromException(new HttpRequestException("The provider task is missing.", null, statusCode));

        public Task UpdateTaskDateAsync(PendingTaskDateUpdate update, CancellationToken cancellationToken = default) =>
            Task.FromException(new HttpRequestException("The provider task is gone.", null, statusCode));
    }
}
