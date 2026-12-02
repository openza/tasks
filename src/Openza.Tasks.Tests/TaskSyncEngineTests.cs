using System.Text.Json;
using System.Net;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Core.Sync;
using Openza.Tasks.Application.Sync;
using Openza.Tasks.Application.Tasks;

namespace Openza.Tasks.Tests;

public sealed class TaskSyncEngineTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "openza-tasks-sync-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Sync_records_provider_source_items_and_pushes_pending_completions()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.QueueCompletionAsync(new PendingCompletion
        {
            Id = "completion_1",
            TaskId = "local",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote_1",
            Completed = true,
        });
        var provider = new FakeProvider();
        var engine = new TaskSyncEngine(store);

        var result = await engine.SyncAsync(provider);

        Assert.True(result.Success);
        Assert.Equal(1, result.TasksAdded);
        Assert.Equal(1, result.CompletionsSynced);
        Assert.Equal(1, provider.CompletedCalls);
        Assert.Empty(await store.GetPendingCompletionsAsync(IntegrationIds.Todoist));
        Assert.Empty(await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All }));
        Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist));
    }

    [Fact]
    public async Task Sync_failure_does_not_move_a_newer_same_id_completion_or_date_write_to_failed_state()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var createdAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        var oldCompletion = new PendingCompletion
        {
            Id = "same_completion_id",
            TaskId = "task_old",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "provider_task_old",
            Completed = true,
            CreatedAt = createdAt,
            RetryCount = 4,
        };
        var newCompletion = oldCompletion with
        {
            TaskId = "task_new",
            ProviderTaskId = "provider_task_new",
            Completed = false,
            CreatedAt = createdAt.AddSeconds(1),
            RetryCount = 0,
        };
        var oldDateUpdate = new PendingTaskDateUpdate
        {
            Id = "date_old",
            TaskId = "task_old_date",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "provider_task_date",
            PlannedOn = new DateOnly(2026, 6, 1),
            CreatedAt = createdAt,
            RetryCount = 4,
        };
        var newDateUpdate = oldDateUpdate with
        {
            Id = "date_new",
            TaskId = "task_new_date",
            PlannedOn = new DateOnly(2026, 6, 2),
            CreatedAt = createdAt.AddSeconds(1),
            RetryCount = 0,
        };
        await store.QueueCompletionAsync(oldCompletion);
        await store.QueueTaskDateUpdateAsync(oldDateUpdate);

        var provider = new FakeProvider
        {
            AsyncCompletionFailure = async (_, cancellationToken) =>
            {
                await store.QueueCompletionAsync(newCompletion, cancellationToken);
                return new InvalidOperationException("Synthetic completion failure.");
            },
            AsyncDateUpdateFailure = async (_, cancellationToken) =>
            {
                await store.QueueTaskDateUpdateAsync(newDateUpdate, cancellationToken);
                return new InvalidOperationException("Synthetic date failure.");
            },
        };
        var engine = new TaskSyncEngine(store);

        await engine.SyncPendingCompletionsAsync(provider);
        await engine.SyncPendingTaskDateUpdatesAsync(provider);

        var activeCompletion = Assert.Single(await store.GetPendingCompletionsAsync(IntegrationIds.Todoist));
        Assert.Equal(newCompletion.Id, activeCompletion.Id);
        Assert.Equal(newCompletion.TaskId, activeCompletion.TaskId);
        Assert.Equal(newCompletion.ProviderTaskId, activeCompletion.ProviderTaskId);
        Assert.Equal(newCompletion.Completed, activeCompletion.Completed);
        Assert.Equal(newCompletion.RetryCount, activeCompletion.RetryCount);
        var activeDateUpdate = Assert.Single(await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.Todoist));
        Assert.Equal(newDateUpdate.Id, activeDateUpdate.Id);
        Assert.Equal(newDateUpdate.TaskId, activeDateUpdate.TaskId);
        Assert.Equal(newDateUpdate.PlannedOn, activeDateUpdate.PlannedOn);
        Assert.Equal(newDateUpdate.RetryCount, activeDateUpdate.RetryCount);
        Assert.Empty(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
    }

    [Fact]
    public async Task Sync_successful_provider_retry_clears_queued_authorization_error()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var completion = new PendingCompletion
        {
            Id = "completion_authorization_retry",
            TaskId = "task_authorization_retry",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote_authorization_retry",
            Completed = true,
        };
        await store.QueueCompletionAsync(completion);
        var engine = new TaskSyncEngine(store);

        await engine.SyncPendingProviderWritesWithOutcomeAsync(new FakeProvider
        {
            CompletionFailure = _ => new HttpRequestException("Synthetic unauthorized response.", null, HttpStatusCode.Unauthorized),
        });
        Assert.Single(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));

        await engine.SyncPendingProviderWritesWithOutcomeAsync(new FakeProvider());

        Assert.Empty(await store.GetPendingCompletionsAsync(IntegrationIds.Todoist));
        Assert.Empty(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Sync_non_auth_failure_clears_stale_authorization_diagnostic(HttpStatusCode authorizationStatus)
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var completion = new PendingCompletion
        {
            Id = "completion_stale_auth_retry",
            TaskId = "task_stale_auth_retry",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote_stale_auth_retry",
            Completed = true,
        };
        await store.QueueCompletionAsync(completion);
        var engine = new TaskSyncEngine(store);

        await engine.SyncPendingProviderWritesWithOutcomeAsync(new FakeProvider
        {
            CompletionFailure = _ => new HttpRequestException("Synthetic authorization response.", null, authorizationStatus),
        });
        var authorization = Assert.Single(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
        Assert.Contains(authorizationStatus == HttpStatusCode.Unauthorized ? "HTTP 401" : "HTTP 403", authorization.ErrorMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("this write remains queued", authorization.ErrorMessage, StringComparison.Ordinal);

        await engine.SyncPendingProviderWritesWithOutcomeAsync(new FakeProvider
        {
            CompletionFailure = _ => new HttpRequestException("Synthetic server error.", null, HttpStatusCode.InternalServerError),
        });

        Assert.Empty(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
        Assert.Equal(1, Assert.Single(await store.GetPendingCompletionsAsync(IntegrationIds.Todoist)).RetryCount);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Sync_non_auth_date_failure_clears_stale_authorization_diagnostic(HttpStatusCode authorizationStatus)
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var update = new PendingTaskDateUpdate
        {
            Id = "date_stale_auth_retry", TaskId = "task_date_stale_auth_retry", Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote_date_stale_auth_retry", PlannedOn = new DateOnly(2026, 11, 12),
        };
        await store.QueueTaskDateUpdateAsync(update);
        var engine = new TaskSyncEngine(store);

        await engine.SyncPendingProviderWritesWithOutcomeAsync(new FakeProvider
        {
            DateUpdateFailure = _ => new HttpRequestException("Synthetic authorization response.", null, authorizationStatus),
        });
        Assert.Single(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));

        await engine.SyncPendingProviderWritesWithOutcomeAsync(new FakeProvider
        {
            DateUpdateFailure = _ => new HttpRequestException("Synthetic server error.", null, HttpStatusCode.InternalServerError),
        });

        Assert.Empty(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
        Assert.Equal(1, Assert.Single(await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.Todoist)).RetryCount);
    }

    [Fact]
    public async Task Provider_refresh_cleans_orphan_title_date_and_completion_diagnostics()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var provider = new FakeProvider
        {
            Title = "Synthetic provider title",
            PlannedOn = new DateOnly(2026, 11, 10),
        };
        var engine = new TaskSyncEngine(store);
        Assert.True((await engine.SyncAsync(provider)).Success);
        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true));
        var task = Assert.IsType<TaskItem>(await store.AdoptProviderSourceItemAsync(source.Id));

        var titleUpdate = new PendingTaskTitleUpdate
        {
            Id = "orphan_title_intent", TaskId = task.Id, Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote_1", Title = "Synthetic queued title",
        };
        var dateUpdate = new PendingTaskDateUpdate
        {
            Id = "orphan_date_intent", TaskId = task.Id, Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote_1", PlannedOn = new DateOnly(2026, 11, 11),
        };
        var completion = new PendingCompletion
        {
            Id = "orphan_completion_intent", TaskId = task.Id, Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote_1", Completed = true,
        };
        await store.QueueTaskTitleUpdateAsync(titleUpdate);
        await store.QueueTaskDateUpdateAsync(dateUpdate);
        await store.QueueCompletionAsync(completion);
        Assert.True(await store.RecordPendingProviderWriteErrorAsync(new FailedProviderWrite
        {
            Id = titleUpdate.Id, Type = ProviderWriteTypes.TitleUpdate, TaskId = titleUpdate.TaskId,
            Provider = titleUpdate.Provider, ProviderTaskId = titleUpdate.ProviderTaskId, Title = titleUpdate.Title,
            CreatedAt = titleUpdate.CreatedAt, FailedAt = DateTimeOffset.UtcNow,
            ErrorMessage = "Authentication required (HTTP 401). Synthetic authorization failure.",
        }));
        Assert.True(await store.RecordPendingProviderWriteErrorAsync(new FailedProviderWrite
        {
            Id = dateUpdate.Id, Type = ProviderWriteTypes.DateUpdate, TaskId = dateUpdate.TaskId,
            Provider = dateUpdate.Provider, ProviderTaskId = dateUpdate.ProviderTaskId, PlannedOn = dateUpdate.PlannedOn,
            PlannedAt = dateUpdate.PlannedAt, CreatedAt = dateUpdate.CreatedAt, FailedAt = DateTimeOffset.UtcNow,
            ErrorMessage = "Permission denied (HTTP 403). Synthetic authorization failure.",
        }));
        Assert.True(await store.RecordPendingProviderWriteErrorAsync(new FailedProviderWrite
        {
            Id = completion.Id, Type = ProviderWriteTypes.Completion, TaskId = completion.TaskId,
            Provider = completion.Provider, ProviderTaskId = completion.ProviderTaskId, Completed = completion.Completed,
            CompletedAt = completion.CompletedAt, CreatedAt = completion.CreatedAt, FailedAt = DateTimeOffset.UtcNow,
            ErrorMessage = "Authentication required (HTTP 401). Synthetic authorization failure.",
        }));
        await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync();
            var delete = connection.CreateCommand();
            delete.CommandText = "DELETE FROM pending_task_title_updates WHERE task_id=@task_id; DELETE FROM pending_task_date_updates WHERE task_id=@task_id; DELETE FROM pending_completions WHERE task_id=@task_id;";
            delete.Parameters.AddWithValue("@task_id", task.Id);
            await delete.ExecuteNonQueryAsync();
        }

        provider.Title = "Synthetic refreshed title";
        provider.PlannedOn = new DateOnly(2026, 11, 12);
        provider.IncludeCompletedTask = true;
        Assert.True((await engine.SyncAsync(provider)).Success);

        var refreshed = (await store.GetTaskAsync(task.Id))!;
        Assert.Equal(provider.Title, refreshed.Title);
        Assert.Equal(provider.PlannedOn, refreshed.PlannedOn);
        Assert.Equal(TaskCompletionState.Open, refreshed.CompletionState);
        Assert.Empty(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
    }

    [Fact]
    public async Task Sync_completion_failure_blocks_later_same_task_reopen_but_continues_other_tasks()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        var completion = new PendingCompletion
        {
            Id = "completion_before_reopen",
            TaskId = "task_ordered",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote_ordered",
            Completed = true,
            CreatedAt = now,
        };
        var reopen = completion with
        {
            Id = "reopen_after_completion",
            Completed = false,
            CreatedAt = now.AddSeconds(1),
        };
        var unrelated = completion with
        {
            Id = "completion_unrelated",
            TaskId = "task_unrelated",
            ProviderTaskId = "remote_unrelated",
            CreatedAt = now.AddSeconds(2),
        };
        await store.QueueCompletionAsync(completion);
        await store.QueueCompletionAsync(reopen);
        await store.QueueCompletionAsync(unrelated);
        var provider = new FakeProvider
        {
            CompletionFailure = item => item.Id == completion.Id
                ? new InvalidOperationException("Synthetic temporary failure.")
                : null,
        };

        await new TaskSyncEngine(store).SyncPendingCompletionsAsync(provider);

        Assert.Equal([completion.Id, unrelated.Id], provider.CompletionIdsAttempted);
        var pending = await store.GetPendingCompletionsAsync(IntegrationIds.Todoist);
        Assert.Equal([completion.Id, reopen.Id], pending.Select(item => item.Id));
        Assert.Equal(1, pending.Single(item => item.Id == completion.Id).RetryCount);
    }

    [Fact]
    public async Task Sync_failed_date_update_blocks_same_task_completion_and_preserves_both_intents()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var dateUpdate = new PendingTaskDateUpdate
        {
            Id = "failed_date_before_completion",
            TaskId = "task_with_date_and_completion",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote_date_and_completion",
            PlannedOn = new DateOnly(2026, 8, 14),
        };
        var completion = new PendingCompletion
        {
            Id = "completion_after_failed_date",
            TaskId = dateUpdate.TaskId,
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = dateUpdate.ProviderTaskId,
            Completed = true,
        };
        await store.QueueTaskDateUpdateAsync(dateUpdate);
        await store.QueueCompletionAsync(completion);
        var provider = new FakeProvider
        {
            DateUpdateFailure = _ => new InvalidOperationException("Synthetic date write failure."),
        };

        var result = await new TaskSyncEngine(store).SyncAsync(provider);

        Assert.Equal(0, result.DateUpdatesSynced);
        Assert.Equal(0, result.CompletionsSynced);
        var pendingDate = Assert.Single(await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.Todoist));
        Assert.Equal(dateUpdate.Id, pendingDate.Id);
        Assert.Equal(1, pendingDate.RetryCount);
        Assert.Equal(completion.Id, Assert.Single(await store.GetPendingCompletionsAsync(IntegrationIds.Todoist)).Id);
        Assert.Empty(provider.CompletionIdsAttempted);
    }

    [Fact]
    public async Task Sync_date_failure_on_final_attempt_blocks_same_task_completion()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var dateUpdate = new PendingTaskDateUpdate
        {
            Id = "date_final_attempt",
            TaskId = "task_final_attempt",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote_final_attempt",
            PlannedOn = new DateOnly(2026, 9, 15),
        };
        await store.QueueTaskDateUpdateAsync(dateUpdate);
        Assert.True(await store.TryUpdatePendingTaskDateUpdateRetryCountAsync(dateUpdate, TaskSyncEngine.MaxProviderWriteAttempts - 1));
        var completion = new PendingCompletion
        {
            Id = "completion_final_attempt",
            TaskId = dateUpdate.TaskId,
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = dateUpdate.ProviderTaskId,
            Completed = true,
        };
        await store.QueueCompletionAsync(completion);
        var provider = new FakeProvider
        {
            DateUpdateFailure = _ => new HttpRequestException("Synthetic provider server error.", null, HttpStatusCode.InternalServerError),
        };

        var outcome = await new TaskSyncEngine(store).SyncPendingProviderWritesWithOutcomeAsync(provider);

        Assert.True(outcome.HasFailures);
        Assert.Equal(0, outcome.Applied.Total);
        Assert.Empty(await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.Todoist));
        Assert.Single(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist), write => write.Type == ProviderWriteTypes.DateUpdate);
        Assert.Equal(completion.Id, Assert.Single(await store.GetPendingCompletionsAsync(IntegrationIds.Todoist)).Id);
        Assert.Empty(provider.CompletionIdsAttempted);
    }

    [Theory]
    [InlineData("offline")]
    [InlineData("timeout")]
    [InlineData("request-timeout")]
    [InlineData("unauthorized")]
    [InlineData("forbidden")]
    [InlineData("rate-limited")]
    public async Task Transient_provider_write_failures_do_not_consume_retry_budget(string failureKind)
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var completion = new PendingCompletion
        {
            Id = "completion_transient",
            TaskId = "task_transient_completion",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote_transient_completion",
            Completed = true,
        };
        var dateUpdate = new PendingTaskDateUpdate
        {
            Id = "date_transient",
            TaskId = "task_transient_date",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote_transient_date",
            PlannedOn = new DateOnly(2026, 9, 8),
        };
        await store.QueueCompletionAsync(completion);
        await store.QueueTaskDateUpdateAsync(dateUpdate);
        var provider = new FakeProvider
        {
            CompletionFailure = _ => CreateFailure(failureKind),
            DateUpdateFailure = _ => CreateFailure(failureKind),
        };

        var outcome = await new TaskSyncEngine(store).SyncPendingProviderWritesWithOutcomeAsync(provider);

        Assert.True(outcome.HasFailures);
        Assert.Equal(0, outcome.Applied.Total);
        Assert.Equal(0, Assert.Single(await store.GetPendingCompletionsAsync(IntegrationIds.Todoist)).RetryCount);
        Assert.Equal(0, Assert.Single(await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.Todoist)).RetryCount);
        var failed = await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist);
        if (failureKind is "unauthorized" or "forbidden")
        {
            Assert.Equal(2, failed.Count);
            var expectedMessage = failureKind == "unauthorized"
                ? "Authentication required (HTTP 401)"
                : "Permission denied (HTTP 403)";
            Assert.All(failed, write =>
            {
                Assert.Equal(0, write.RetryCount);
                Assert.Contains(expectedMessage, write.ErrorMessage, StringComparison.Ordinal);
            });
        }
        else
        {
            Assert.Empty(failed);
        }
        Assert.Contains(completion.Id, provider.CompletionIdsAttempted);
        Assert.Contains(dateUpdate.Id, provider.DateUpdates.Select(update => update.Id));

        static Exception CreateFailure(string kind) => kind switch
        {
            "offline" => new HttpRequestException("Synthetic network unavailable."),
            "timeout" => new TimeoutException("Synthetic provider timeout."),
            "request-timeout" => new HttpRequestException("Synthetic request timeout.", null, HttpStatusCode.RequestTimeout),
            "unauthorized" => new HttpRequestException("Synthetic unauthorized response.", null, HttpStatusCode.Unauthorized),
            "forbidden" => new HttpRequestException("Synthetic forbidden response.", null, HttpStatusCode.Forbidden),
            "rate-limited" => new HttpRequestException("Synthetic rate limit.", null, HttpStatusCode.TooManyRequests),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
    }

    [Fact]
    public async Task Sync_pushes_pending_todoist_date_updates_before_fetching_snapshot()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.QueueTaskDateUpdateAsync(new PendingTaskDateUpdate
        {
            Id = "date_1",
            TaskId = "local",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote_1",
            PlannedOn = new DateOnly(2026, 6, 2),
        });
        var provider = new FakeProvider();
        var engine = new TaskSyncEngine(store);

        var result = await engine.SyncAsync(provider);

        Assert.True(result.Success);
        Assert.Equal(1, result.DateUpdatesSynced);
        var update = Assert.Single(provider.DateUpdates);
        Assert.Equal("remote_1", update.ProviderTaskId);
        Assert.Equal(new DateOnly(2026, 6, 2), update.PlannedOn);
        Assert.Empty(await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.Todoist));
    }

    [Fact]
    public async Task Replacing_an_auth_failed_date_intent_clears_its_diagnostic_before_a_later_server_failure()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var createdAt = DateTimeOffset.UtcNow.AddMinutes(-2);
        var earlier = new PendingTaskDateUpdate
        {
            Id = "synthetic_date_intent_earlier",
            TaskId = "synthetic_date_task",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "synthetic_date_provider_task",
            PlannedOn = new DateOnly(2026, 10, 4),
            CreatedAt = createdAt,
        };
        await store.QueueTaskDateUpdateAsync(earlier);
        Assert.True(await store.RecordPendingProviderWriteErrorAsync(new FailedProviderWrite
        {
            Id = earlier.Id,
            Type = ProviderWriteTypes.DateUpdate,
            TaskId = earlier.TaskId,
            Provider = earlier.Provider,
            ProviderTaskId = earlier.ProviderTaskId,
            PlannedOn = earlier.PlannedOn,
            CreatedAt = earlier.CreatedAt,
            FailedAt = createdAt.AddSeconds(1),
            RetryCount = earlier.RetryCount,
            ErrorMessage = "Authentication required (HTTP 401). Reconnect the provider account; this write remains queued.",
        }));

        var replacement = earlier with
        {
            Id = "synthetic_date_intent_replacement",
            PlannedOn = new DateOnly(2026, 10, 5),
            CreatedAt = createdAt.AddMinutes(1),
        };
        await store.QueueTaskDateUpdateAsync(replacement);

        Assert.Empty(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
        var pending = Assert.Single(await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.Todoist));
        Assert.Equal(replacement.Id, pending.Id);

        var provider = new FakeProvider
        {
            DateUpdateFailure = update => update.Id == replacement.Id
                ? new HttpRequestException("Synthetic provider server error.", null, HttpStatusCode.InternalServerError)
                : null,
        };
        await new TaskSyncEngine(store).SyncPendingTaskDateUpdatesAsync(provider);

        pending = Assert.Single(await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.Todoist));
        Assert.Equal(replacement.Id, pending.Id);
        Assert.Equal(1, pending.RetryCount);
        Assert.Empty(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
        Assert.Equal(replacement.Id, Assert.Single(provider.DateUpdates).Id);
    }

    [Fact]
    public async Task Provider_sync_clears_orphaned_auth_diagnostics_before_refresh()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var orphan = new PendingTaskTitleUpdate
        {
            Id = "synthetic_orphan_auth_title",
            TaskId = "synthetic_orphan_auth_task",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "synthetic_orphan_auth_provider_task",
            Title = "Synthetic orphan title",
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
        };
        await store.QueueTaskTitleUpdateAsync(orphan);
        Assert.True(await store.RecordPendingProviderWriteErrorAsync(new FailedProviderWrite
        {
            Id = orphan.Id,
            Type = ProviderWriteTypes.TitleUpdate,
            TaskId = orphan.TaskId,
            Provider = orphan.Provider,
            ProviderTaskId = orphan.ProviderTaskId,
            Title = orphan.Title,
            CreatedAt = orphan.CreatedAt,
            FailedAt = DateTimeOffset.UtcNow,
            RetryCount = orphan.RetryCount,
            ErrorMessage = "Authentication required (HTTP 401). Reconnect the provider account; this write remains queued.",
        }));
        await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath}"))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM pending_task_title_updates WHERE id=@id";
            command.Parameters.AddWithValue("@id", orphan.Id);
            await command.ExecuteNonQueryAsync();
        }

        var summary = await new TaskSyncEngine(store).SyncAsync(new FakeProvider { IncludeActiveTask = false });

        Assert.True(summary.Success);
        Assert.Empty(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
    }

    [Fact]
    public async Task Sync_moves_date_and_completion_writes_to_failed_state_after_five_attempts_and_continues_each_queue()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.QueueCompletionAsync(new PendingCompletion
        {
            Id = "completion_retry",
            TaskId = "task_retry",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote_retry_completion",
            Completed = true,
        });
        await store.QueueCompletionAsync(new PendingCompletion
        {
            Id = "completion_success",
            TaskId = "task_success",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote_success",
            Completed = true,
        });
        await store.QueueTaskDateUpdateAsync(new PendingTaskDateUpdate
        {
            Id = "date_retry",
            TaskId = "task_retry",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote_retry_date",
            PlannedOn = new DateOnly(2026, 6, 2),
        });
        await store.QueueTaskDateUpdateAsync(new PendingTaskDateUpdate
        {
            Id = "date_success",
            TaskId = "task_success",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote_success",
            PlannedOn = new DateOnly(2026, 6, 3),
        });
        var provider = new FakeProvider
        {
            CompletionFailure = completion => completion.Id == "completion_retry"
                ? new HttpRequestException("Synthetic provider server error.", null, HttpStatusCode.InternalServerError)
                : null,
            DateUpdateFailure = update => update.Id == "date_retry"
                ? new HttpRequestException("Synthetic provider server error.", null, HttpStatusCode.InternalServerError)
                : null,
        };
        var engine = new TaskSyncEngine(store);

        for (var attempt = 0; attempt < TaskSyncEngine.MaxProviderWriteAttempts; attempt++)
        {
            await engine.SyncPendingTaskDateUpdatesAsync(provider);
            await engine.SyncPendingCompletionsAsync(provider);
        }

        var failed = await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist);
        Assert.Equal(2, failed.Count);
        Assert.Contains(failed, item => item.Id == "completion_retry" && item.Type == ProviderWriteTypes.Completion && item.RetryCount == 5);
        Assert.Contains(failed, item => item.Id == "date_retry" && item.Type == ProviderWriteTypes.DateUpdate && item.RetryCount == 5);
        Assert.Empty(await store.GetPendingCompletionsAsync(IntegrationIds.Todoist));
        Assert.Empty(await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.Todoist));
        Assert.Equal(0, (await store.GetPendingProviderWriteSummaryAsync(IntegrationIds.Todoist)).Total);
        var failureService = new ProviderWriteFailureApplicationService(store);
        Assert.Equal(2, (await failureService.ListAsync()).Count);
        Assert.True(await failureService.DiscardAsync("date_retry"));
        Assert.Single(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
        Assert.Equal(5, provider.CompletionIdsAttempted.Count(id => id == "completion_retry"));
        Assert.Equal(1, provider.CompletionIdsAttempted.Count(id => id == "completion_success"));
        Assert.Equal(5, provider.DateUpdates.Count(update => update.Id == "date_retry"));
        Assert.Equal(1, provider.DateUpdates.Count(update => update.Id == "date_success"));
    }

    [Fact]
    public async Task Sync_drops_gone_provider_writes_and_continues_queues()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.QueueCompletionAsync(new PendingCompletion
        {
            Id = "completion_gone",
            TaskId = "task_gone",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote_gone",
            Completed = true,
        });
        await store.QueueCompletionAsync(new PendingCompletion
        {
            Id = "completion_live",
            TaskId = "task_live",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote_live",
            Completed = true,
        });
        await store.QueueTaskDateUpdateAsync(new PendingTaskDateUpdate
        {
            Id = "date_gone",
            TaskId = "task_gone",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote_gone",
            PlannedOn = new DateOnly(2026, 6, 2),
        });
        await store.QueueTaskDateUpdateAsync(new PendingTaskDateUpdate
        {
            Id = "date_live",
            TaskId = "task_live",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote_live",
            PlannedOn = new DateOnly(2026, 6, 3),
        });
        var provider = new FakeProvider
        {
            CompletionFailure = completion => completion.Id == "completion_gone"
                ? new HttpRequestException("Missing completion target.", null, HttpStatusCode.NotFound)
                : null,
            DateUpdateFailure = update => update.Id == "date_gone"
                ? new HttpRequestException("Gone date target.", null, HttpStatusCode.Gone)
                : null,
        };
        var engine = new TaskSyncEngine(store);

        Assert.Equal(1, await engine.SyncPendingTaskDateUpdatesAsync(provider));
        Assert.Equal(1, await engine.SyncPendingCompletionsAsync(provider));

        Assert.Empty(await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.Todoist));
        Assert.Empty(await store.GetPendingCompletionsAsync(IntegrationIds.Todoist));
        Assert.Empty(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
        Assert.Equal(1, provider.DateUpdates.Count(update => update.Id == "date_live"));
        Assert.Equal(1, provider.CompletionIdsAttempted.Count(id => id == "completion_live"));
    }

    [Fact]
    public async Task Sync_pending_completions_skips_an_intent_discarded_while_an_earlier_write_is_in_flight()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var first = new PendingCompletion
        {
            Id = "completion_inflight_first",
            TaskId = "task_inflight_first",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote_inflight_first",
            Completed = true,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
        };
        var discarded = new PendingCompletion
        {
            Id = "completion_inflight_discarded",
            TaskId = "task_inflight_discarded",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote_inflight_discarded",
            Completed = true,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
        };
        await store.QueueCompletionAsync(first);
        await store.QueueCompletionAsync(discarded);
        Assert.True(await store.RecordPendingProviderWriteErrorAsync(new FailedProviderWrite
        {
            Id = discarded.Id,
            Type = ProviderWriteTypes.Completion,
            TaskId = discarded.TaskId,
            Provider = discarded.Provider,
            ProviderTaskId = discarded.ProviderTaskId,
            Completed = discarded.Completed,
            CompletedAt = discarded.CompletedAt,
            CreatedAt = discarded.CreatedAt,
            FailedAt = DateTimeOffset.UtcNow,
            RetryCount = discarded.RetryCount,
            ErrorMessage = "Authentication required (HTTP 401). Reconnect the provider account; this write remains queued.",
        }));

        var firstStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new FakeProvider
        {
            AsyncCompletionFailure = async (completion, cancellationToken) =>
            {
                if (completion.Id == first.Id)
                {
                    firstStarted.TrySetResult(true);
                    await releaseFirst.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                return null;
            },
        };
        var sync = new TaskSyncEngine(store).SyncPendingCompletionsAsync(provider);
        try
        {
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(await store.DiscardFailedProviderWriteAsync(discarded.Id));
        }
        finally
        {
            releaseFirst.TrySetResult(true);
        }

        Assert.Equal(1, await sync.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal([first.Id], provider.CompletionIdsAttempted);
        Assert.Empty(await store.GetPendingCompletionsAsync(IntegrationIds.Todoist));
        Assert.Empty(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
    }

    [Fact]
    public async Task Sync_pending_dates_skips_an_intent_discarded_while_an_earlier_write_is_in_flight()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var first = new PendingTaskDateUpdate
        {
            Id = "date_inflight_first",
            TaskId = "task_date_inflight_first",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote_date_inflight_first",
            PlannedOn = new DateOnly(2026, 11, 1),
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
        };
        var discarded = new PendingTaskDateUpdate
        {
            Id = "date_inflight_discarded",
            TaskId = "task_date_inflight_discarded",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote_date_inflight_discarded",
            PlannedOn = new DateOnly(2026, 11, 2),
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
        };
        await store.QueueTaskDateUpdateAsync(first);
        await store.QueueTaskDateUpdateAsync(discarded);
        Assert.True(await store.RecordPendingProviderWriteErrorAsync(new FailedProviderWrite
        {
            Id = discarded.Id,
            Type = ProviderWriteTypes.DateUpdate,
            TaskId = discarded.TaskId,
            Provider = discarded.Provider,
            ProviderTaskId = discarded.ProviderTaskId,
            PlannedOn = discarded.PlannedOn,
            PlannedAt = discarded.PlannedAt,
            CreatedAt = discarded.CreatedAt,
            FailedAt = DateTimeOffset.UtcNow,
            RetryCount = discarded.RetryCount,
            ErrorMessage = "Permission denied (HTTP 403). Check provider access; this write remains queued.",
        }));

        var firstStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new FakeProvider
        {
            AsyncDateUpdateFailure = async (update, cancellationToken) =>
            {
                if (update.Id == first.Id)
                {
                    firstStarted.TrySetResult(true);
                    await releaseFirst.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                return null;
            },
        };
        var sync = new TaskSyncEngine(store).SyncPendingTaskDateUpdatesAsync(provider);
        try
        {
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(await store.DiscardFailedProviderWriteAsync(discarded.Id));
        }
        finally
        {
            releaseFirst.TrySetResult(true);
        }

        Assert.Equal(1, await sync.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal([first.Id], provider.DateUpdates.Select(update => update.Id).ToArray());
        Assert.Empty(await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.Todoist));
        Assert.Empty(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
    }

    [Fact]
    public async Task Sync_pushes_pending_date_updates_before_completions_for_same_provider_task()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.QueueTaskDateUpdateAsync(new PendingTaskDateUpdate
        {
            Id = "date_1",
            TaskId = "local",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote_1",
            PlannedOn = new DateOnly(2026, 6, 2),
        });
        await store.QueueCompletionAsync(new PendingCompletion
        {
            Id = "completion_1",
            TaskId = "local",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote_1",
            Completed = true,
        });
        var provider = new FakeProvider();
        var engine = new TaskSyncEngine(store);

        var result = await engine.SyncAsync(provider);

        Assert.True(result.Success);
        Assert.Equal(1, result.DateUpdatesSynced);
        Assert.Equal(1, result.CompletionsSynced);
        Assert.Equal(["date", "completion"], provider.OutboundOperationOrder);
        Assert.Empty(await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.Todoist));
        Assert.Empty(await store.GetPendingCompletionsAsync(IntegrationIds.Todoist));
    }

    [Fact]
    public async Task Sync_uses_modern_todoist_urls_without_promoting_source_labels()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var provider = new FakeProvider
        {
            Title = "Repair Ovi cycle",
            Labels =
            [
                new LabelItem
                {
                    Id = "todoist_label_home",
                    IntegrationId = IntegrationIds.Todoist,
                    Name = "home",
                },
            ],
        };
        var engine = new TaskSyncEngine(store);

        await engine.SyncAsync(provider);
        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist));
        var adopted = await store.AdoptProviderSourceItemAsync(source.Id);

        Assert.Equal("https://app.todoist.com/app/task/repair-ovi-cycle-remote_1", source.SourceUrl);
        Assert.NotNull(adopted);
        var task = await store.GetTaskAsync(adopted.Id);
        Assert.NotNull(task);
        Assert.Empty(task.Labels);
    }

    [Fact]
    public async Task Sync_routes_todoist_source_items_by_configured_labels()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertSpaceAsync(new SpaceItem { Id = "space_work", Name = "Work" });
        await store.UpsertSyncRouteAsync(new SyncRouteInfo
        {
            Id = "route_todoist_work",
            Name = "Todoist Work",
            SourceConnectionId = "todoist_default",
            IsEnabled = true,
            SettingsJson = """
                {
                  "labelRoutes": [
                    { "labels": ["work"], "spaceId": "space_work" }
                  ]
                }
                """,
        });
        var provider = new FakeProvider
        {
            Labels =
            [
                new LabelItem
                {
                    Id = "todoist_label_work",
                    IntegrationId = IntegrationIds.Todoist,
                    Name = "work",
                },
            ],
        };
        var engine = new TaskSyncEngine(store);

        await engine.SyncAsync(provider);

        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, spaceId: "space_work"));
        Assert.Equal("space_work", source.SuggestedSpaceId);
    }

    [Fact]
    public async Task Sync_routes_todoist_source_items_from_settings_rule_shape()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertSpaceAsync(new SpaceItem { Id = "space_personal", Name = "Personal" });
        await store.UpsertSyncRouteAsync(new SyncRouteInfo
        {
            Id = "route_todoist_label_routing",
            Name = "Todoist label rules",
            SourceConnectionId = "todoist_default",
            IsEnabled = true,
            SettingsJson = """
                {
                  "labelRoutes": [
                    {
                      "id": "todoist_rule_home",
                      "label": "home",
                      "labels": ["home"],
                      "spaceId": "space_personal",
                      "postImport": { "moveToProjectId": "processed_project" }
                    }
                  ]
                }
                """,
        });
        var provider = new FakeProvider
        {
            Labels =
            [
                new LabelItem
                {
                    Id = "todoist_label_home",
                    IntegrationId = IntegrationIds.Todoist,
                    Name = "home",
                },
            ],
        };
        var engine = new TaskSyncEngine(store);

        await engine.SyncAsync(provider);

        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, spaceId: "space_personal"));
        Assert.Equal("space_personal", source.SuggestedSpaceId);
    }

    [Fact]
    public async Task Sync_routes_unlabeled_todoist_source_items_from_settings_rule_shape()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertSpaceAsync(new SpaceItem { Id = "space_personal", Name = "Personal" });
        await store.UpsertSyncRouteAsync(new SyncRouteInfo
        {
            Id = "route_todoist_label_routing",
            Name = "Todoist label rules",
            SourceConnectionId = "todoist_default",
            IsEnabled = true,
            SettingsJson = """
                {
                  "unlabeledRoute": {
                    "id": "todoist_rule_no_labels",
                    "spaceId": "space_personal",
                    "postImport": { "moveToProjectId": "personal_project" }
                  }
                }
                """,
        });
        var provider = new FakeProvider();
        var engine = new TaskSyncEngine(store);

        await engine.SyncAsync(provider);

        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, spaceId: "space_personal"));
        var routes = await store.GetSyncRoutesAsync();
        var action = ProviderSourceRoutingPolicy
            .FromRoutes(routes, "todoist_default", IntegrationIds.Todoist)
            .Match(source)
            .PostImportAction;
        Assert.Equal("space_personal", source.SuggestedSpaceId);
        Assert.NotNull(action);
        Assert.Equal("personal_project", action.MoveToProjectId);
    }

    [Fact]
    public async Task Sync_applies_todoist_post_import_filing_for_recurring_tasks()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertSpaceAsync(new SpaceItem { Id = "space_personal", Name = "Personal" });
        await store.UpsertSyncRouteAsync(new SyncRouteInfo
        {
            Id = "route_todoist_label_routing",
            Name = "Todoist label rules",
            SourceConnectionId = "todoist_default",
            IsEnabled = true,
            SettingsJson = """
                {
                  "unlabeledRoute": {
                    "id": "todoist_rule_no_labels",
                    "spaceId": "space_personal",
                    "postImport": { "moveToProjectId": "personal_project" }
                  }
                }
                """,
        });
        var provider = new FakeProvider
        {
            PlannedOn = new DateOnly(2026, 7, 9),
            RecurrenceRule = "every day",
        };
        var engine = new TaskSyncEngine(store);

        var result = await engine.SyncAsync(provider);

        var task = Assert.Single(await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All }));
        var move = Assert.Single(provider.ProjectMoves);
        Assert.True(result.Success);
        Assert.Equal(TaskItemStatus.Someday, task.Status);
        Assert.Equal(("remote_1", "personal_project"), move);
    }

    [Fact]
    public async Task Sync_does_not_apply_todoist_post_import_filing_for_normal_waiting_source_items()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertSyncRouteAsync(new SyncRouteInfo
        {
            Id = "route_todoist_label_routing",
            Name = "Todoist label rules",
            SourceConnectionId = "todoist_default",
            IsEnabled = true,
            SettingsJson = """
                {
                  "unlabeledRoute": {
                    "id": "todoist_rule_no_labels",
                    "postImport": { "moveToProjectId": "personal_project" }
                  }
                }
                """,
        });
        var provider = new FakeProvider();
        var engine = new TaskSyncEngine(store);

        var result = await engine.SyncAsync(provider);

        Assert.True(result.Success);
        Assert.Empty(await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All }));
        Assert.Empty(provider.ProjectMoves);
    }

    [Fact]
    public async Task Sync_skips_todoist_post_import_filing_when_recurring_task_is_already_in_target_project()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertSyncRouteAsync(new SyncRouteInfo
        {
            Id = "route_todoist_label_routing",
            Name = "Todoist label rules",
            SourceConnectionId = "todoist_default",
            IsEnabled = true,
            SettingsJson = """
                {
                  "unlabeledRoute": {
                    "id": "todoist_rule_no_labels",
                    "postImport": { "moveToProjectId": "personal_project" }
                  }
                }
                """,
        });
        var provider = new FakeProvider
        {
            PlannedOn = new DateOnly(2026, 7, 9),
            ProjectId = "todoist_personal_project",
            RecurrenceRule = "every day",
        };
        var engine = new TaskSyncEngine(store);

        var result = await engine.SyncAsync(provider);

        Assert.True(result.Success);
        Assert.Empty(provider.ProjectMoves);
    }

    [Fact]
    public async Task Sync_does_not_repeat_todoist_post_import_filing_for_existing_recurring_tasks()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertSyncRouteAsync(new SyncRouteInfo
        {
            Id = "route_todoist_label_routing",
            Name = "Todoist label rules",
            SourceConnectionId = "todoist_default",
            IsEnabled = true,
            SettingsJson = """
                {
                  "unlabeledRoute": {
                    "id": "todoist_rule_no_labels",
                    "postImport": { "moveToProjectId": "personal_project" }
                  }
                }
                """,
        });
        var provider = new FakeProvider
        {
            PlannedOn = new DateOnly(2026, 7, 9),
            RecurrenceRule = "every day",
        };
        var engine = new TaskSyncEngine(store);

        var firstSync = await engine.SyncAsync(provider);
        provider.ProjectId = "todoist_other_project";
        var secondSync = await engine.SyncAsync(provider);

        var move = Assert.Single(provider.ProjectMoves);
        Assert.True(firstSync.Success);
        Assert.True(secondSync.Success);
        Assert.Equal(("remote_1", "personal_project"), move);
        Assert.Equal("todoist_other_project", provider.ProjectId);
    }

    [Fact]
    public async Task Sync_retries_todoist_post_import_filing_after_transient_move_failure()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertSyncRouteAsync(new SyncRouteInfo
        {
            Id = "route_todoist_label_routing",
            Name = "Todoist label rules",
            SourceConnectionId = "todoist_default",
            IsEnabled = true,
            SettingsJson = """
                {
                  "unlabeledRoute": {
                    "id": "todoist_rule_no_labels",
                    "postImport": { "moveToProjectId": "personal_project" }
                  }
                }
                """,
        });
        var provider = new FakeProvider
        {
            PlannedOn = new DateOnly(2026, 7, 9),
            RecurrenceRule = "every day",
            ThrowOnMove = true,
        };
        var engine = new TaskSyncEngine(store);

        var failedSync = await engine.SyncAsync(provider);
        provider.ThrowOnMove = false;
        var retrySync = await engine.SyncAsync(provider);

        var task = Assert.Single(await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All }));
        var move = Assert.Single(provider.ProjectMoves);
        Assert.False(failedSync.Success);
        Assert.True(retrySync.Success);
        Assert.NotNull(task);
        Assert.Equal(("remote_1", "personal_project"), move);
    }

    [Fact]
    public async Task Sync_prefers_todoist_label_route_over_unlabeled_route()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertSpaceAsync(new SpaceItem { Id = "space_work", Name = "Work" });
        await store.UpsertSpaceAsync(new SpaceItem { Id = "space_personal", Name = "Personal" });
        await store.UpsertSyncRouteAsync(new SyncRouteInfo
        {
            Id = "route_todoist_label_routing",
            Name = "Todoist label rules",
            SourceConnectionId = "todoist_default",
            IsEnabled = true,
            SettingsJson = """
                {
                  "labelRoutes": [
                    { "labels": ["work"], "spaceId": "space_work" }
                  ],
                  "unlabeledRoute": {
                    "id": "todoist_rule_no_labels",
                    "spaceId": "space_personal"
                  }
                }
                """,
        });
        var provider = new FakeProvider
        {
            Labels =
            [
                new LabelItem
                {
                    Id = "todoist_label_work",
                    IntegrationId = IntegrationIds.Todoist,
                    Name = "work",
                },
            ],
        };
        var engine = new TaskSyncEngine(store);

        await engine.SyncAsync(provider);

        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, spaceId: "space_work"));
        Assert.Equal("space_work", source.SuggestedSpaceId);
    }

    [Fact]
    public async Task Sync_stores_provider_projects_and_labels_for_rule_pickers()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var provider = new FakeProvider
        {
            Projects =
            [
                new ProjectItem
                {
                    Id = "todoist_project_inbox",
                    ExternalId = "project_inbox",
                    IntegrationId = IntegrationIds.Todoist,
                    Name = "Inbox",
                },
            ],
            SnapshotLabels =
            [
                new LabelItem
                {
                    Id = "todoist_label_home",
                    ExternalId = "home",
                    IntegrationId = IntegrationIds.Todoist,
                    Name = "home",
                },
            ],
        };
        var engine = new TaskSyncEngine(store);

        var result = await engine.SyncAsync(provider);

        var project = Assert.Single(await store.GetProviderProjectsAsync(IntegrationIds.Todoist));
        var label = Assert.Single(await store.GetProviderLabelsAsync(IntegrationIds.Todoist));
        Assert.Equal(1, result.ProjectsSynced);
        Assert.Equal(1, result.LabelsSynced);
        Assert.Equal("todoist_default", project.ProviderConnectionId);
        Assert.Equal("todoist_default", label.ProviderConnectionId);
        Assert.DoesNotContain(await store.GetProjectsAsync(), project => project.IntegrationId == IntegrationIds.Todoist);
        Assert.DoesNotContain(await store.GetLabelsAsync(), label => label.IntegrationId == IntegrationIds.Todoist);
    }

    [Fact]
    public async Task Sync_preserves_provider_tasks_missing_from_snapshot_by_default()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "todoist_orphan",
            ExternalId = "orphan",
            IntegrationId = IntegrationIds.Todoist,
            Title = "Local provider task",
        });
        var engine = new TaskSyncEngine(store);

        var result = await engine.SyncAsync(new EmptyProvider());

        Assert.True(result.Success);
        Assert.Equal(0, result.TasksDeleted);
        Assert.NotNull(await store.GetTaskAsync("todoist_orphan"));
        Assert.Empty(await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All }));
    }

    [Fact]
    public async Task Sync_stores_provider_parent_reference_for_subtasks()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var provider = new FakeProvider
        {
            IncludeChildTask = true,
        };
        var engine = new TaskSyncEngine(store);

        var result = await engine.SyncAsync(provider);

        var sources = await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true);
        var childSource = Assert.Single(sources, source => source.ExternalId == "remote_child");
        Assert.True(result.Success);
        Assert.Equal("remote_1", childSource.ParentExternalId);
    }

    [Fact]
    public async Task Sync_refreshes_adopted_wrapper_provider_fields_without_overwriting_openza_fields()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertProjectAsync(new ProjectItem
        {
            Id = "proj_local",
            IntegrationId = IntegrationIds.Local,
            Name = "Local project",
        });
        var provider = new FakeProvider { Title = "Remote task", Description = "Remote description" };
        var engine = new TaskSyncEngine(store);

        var firstSync = await engine.SyncAsync(provider);
        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist));
        var adopted = await store.AdoptProviderSourceItemAsync(source.Id);
        Assert.True(firstSync.Success);
        Assert.NotNull(adopted);

        var localCreatedAt = adopted.CreatedAt;
        await store.UpsertTaskAsync(adopted with
        {
            Title = "Old title",
            ProjectId = "proj_local",
            Priority = 1,
            Status = TaskItemStatus.Waiting,
            Notes = "Local note",
            PlannedOn = new DateOnly(2026, 5, 13),
            DeadlineOn = new DateOnly(2026, 5, 14),
            ScheduledStart = new DateTimeOffset(2026, 5, 13, 9, 0, 0, 0, TimeSpan.Zero),
            ScheduledEnd = new DateTimeOffset(2026, 5, 13, 10, 0, 0, 0, TimeSpan.Zero),
            DurationMinutes = 60,
            RecurrenceRule = "FREQ=WEEKLY;BYDAY=WE",
            LocalMetadataJson = """{"focus":"deep"}""",
        });

        provider.Title = "Remote task updated";
        provider.Description = "Remote description updated";
        provider.PlannedOn = new DateOnly(2026, 5, 15);
        var result = await engine.SyncAsync(provider);

        var task = await store.GetTaskAsync(adopted.Id);
        Assert.True(result.Success);
        Assert.Equal(1, result.TasksUpdated);
        Assert.NotNull(task);
        Assert.Equal("Remote task updated", task.Title);
        Assert.Equal("Remote task updated", task.SourceTitle);
        Assert.Null(task.Description);
        Assert.Equal("Remote description updated", task.SourceDescription);
        Assert.Equal("proj_local", task.ProjectId);
        Assert.Equal(1, task.Priority);
        Assert.Equal(TaskItemStatus.Waiting, task.Status);
        Assert.Equal("Local note", task.Notes);
        Assert.Equal(new DateOnly(2026, 5, 15), task.PlannedOn);
        Assert.Equal(new DateOnly(2026, 5, 14), task.DeadlineOn);
        Assert.Equal(new DateTimeOffset(2026, 5, 13, 9, 0, 0, 0, TimeSpan.Zero), task.ScheduledStart);
        Assert.Equal(new DateTimeOffset(2026, 5, 13, 10, 0, 0, 0, TimeSpan.Zero), task.ScheduledEnd);
        Assert.Equal(60, task.DurationMinutes);
        Assert.Equal("FREQ=WEEKLY;BYDAY=WE", task.RecurrenceRule);
        Assert.Equal("""{"focus":"deep"}""", task.LocalMetadataJson);
        Assert.Equal(localCreatedAt.ToUnixTimeSeconds(), task.CreatedAt.ToUnixTimeSeconds());
        Assert.Equal(IntegrationIds.Local, task.IntegrationId);
        Assert.Equal(IntegrationIds.Todoist, task.SourceIntegrationId);
        Assert.Equal("remote_1", task.SourceExternalId);
    }

    [Fact]
    public async Task Sync_detaches_adopted_source_item_missing_from_provider_snapshot()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var engine = new TaskSyncEngine(store);

        var firstSync = await engine.SyncAsync(new FakeProvider());
        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist));
        var adopted = await store.AdoptProviderSourceItemAsync(source.Id);
        Assert.True(firstSync.Success);
        Assert.NotNull(adopted);

        var secondSync = await engine.SyncAsync(new EmptyProvider());

        var detached = await store.GetTaskAsync(adopted.Id);
        Assert.True(secondSync.Success);
        Assert.NotNull(detached);
        Assert.False(detached.HasProviderSource);
        Assert.Empty(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true, includeIgnored: true));

        await store.DeleteTaskAsync(adopted.Id);
        Assert.Null(await store.GetTaskAsync(adopted.Id));
    }

    [Fact]
    public async Task Sync_relinks_adopted_source_item_when_provider_task_returns()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var engine = new TaskSyncEngine(store);

        var firstSync = await engine.SyncAsync(new FakeProvider());
        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist));
        var adopted = await store.AdoptProviderSourceItemAsync(source.Id);
        Assert.True(firstSync.Success);
        Assert.NotNull(adopted);

        var detachedSync = await engine.SyncAsync(new EmptyProvider());
        var detached = await store.GetTaskAsync(adopted.Id);
        Assert.True(detachedSync.Success);
        Assert.NotNull(detached);
        Assert.False(detached.HasProviderSource);
        Assert.Equal("Remote task", detached.Title);

        await new TaskApplicationService(store).UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = adopted.Id,
            Title = OptionalValue<string?>.Set("Detached local title"),
        });
        Assert.Equal("Detached local title", (await store.GetTaskAsync(adopted.Id))!.Title);

        var returningProvider = new FakeProvider { Title = "Provider title after relink" };
        var restoredSync = await engine.SyncAsync(returningProvider);
        var relinked = await store.GetTaskAsync(adopted.Id);
        var sourceAfterRestore = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true));
        Assert.True(restoredSync.Success);
        Assert.NotNull(relinked);
        Assert.Equal(adopted.Id, relinked.Id);
        Assert.Equal("Provider title after relink", relinked.Title);
        Assert.Equal("Provider title after relink", relinked.SourceTitle);
        Assert.True(relinked.HasProviderSource);
        Assert.Equal(ProviderSourceAdoptionStates.Adopted, sourceAfterRestore.AdoptionState);
        Assert.Equal(adopted.Id, sourceAfterRestore.AdoptedTaskId);
        Assert.Single(await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All }));

        returningProvider.Title = "Provider title after subsequent refresh";
        Assert.True((await engine.SyncAsync(returningProvider)).Success);
        var refreshed = await store.GetTaskAsync(adopted.Id);
        Assert.Equal("Provider title after subsequent refresh", refreshed!.Title);
        Assert.Equal("Provider title after subsequent refresh", refreshed.SourceTitle);
    }

    [Fact]
    public async Task Sync_removes_not_adopted_source_item_missing_from_provider_snapshot()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var engine = new TaskSyncEngine(store);

        var firstSync = await engine.SyncAsync(new FakeProvider());
        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist));
        Assert.True(firstSync.Success);
        Assert.Equal(ProviderSourceAdoptionStates.NotAdopted, source.AdoptionState);

        var secondSync = await engine.SyncAsync(new EmptyProvider());

        Assert.True(secondSync.Success);
        Assert.Equal(1, secondSync.TasksDeleted);
        Assert.Empty(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true, includeIgnored: true));
        Assert.Empty(await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All }));
    }

    [Fact]
    public async Task Sync_marks_adopted_provider_task_completed_from_completed_snapshot()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var provider = new FakeProvider();
        var engine = new TaskSyncEngine(store);

        var firstSync = await engine.SyncAsync(provider);
        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist));
        var adopted = await store.AdoptProviderSourceItemAsync(source.Id);
        Assert.True(firstSync.Success);
        Assert.NotNull(adopted);

        provider.IncludeActiveTask = false;
        provider.IncludeCompletedTask = true;
        var secondSync = await engine.SyncAsync(provider);

        var completed = await store.GetTaskAsync(adopted.Id);
        var sourceAfterSync = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true));
        Assert.True(secondSync.Success);
        Assert.NotNull(completed);
        Assert.True(completed.HasProviderSource);
        Assert.Equal(TaskCompletionState.Completed, completed.CompletionState);
        Assert.NotNull(completed.CompletedAt);
        Assert.Equal(TaskCompletionState.Completed, sourceAfterSync.CompletionState);
        Assert.Equal(ProviderSourceAdoptionStates.Adopted, sourceAfterSync.AdoptionState);
    }

    [Fact]
    public async Task Sync_keeps_completed_snapshot_match_linked()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var provider = new FakeProvider();
        var engine = new TaskSyncEngine(store);

        var firstSync = await engine.SyncAsync(provider);
        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist));
        var adopted = await store.AdoptProviderSourceItemAsync(source.Id);
        Assert.True(firstSync.Success);
        Assert.NotNull(adopted);

        provider.IncludeActiveTask = false;
        provider.IncludeCompletedTask = true;
        var secondSync = await engine.SyncAsync(provider);

        var completed = await store.GetTaskAsync(adopted.Id);
        var sourceAfterSync = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true, includeIgnored: true));
        Assert.True(secondSync.Success);
        Assert.NotNull(completed);
        Assert.True(completed.HasProviderSource);
        Assert.Equal(TaskCompletionState.Completed, completed.CompletionState);
        Assert.Equal(TaskCompletionState.Completed, sourceAfterSync.CompletionState);
        Assert.Equal(ProviderSourceAdoptionStates.Adopted, sourceAfterSync.AdoptionState);
        Assert.Equal(adopted.Id, sourceAfterSync.AdoptedTaskId);
    }

    [Fact]
    public async Task Sync_ignores_unknown_provider_task_from_completed_snapshot()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var provider = new FakeProvider
        {
            IncludeActiveTask = false,
            IncludeCompletedTask = true,
        };
        var engine = new TaskSyncEngine(store);

        var result = await engine.SyncAsync(provider);

        Assert.True(result.Success);
        Assert.Empty(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true, includeIgnored: true));
        Assert.Empty(await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All }));
    }

    [Fact]
    public async Task Sync_preserves_ignored_source_item_missing_from_provider_snapshot()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var engine = new TaskSyncEngine(store);

        var firstSync = await engine.SyncAsync(new FakeProvider());
        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist));
        var skipped = await store.SkipProviderSourceItemAsync(source.Id);
        Assert.True(firstSync.Success);
        Assert.True(skipped);

        var emptySync = await engine.SyncAsync(new EmptyProvider());
        var ignoredAfterEmptySync = Assert.Single(await store.GetProviderSourceItemsAsync(
            IntegrationIds.Todoist,
            includeIgnored: true));
        var returnedSync = await engine.SyncAsync(new FakeProvider());
        var ignoredAfterReturnedSync = Assert.Single(await store.GetProviderSourceItemsAsync(
            IntegrationIds.Todoist,
            includeIgnored: true));
        var intake = await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist);

        Assert.True(emptySync.Success);
        Assert.Equal(ProviderSourceAdoptionStates.Ignored, ignoredAfterEmptySync.AdoptionState);
        Assert.True(returnedSync.Success);
        Assert.Equal(ProviderSourceAdoptionStates.Ignored, ignoredAfterReturnedSync.AdoptionState);
        Assert.Empty(intake);
    }

    [Fact]
    public async Task Sync_reopens_completed_recurring_provider_task_with_next_source_date()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var provider = new FakeProvider
        {
            Title = "Synthetic recurring task",
            PlannedOn = new DateOnly(2026, 6, 6),
            RecurrenceRule = "every 6th",
        };
        var engine = new TaskSyncEngine(store);

        var firstSync = await engine.SyncAsync(provider);
        var task = Assert.Single(await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All }));
        await store.QueueCompletionAsync(new PendingCompletion
        {
            Id = "completion_recurring",
            TaskId = task.Id,
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = task.SourceProviderTaskId!,
            Completed = true,
            CompletedAt = DateTimeOffset.UtcNow,
        });
        await store.CompleteTaskAsync(task.Id);

        Assert.Equal(1, await engine.SyncPendingCompletionsAsync(provider));
        await WaitUntilUnixSecondAfterAsync(DateTimeOffset.UtcNow);
        provider.PlannedOn = new DateOnly(2026, 7, 6);
        var secondSync = await engine.SyncAsync(provider);

        var refreshed = await store.GetTaskAsync(task.Id);
        Assert.True(firstSync.Success);
        Assert.True(secondSync.Success);
        Assert.NotNull(refreshed);
        Assert.Equal(1, provider.CompletedCalls);
        Assert.Equal(TaskCompletionState.Open, refreshed.CompletionState);
        Assert.Null(refreshed.CompletedAt);
        Assert.Equal(new DateOnly(2026, 7, 6), refreshed.PlannedOn);
        Assert.Equal(new DateOnly(2026, 7, 6), refreshed.SourcePlannedOn);
        Assert.Equal("every 6th", refreshed.SourceRecurrenceRule);
        Assert.Null(refreshed.RecurrenceRule);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sync_reopens_task_completed_only_in_provider_without_cloud_confirmation(bool storeCompletedAtAsUnixMilliseconds)
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var provider = new FakeProvider { Title = "Synthetic provider-only task", RecurrenceRule = "daily" };
        var engine = new TaskSyncEngine(store);
        Assert.True((await engine.SyncAsync(provider)).Success);
        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist));
        var task = await store.AdoptProviderSourceItemAsync(source.Id);
        Assert.NotNull(task);
        await using (var connection = new SqliteConnection($"Data Source={Path.Combine(_directory, "openza_tasks.db")}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO personal_cloud_provider_sources(instance_id,task_id,source_json) VALUES('cloud_instance',@task_id,'{}')";
            command.Parameters.AddWithValue("@task_id", task!.Id);
            await command.ExecuteNonQueryAsync();
        }

        provider.IncludeActiveTask = false;
        provider.IncludeCompletedTask = true;
        Assert.True((await engine.SyncAsync(provider)).Success);
        Assert.Equal(TaskCompletionState.Completed, (await store.GetTaskAsync(task!.Id))!.CompletionState);

        var storedCompletionAt = (await store.GetTaskAsync(task.Id))!.CompletedAt!.Value;
        var completedAtValue = storeCompletedAtAsUnixMilliseconds
            ? storedCompletionAt.ToUnixTimeMilliseconds()
            : storedCompletionAt.ToUnixTimeSeconds();
        await using (var connection = new SqliteConnection($"Data Source={Path.Combine(_directory, "openza_tasks.db")}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE tasks SET completed_at=@completed_at WHERE id=@task_id";
            command.Parameters.AddWithValue("@completed_at", completedAtValue);
            command.Parameters.AddWithValue("@task_id", task.Id);
            await command.ExecuteNonQueryAsync();
        }

        await WaitUntilUnixSecondAfterAsync(storedCompletionAt);
        provider.IncludeActiveTask = true;
        provider.IncludeCompletedTask = false;
        provider.PlannedOn = new DateOnly(2026, 12, 27);
        Assert.True((await engine.SyncAsync(provider)).Success);

        var refreshed = (await store.GetTaskAsync(task.Id))!;
        Assert.Equal(TaskCompletionState.Open, refreshed.CompletionState);
        Assert.Null(refreshed.CompletedAt);
        Assert.Equal(new DateOnly(2026, 12, 27), refreshed.PlannedOn);
        Assert.Equal(0, provider.CompletedCalls);
        Assert.Equal(0, await ScalarIntAsync("SELECT count(*) FROM personal_cloud_provider_commands WHERE task_id=@task_id", task.Id));
        Assert.Equal(1, await ScalarIntAsync("SELECT count(*) FROM personal_cloud_provider_observed_reopens WHERE task_id=@task_id", task.Id));
    }

    [Fact]
    public async Task Sync_reopens_cloud_linked_task_completed_only_in_provider()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var provider = new FakeProvider { Title = "Synthetic cloud-linked provider task", RecurrenceRule = "weekly" };
        var engine = new TaskSyncEngine(store);
        Assert.True((await engine.SyncAsync(provider)).Success);
        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist));
        var task = await store.AdoptProviderSourceItemAsync(source.Id);
        Assert.NotNull(task);
        await using (var connection = new SqliteConnection($"Data Source={Path.Combine(_directory, "openza_tasks.db")}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO personal_cloud_provider_sources(instance_id,task_id,source_json) VALUES('cloud_instance',@task_id,'{}')";
            command.Parameters.AddWithValue("@task_id", task!.Id);
            await command.ExecuteNonQueryAsync();
        }

        provider.IncludeActiveTask = false;
        provider.IncludeCompletedTask = true;
        Assert.True((await engine.SyncAsync(provider)).Success);
        Assert.Equal(TaskCompletionState.Completed, (await store.GetTaskAsync(task!.Id))!.CompletionState);

        var completedAt = (await store.GetTaskAsync(task.Id))!.CompletedAt!.Value;
        await WaitUntilUnixSecondAfterAsync(completedAt);
        provider.IncludeActiveTask = true;
        provider.IncludeCompletedTask = false;
        provider.PlannedOn = new DateOnly(2026, 12, 27);
        Assert.True((await engine.SyncAsync(provider)).Success);

        var refreshed = (await store.GetTaskAsync(task.Id))!;
        Assert.Equal(TaskCompletionState.Open, refreshed.CompletionState);
        Assert.Null(refreshed.CompletedAt);
        Assert.Equal(new DateOnly(2026, 12, 27), refreshed.PlannedOn);
        Assert.Equal(0, provider.CompletedCalls);
        Assert.Equal(0, await ScalarIntAsync("SELECT count(*) FROM personal_cloud_provider_commands WHERE task_id=@task_id", task.Id));
        Assert.Equal(1, await ScalarIntAsync("SELECT count(*) FROM personal_cloud_provider_observed_reopens WHERE task_id=@task_id", task.Id));
    }

    [Fact]
    public async Task Sync_keeps_open_task_open_while_a_cloud_reopen_is_pending_without_local_intent()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var provider = new FakeProvider { Title = "Synthetic pending cloud reopen" };
        var engine = new TaskSyncEngine(store);
        Assert.True((await engine.SyncAsync(provider)).Success);
        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist));
        var task = await store.AdoptProviderSourceItemAsync(source.Id);
        Assert.NotNull(task);
        await store.UpsertTaskAsync(task! with { CompletionState = TaskCompletionState.Open, CompletedAt = null });

        await using (var connection = new SqliteConnection($"Data Source={Path.Combine(_directory, "openza_tasks.db")}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO personal_cloud_provider_sources(instance_id,task_id,source_json)
                VALUES('cloud_instance',@task_id,'{}');
                INSERT INTO personal_cloud_provider_commands(instance_id,task_id,requested_seq,command,state)
                VALUES('cloud_instance',@task_id,901,'reopen','pending_desktop');
                """;
            command.Parameters.AddWithValue("@task_id", task!.Id);
            await command.ExecuteNonQueryAsync();
        }

        provider.IncludeActiveTask = false;
        provider.IncludeCompletedTask = true;
        Assert.True((await engine.SyncAsync(provider)).Success);

        var refreshed = (await store.GetTaskAsync(task!.Id))!;
        Assert.Equal(TaskCompletionState.Open, refreshed.CompletionState);
        Assert.Null(refreshed.CompletedAt);
        Assert.Equal(0, await ScalarIntAsync("SELECT count(*) FROM personal_cloud_outbox WHERE entity_id=@task_id AND operation IN ('task.complete','task.reopen')", task.Id));
    }

    [Fact]
    public async Task Sync_reopens_personal_cloud_completed_recurring_task_when_provider_advances()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var provider = new FakeProvider
        {
            Title = "Synthetic recurring task",
            PlannedOn = new DateOnly(2026, 11, 26),
            RecurrenceRule = "every month",
        };
        var engine = new TaskSyncEngine(store);

        var firstSync = await engine.SyncAsync(provider);
        var source = Assert.Single(await store.GetProviderSourceItemsAsync(
            IntegrationIds.Todoist, includeAdopted: true));
        var adopted = await store.AdoptProviderSourceItemAsync(source.Id);
        Assert.True(firstSync.Success);
        Assert.NotNull(adopted);

        await store.CompleteTaskWithPersonalCloudIntentAsync(
            adopted.Id,
            new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero),
            baseEntityVersion: 1,
            instanceId: "cloud_instance",
            deviceId: "desktop_test");

        await using (var connection = new SqliteConnection($"Data Source={Path.Combine(_directory, "openza_tasks.db")}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            var confirmedAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            command.CommandText = """
                UPDATE personal_cloud_outbox
                SET acknowledged_at=@confirmed_at,server_change_seq=NULL
                WHERE entity_id=@task_id AND operation='task.complete';
                INSERT INTO personal_cloud_provider_sources(instance_id,task_id,source_json)
                VALUES ('cloud_instance',@task_id,'{}');
                INSERT INTO personal_cloud_entity_versions(instance_id,product,entity_id,entity_version,updated_at)
                VALUES ('cloud_instance','tasks',@task_id,2,@confirmed_at);
                INSERT INTO personal_cloud_provider_commands
                    (instance_id, task_id, requested_seq, command, state)
                VALUES ('cloud_instance', @task_id, 2, 'complete', 'confirmed');
                INSERT INTO personal_cloud_outbox
                    (mutation_id,product,instance_id,device_id,device_sequence,operation,entity_id,canonical_json,canonical_hash,created_at,acknowledged_at)
                VALUES ('mutation_result','tasks','cloud_instance','desktop_test',2,'externalCommand.confirm',@task_id,@confirm_json,@hash,@confirmed_at,@confirmed_at);
                """;
            command.Parameters.AddWithValue("@task_id", adopted.Id);
            command.Parameters.AddWithValue("@confirmed_at", confirmedAt.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("@confirm_json", JsonSerializer.Serialize(new
            {
                payload = new { requestedChangeSeq = 2, resolvedAt = confirmedAt.ToString("O") },
            }));
            command.Parameters.AddWithValue("@hash", new string('a', 64));
            await command.ExecuteNonQueryAsync();
            Assert.Equal(0, await ScalarIntAsync("SELECT count(*) FROM provider_completion_confirmations WHERE task_id=@task_id", adopted.Id));
        }

        provider.PlannedOn = new DateOnly(2026, 12, 26);
        var secondSync = await engine.SyncAsync(provider);

        var refreshed = await store.GetTaskAsync(adopted.Id);
        var refreshedSource = Assert.Single(await store.GetProviderSourceItemsAsync(
            IntegrationIds.Todoist, includeAdopted: true));
        Assert.True(secondSync.Success);
        Assert.NotNull(refreshed);
        Assert.Equal(TaskCompletionState.Open, refreshedSource.CompletionState);
        Assert.Equal(new DateOnly(2026, 12, 26), refreshedSource.PlannedOn);
        Assert.Equal(new DateOnly(2026, 12, 26), refreshed.PlannedOn);
        Assert.Equal(
            (TaskCompletionState.Open, (DateTimeOffset?)null),
            (refreshed!.CompletionState, refreshed.CompletedAt));
        Assert.Equal(1, await ScalarIntAsync("SELECT count(*) FROM personal_cloud_provider_observed_reopens WHERE instance_id='cloud_instance' AND task_id=@task_id", adopted.Id));
        Assert.Equal(1, await ScalarIntAsync("SELECT count(*) FROM personal_cloud_provider_commands WHERE instance_id='cloud_instance' AND task_id=@task_id", adopted.Id));
        await store.PrepareProviderObservedReopensAsync("cloud_instance", "desktop_test", "artifact-v1");
        await store.PrepareProviderObservedReopensAsync("cloud_instance", "desktop_test", "artifact-v1");
        Assert.Equal(1, (await store.GetPendingPersonalCloudOutboxAsync("cloud_instance", "desktop_test")).Count(entry => entry.Operation == "task.providerObservedReopen"));
    }

    [Fact]
    public async Task Sync_reopens_confirmed_linked_nonrepeating_task_from_fresh_provider_read()
    {
        var (store, provider, task, _) = await CreateConfirmedCloudTaskAsync("Synthetic one-off task", repeating: false);
        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true));
        await store.UpsertProviderSourceItemAsync(source with { CompletionState = TaskCompletionState.Open, LastSeenAt = DateTimeOffset.UtcNow });
        Assert.Equal(TaskCompletionState.Open, (await store.GetTaskAsync(task.Id))!.CompletionState);
        Assert.Equal(0, provider.CompletedCalls);
    }

    [Fact]
    public async Task Sync_keeps_completed_task_when_provider_open_read_predates_confirmation()
    {
        var (store, _, task, confirmedAt) = await CreateConfirmedCloudTaskAsync("Synthetic stale task", repeating: false);
        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true));
        await store.UpsertProviderSourceItemAsync(source with { CompletionState = TaskCompletionState.Open, LastSeenAt = confirmedAt.AddSeconds(-1) });
        Assert.Equal(TaskCompletionState.Completed, (await store.GetTaskAsync(task.Id))!.CompletionState);
        Assert.Equal(0, await ScalarIntAsync("SELECT count(*) FROM personal_cloud_provider_observed_reopens WHERE task_id=@task_id", task.Id));
    }

    [Fact]
    public async Task Sync_requires_provider_open_read_strictly_after_completion_confirmation()
    {
        var (store, _, task, confirmedAt) = await CreateConfirmedCloudTaskAsync("Synthetic boundary task", repeating: false);
        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true));
        await store.UpsertProviderSourceItemAsync(source with { CompletionState = TaskCompletionState.Open, LastSeenAt = confirmedAt });
        Assert.Equal(TaskCompletionState.Completed, (await store.GetTaskAsync(task.Id))!.CompletionState);

        await store.UpsertProviderSourceItemAsync(source with { CompletionState = TaskCompletionState.Open, LastSeenAt = confirmedAt.AddMilliseconds(1) });
        Assert.Equal(TaskCompletionState.Open, (await store.GetTaskAsync(task.Id))!.CompletionState);
        Assert.Equal(1, await ScalarIntAsync("SELECT count(*) FROM personal_cloud_provider_observed_reopens WHERE task_id=@task_id", task.Id));
    }

    [Fact]
    public async Task Synthetic_five_fresh_repeating_observations_reopen_and_fourteen_stale_one_offs_stay_completed()
    {
        var reopened = 0;
        var retainedCompleted = 0;
        for (var index = 0; index < 19; index++)
        {
            var isRepeating = index < 5;
            var (store, _, task, confirmedAt) = await CreateConfirmedCloudTaskAsync(
                $"Synthetic freshness split {index}", isRepeating,
                databaseFileName: $"synthetic_freshness_split_{index:D2}.db");
            var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true));
            await store.UpsertProviderSourceItemAsync(source with
            {
                CompletionState = TaskCompletionState.Open,
                LastSeenAt = isRepeating ? confirmedAt.AddSeconds(1) : confirmedAt.AddSeconds(-1),
            });

            var refreshed = await store.GetTaskAsync(task.Id);
            if (isRepeating)
            {
                Assert.Equal(TaskCompletionState.Open, refreshed!.CompletionState);
                reopened++;
            }
            else
            {
                Assert.Equal(TaskCompletionState.Completed, refreshed!.CompletionState);
                retainedCompleted++;
            }
        }

        Assert.Equal(5, reopened);
        Assert.Equal(14, retainedCompleted);
    }

    [Fact]
    public async Task Later_legacy_completion_intent_without_exact_change_sequence_keeps_task_completed()
    {
        var (store, _, task, confirmedAt) = await CreateConfirmedCloudTaskAsync(
            "Synthetic historical confirmation task", repeating: false, legacyConfirmation: true);
        await using (var connection = new SqliteConnection($"Data Source={Path.Combine(_directory, "openza_tasks.db")}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO personal_cloud_outbox
                    (mutation_id,product,instance_id,device_id,device_sequence,operation,entity_id,canonical_json,canonical_hash,created_at,acknowledged_at,server_change_seq)
                VALUES ('mutation_later_completion','tasks','cloud_instance','desktop_test',3,'task.complete',@task_id,'{}',@hash,@at,@at,NULL)
                """;
            command.Parameters.AddWithValue("@task_id", task.Id);
            command.Parameters.AddWithValue("@hash", new string('b', 64));
            command.Parameters.AddWithValue("@at", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            await command.ExecuteNonQueryAsync();
        }

        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true));
        await store.UpsertProviderSourceItemAsync(source with
        {
            CompletionState = TaskCompletionState.Open,
            LastSeenAt = confirmedAt.AddSeconds(1),
        });

        Assert.Equal(TaskCompletionState.Completed, (await store.GetTaskAsync(task.Id))!.CompletionState);
        Assert.Equal(0, await ScalarIntAsync("SELECT count(*) FROM personal_cloud_provider_observed_reopens WHERE task_id=@task_id", task.Id));
    }

    [Fact]
    public async Task Acknowledged_recompletion_without_its_pulled_command_keeps_task_completed()
    {
        var (store, provider, task, confirmedAt) = await CreateConfirmedCloudTaskAsync(
            "Synthetic acknowledged re-completion", repeating: true);
        await using (var connection = new SqliteConnection($"Data Source={Path.Combine(_directory, "openza_tasks.db")}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO personal_cloud_outbox
                    (mutation_id,product,instance_id,device_id,device_sequence,operation,entity_id,canonical_json,canonical_hash,created_at,acknowledged_at,server_change_seq)
                VALUES('mutation_acknowledged_recompletion','tasks','cloud_instance','desktop_test',3,'task.complete',@task_id,'{}',@hash,@acknowledged_at,@acknowledged_at,3);
                UPDATE personal_cloud_device_state SET next_device_sequence=4
                  WHERE instance_id='cloud_instance' AND device_id='desktop_test';
                """;
            command.Parameters.AddWithValue("@task_id", task.Id);
            command.Parameters.AddWithValue("@hash", new string('e', 64));
            command.Parameters.AddWithValue("@acknowledged_at", confirmedAt.AddSeconds(1).ToUnixTimeMilliseconds());
            await command.ExecuteNonQueryAsync();
        }

        provider.IncludeActiveTask = true;
        provider.IncludeCompletedTask = false;
        Assert.True((await new TaskSyncEngine(store).SyncAsync(provider)).Success);

        Assert.Equal(TaskCompletionState.Completed, (await store.GetTaskAsync(task.Id))!.CompletionState);
        Assert.Equal(0, await ScalarIntAsync("SELECT count(*) FROM personal_cloud_provider_observed_reopens WHERE task_id=@task_id", task.Id));
        Assert.Equal(1, await ScalarIntAsync("SELECT count(*) FROM personal_cloud_provider_commands WHERE task_id=@task_id AND command='complete' AND requested_seq=1 AND state='confirmed'", task.Id));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    public async Task Prior_provider_completion_does_not_override_a_current_confirmation(int readOffsetSeconds)
    {
        var (store, _, task, confirmedAt) = await CreateConfirmedCloudTaskAsync(
            "Synthetic stale provider completion", repeating: true);
        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true));
        await store.UpsertProviderSourceItemAsync(source with
        {
            CompletionState = TaskCompletionState.Completed,
            LastSeenAt = confirmedAt.AddSeconds(-10),
        });
        source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true));
        await store.UpsertProviderSourceItemAsync(source with
        {
            CompletionState = TaskCompletionState.Open,
            LastSeenAt = confirmedAt.AddSeconds(readOffsetSeconds),
        });

        Assert.Equal(TaskCompletionState.Completed, (await store.GetTaskAsync(task.Id))!.CompletionState);
        Assert.Equal(0, await ScalarIntAsync("SELECT count(*) FROM personal_cloud_provider_observed_reopens WHERE task_id=@task_id", task.Id));
    }

    [Fact]
    public async Task Pending_recompletion_stays_guarded_after_an_older_provider_confirmation()
    {
        var (store, _, task, confirmedAt) = await CreateConfirmedCloudTaskAsync(
            "Synthetic in-flight recompletion", repeating: true);
        await using (var connection = new SqliteConnection($"Data Source={Path.Combine(_directory, "openza_tasks.db")}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO pending_completions(id,task_id,provider,provider_task_id,created_at)
                VALUES('pending_recompletion',@task_id,'todoist','provider_task',@created_at)
                """;
            command.Parameters.AddWithValue("@task_id", task.Id);
            command.Parameters.AddWithValue("@created_at", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            await command.ExecuteNonQueryAsync();
        }

        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true));
        await store.UpsertProviderSourceItemAsync(source with
        {
            CompletionState = TaskCompletionState.Open,
            LastSeenAt = confirmedAt.AddSeconds(1),
        });

        Assert.Equal(TaskCompletionState.Completed, (await store.GetTaskAsync(task.Id))!.CompletionState);
        Assert.Equal(0, await ScalarIntAsync("SELECT count(*) FROM personal_cloud_provider_observed_reopens WHERE task_id=@task_id", task.Id));
    }

    [Fact]
    public async Task Higher_cancelled_provider_command_releases_older_acknowledged_completion_intent()
    {
        var (store, _, task, confirmedAt) = await CreateConfirmedCloudTaskAsync(
            "Synthetic cancelled newer command", repeating: true);
        await using (var connection = new SqliteConnection($"Data Source={Path.Combine(_directory, "openza_tasks.db")}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO personal_cloud_outbox
                    (mutation_id,product,instance_id,device_id,device_sequence,operation,entity_id,canonical_json,canonical_hash,created_at,acknowledged_at,server_change_seq)
                VALUES('mutation_newer_completion','tasks','cloud_instance','desktop_test',3,'task.complete',@task_id,'{}',@hash,@at,@at,3);
                UPDATE personal_cloud_provider_commands SET requested_seq=4,state='cancelled'
                  WHERE instance_id='cloud_instance' AND task_id=@task_id;
                DELETE FROM personal_cloud_entity_versions WHERE instance_id='cloud_instance' AND entity_id=@task_id;
                UPDATE personal_cloud_device_state SET next_device_sequence=4
                  WHERE instance_id='cloud_instance' AND device_id='desktop_test';
                """;
            command.Parameters.AddWithValue("@task_id", task.Id);
            command.Parameters.AddWithValue("@hash", new string('f', 64));
            command.Parameters.AddWithValue("@at", confirmedAt.AddSeconds(1).ToUnixTimeMilliseconds());
            await command.ExecuteNonQueryAsync();
        }

        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true));
        await store.UpsertProviderSourceItemAsync(source with
        {
            CompletionState = TaskCompletionState.Open,
            LastSeenAt = confirmedAt.AddSeconds(2),
        });

        Assert.Equal(TaskCompletionState.Open, (await store.GetTaskAsync(task.Id))!.CompletionState);
        Assert.Equal(0, await ScalarIntAsync("SELECT count(*) FROM personal_cloud_provider_observed_reopens WHERE task_id=@task_id", task.Id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Higher_terminal_web_reopen_releases_older_completion_intent_for_provider_completion(bool confirmedOnThisDesktop)
    {
        var (store, provider, task, confirmedAt) = await CreateConfirmedCloudTaskAsync(
            "Synthetic newer remote reopen", repeating: true);
        var reopenConfirmedAt = DateTimeOffset.UtcNow;
        await using (var connection = new SqliteConnection($"Data Source={Path.Combine(_directory, "openza_tasks.db")}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO personal_cloud_outbox
                    (mutation_id,product,instance_id,device_id,device_sequence,operation,entity_id,canonical_json,canonical_hash,created_at,acknowledged_at,server_change_seq)
                VALUES('mutation_older_completion_intent','tasks','cloud_instance','desktop_test',3,'task.complete',@task_id,'{}',@hash,@at,@at,10);
                UPDATE personal_cloud_provider_commands SET requested_seq=12,command='reopen',state='confirmed'
                  WHERE instance_id='cloud_instance' AND task_id=@task_id;
                UPDATE personal_cloud_device_state SET next_device_sequence=4
                  WHERE instance_id='cloud_instance' AND device_id='desktop_test';
                """;
            command.Parameters.AddWithValue("@task_id", task.Id);
            command.Parameters.AddWithValue("@hash", new string('d', 64));
            command.Parameters.AddWithValue("@at", confirmedAt.AddSeconds(1).ToUnixTimeMilliseconds());
            await command.ExecuteNonQueryAsync();

            if (confirmedOnThisDesktop)
            {
                await using var result = connection.CreateCommand();
                result.CommandText = """
                    INSERT INTO personal_cloud_outbox
                        (mutation_id,product,instance_id,device_id,device_sequence,operation,entity_id,canonical_json,canonical_hash,created_at,acknowledged_at,server_change_seq)
                    VALUES('mutation_confirm_newer_reopen','tasks','cloud_instance','desktop_test',4,'externalCommand.confirm',@task_id,@json,@hash,@at,@at,12);
                    UPDATE personal_cloud_device_state SET next_device_sequence=5
                      WHERE instance_id='cloud_instance' AND device_id='desktop_test';
                    """;
                result.Parameters.AddWithValue("@task_id", task.Id);
                result.Parameters.AddWithValue("@hash", new string('e', 64));
                result.Parameters.AddWithValue("@at", reopenConfirmedAt.ToUnixTimeMilliseconds());
                result.Parameters.AddWithValue("@json", System.Text.Json.JsonSerializer.Serialize(new
                {
                    payload = new
                    {
                        requestedChangeSeq = 12,
                        resolvedAt = reopenConfirmedAt.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture),
                    },
                }));
                await result.ExecuteNonQueryAsync();
            }
        }

        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true));
        await store.UpsertProviderSourceItemAsync(source with
        {
            CompletionState = TaskCompletionState.Completed,
            LastSeenAt = confirmedAt.AddSeconds(1),
        });
        await store.UpsertProviderSourceItemAsync(source with
        {
            CompletionState = TaskCompletionState.Open,
            LastSeenAt = reopenConfirmedAt,
        });
        Assert.Equal(TaskCompletionState.Open, (await store.GetTaskAsync(task.Id))!.CompletionState);
        Assert.Equal(1, await ScalarIntAsync("SELECT count(*) FROM personal_cloud_provider_observed_reopens WHERE task_id=@task_id", task.Id));

        provider.IncludeActiveTask = false;
        provider.IncludeCompletedTask = true;
        provider.CompletedAt = reopenConfirmedAt.AddSeconds(1);
        Assert.True((await new TaskSyncEngine(store).SyncAsync(provider)).Success);

        Assert.Equal(TaskCompletionState.Completed, (await store.GetTaskAsync(task.Id))!.CompletionState);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Later_confirmed_web_completion_supersedes_an_older_acknowledged_reopen(bool legacyConfirmation)
    {
        var (store, _, task, confirmedAt) = await CreateConfirmedCloudTaskAsync(
            "Synthetic later completion", repeating: true);
        var laterConfirmedAt = confirmedAt.AddSeconds(2);
        await using (var connection = new SqliteConnection($"Data Source={Path.Combine(_directory, "openza_tasks.db")}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO personal_cloud_outbox
                    (mutation_id,product,instance_id,device_id,device_sequence,operation,entity_id,canonical_json,canonical_hash,created_at,acknowledged_at,server_change_seq)
                VALUES('mutation_older_desktop_reopen','tasks','cloud_instance','desktop_test',3,'task.reopen',@task_id,'{}',@hash,@older_at,@older_at,3);
                UPDATE personal_cloud_provider_commands SET requested_seq=4,command='complete',state='confirmed'
                  WHERE instance_id='cloud_instance' AND task_id=@task_id;
                INSERT INTO personal_cloud_outbox
                    (mutation_id,product,instance_id,device_id,device_sequence,operation,entity_id,canonical_json,canonical_hash,created_at,acknowledged_at,server_change_seq)
                VALUES('confirmation_newer_web_completion','tasks','cloud_instance','desktop_test',4,'externalCommand.confirm',@task_id,@json,@hash,@confirmed_at,@confirmed_at,5);
                INSERT INTO provider_completion_confirmations(confirmation_id,instance_id,task_id,requested_change_seq,confirmed_at)
                SELECT 'confirmation_newer_web_completion','cloud_instance',@task_id,4,@confirmed_at WHERE @legacy=0;
                """;
            command.Parameters.AddWithValue("@task_id", task.Id);
            command.Parameters.AddWithValue("@hash", new string('c', 64));
            command.Parameters.AddWithValue("@older_at", confirmedAt.AddSeconds(1).ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("@confirmed_at", laterConfirmedAt.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("@legacy", legacyConfirmation ? 1 : 0);
            command.Parameters.AddWithValue("@json", System.Text.Json.JsonSerializer.Serialize(new
            {
                payload = new
                {
                    requestedChangeSeq = 4,
                    resolvedAt = laterConfirmedAt.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture),
                },
            }));
            await command.ExecuteNonQueryAsync();
        }

        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true));
        await store.UpsertProviderSourceItemAsync(source with
        {
            CompletionState = TaskCompletionState.Open,
            LastSeenAt = laterConfirmedAt.AddMilliseconds(1),
        });

        Assert.Equal(TaskCompletionState.Open, (await store.GetTaskAsync(task.Id))!.CompletionState);
        Assert.Equal(1, await ScalarIntAsync("SELECT count(*) FROM personal_cloud_provider_observed_reopens WHERE task_id=@task_id", task.Id));
    }

    [Theory]
    [InlineData("rejected", false)]
    [InlineData("cancelled", false)]
    [InlineData("rejected", true)]
    public async Task Failed_or_cancelled_completion_without_confirmation_keeps_cloud_completion(string terminalState, bool legacyConfirmation)
    {
        var (store, _, task, confirmedAt) = await CreateConfirmedCloudTaskAsync(
            "Synthetic failed completion", repeating: false, legacyConfirmation: legacyConfirmation);
        var failedAt = confirmedAt.AddMinutes(1);
        await using (var connection = new SqliteConnection($"Data Source={Path.Combine(_directory, "openza_tasks.db")}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE personal_cloud_provider_commands SET state=@state WHERE task_id=@task_id";
            if (legacyConfirmation)
                command.CommandText += "; UPDATE personal_cloud_outbox SET operation='externalCommand.reject',canonical_json=json_set(canonical_json,'$.payload.resolvedAt',@failed_at) WHERE mutation_id='mutation_result'";
            command.Parameters.AddWithValue("@state", terminalState);
            command.Parameters.AddWithValue("@task_id", task.Id);
            command.Parameters.AddWithValue("@failed_at", failedAt.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture));
            await command.ExecuteNonQueryAsync();
        }

        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true));
        await store.UpsertProviderSourceItemAsync(source with
        {
            CompletionState = TaskCompletionState.Open,
            LastSeenAt = failedAt.AddSeconds(-1),
        });

        Assert.Equal(TaskCompletionState.Completed, (await store.GetTaskAsync(task.Id))!.CompletionState);
        Assert.Equal(0, await ScalarIntAsync("SELECT count(*) FROM personal_cloud_provider_observed_reopens WHERE task_id=@task_id", task.Id));
    }

    [Fact]
    public async Task Sync_keeps_legacy_completion_on_first_sync_when_legacy_confirmation_is_newer_than_provider_read()
    {
        var (store, provider, task, _) = await CreateConfirmedCloudTaskAsync(
            "Synthetic stale upgrade task", repeating: true, legacyConfirmation: true);
        var newerConfirmation = DateTimeOffset.UtcNow.AddMinutes(1);
        await using (var connection = new SqliteConnection($"Data Source={Path.Combine(_directory, "openza_tasks.db")}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE personal_cloud_outbox SET canonical_json=json_set(canonical_json,'$.payload.resolvedAt',@resolved_at) WHERE mutation_id='mutation_result'";
            command.Parameters.AddWithValue("@resolved_at", newerConfirmation.ToString("O"));
            await command.ExecuteNonQueryAsync();
        }

        Assert.True((await new TaskSyncEngine(store).SyncAsync(provider)).Success);
        Assert.Equal(TaskCompletionState.Completed, (await store.GetTaskAsync(task.Id))!.CompletionState);
        Assert.Equal(0, await ScalarIntAsync("SELECT count(*) FROM personal_cloud_provider_observed_reopens WHERE task_id=@task_id", task.Id));
    }

    [Fact]
    public async Task Provider_confirmation_comparisons_normalize_mixed_legacy_and_millisecond_timestamps()
    {
        var (store, _, task, confirmedAt) = await CreateConfirmedCloudTaskAsync(
            "Synthetic mixed timestamp task", repeating: false, legacyConfirmation: true);
        var newerConfirmation = confirmedAt.AddMinutes(1);
        await using (var connection = new SqliteConnection($"Data Source={Path.Combine(_directory, "openza_tasks.db")}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO personal_cloud_outbox
                    (mutation_id,product,instance_id,device_id,device_sequence,operation,entity_id,canonical_json,canonical_hash,created_at,acknowledged_at,server_change_seq)
                VALUES('confirmation_newer','tasks','cloud_instance','desktop_test',3,'externalCommand.confirm',@task_id,@json,@hash,@confirmed_at,@confirmed_at,3);
                INSERT INTO provider_completion_confirmations(confirmation_id,instance_id,task_id,requested_change_seq,confirmed_at)
                VALUES('confirmation_newer','cloud_instance',@task_id,1,@confirmed_at)
                """;
            command.Parameters.AddWithValue("@task_id", task.Id);
            command.Parameters.AddWithValue("@confirmed_at", newerConfirmation.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("@json", System.Text.Json.JsonSerializer.Serialize(new
            {
                payload = new { requestedChangeSeq = 1, resolvedAt = newerConfirmation.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture) },
            }));
            command.Parameters.AddWithValue("@hash", new string('b', 64));
            await command.ExecuteNonQueryAsync();
        }

        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true));
        await store.UpsertProviderSourceItemAsync(source with { CompletionState = TaskCompletionState.Open, LastSeenAt = confirmedAt.AddSeconds(30) });
        Assert.Equal(TaskCompletionState.Completed, (await store.GetTaskAsync(task.Id))!.CompletionState);
    }

    [Fact]
    public async Task Sync_keeps_completed_task_while_cloud_provider_command_is_in_flight()
    {
        var (store, _, task, _) = await CreateConfirmedCloudTaskAsync("Synthetic in-flight task", repeating: false);
        await using (var connection = new SqliteConnection($"Data Source={Path.Combine(_directory, "openza_tasks.db")}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE personal_cloud_provider_commands SET state='pending_desktop' WHERE task_id=@task_id";
            command.Parameters.AddWithValue("@task_id", task.Id);
            await command.ExecuteNonQueryAsync();
        }
        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true));
        await store.UpsertProviderSourceItemAsync(source with { CompletionState = TaskCompletionState.Open, LastSeenAt = DateTimeOffset.UtcNow });
        Assert.Equal(TaskCompletionState.Completed, (await store.GetTaskAsync(task.Id))!.CompletionState);
    }

    [Fact]
    public async Task Sync_repairs_legacy_confirmed_completion_from_acknowledged_provider_result()
    {
        var (store, provider, task, _) = await CreateConfirmedCloudTaskAsync("Synthetic upgrade repair task", repeating: true, legacyConfirmation: true);
        Assert.True((await new TaskSyncEngine(store).SyncAsync(provider)).Success);
        Assert.Equal(TaskCompletionState.Open, (await store.GetTaskAsync(task.Id))!.CompletionState);
    }

    [Fact]
    public async Task Rejected_provider_observed_reopen_is_deferred_until_cloud_artifact_changes()
    {
        var (store, _, task, _) = await CreateConfirmedCloudTaskAsync("Synthetic compatibility task", repeating: false);
        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true));
        await store.UpsertProviderSourceItemAsync(source with { CompletionState = TaskCompletionState.Open, LastSeenAt = DateTimeOffset.UtcNow });
        await store.PrepareProviderObservedReopensAsync("cloud_instance", "desktop_test", "artifact-v1");
        var pending = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync("cloud_instance", "desktop_test"),
            entry => entry.Operation == "task.providerObservedReopen");
        var skippedVersion = await ScalarIntAsync("SELECT CAST(json_extract(canonical_json,'$.baseEntityVersion') AS INTEGER) FROM personal_cloud_outbox WHERE mutation_id=@task_id", pending.MutationId);
        var cancelMutationId = "mutation_cancel_after_reopen";
        var editMutationId = "mutation_edit_after_reopen";
        var clientCreatedAt = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
        var cancelJson = PersonalCloudK0Codec.Canonicalize(System.Text.Json.JsonSerializer.Serialize(new
        {
            protocolVersion = 1, product = "tasks", instanceId = "cloud_instance", deviceId = "desktop_test",
            mutationId = cancelMutationId, deviceSequence = 4, operation = "externalCommand.cancel", entityId = task.Id,
            baseEntityVersion = (long?)null, payload = new { requestedChangeSeq = 2, reason = "missing_source" },
            clientCreatedAt,
        }));
        var editJson = PersonalCloudK0Codec.Canonicalize(System.Text.Json.JsonSerializer.Serialize(new
        {
            protocolVersion = 1, product = "tasks", instanceId = "cloud_instance", deviceId = "desktop_test",
            mutationId = editMutationId, deviceSequence = 5, operation = "task.updateOpenzaFields", entityId = task.Id,
            baseEntityVersion = skippedVersion + 1, payload = new { workflowStatus = "next" },
            clientCreatedAt,
        }));
        await using (var connection = new SqliteConnection($"Data Source={Path.Combine(_directory, "openza_tasks.db")}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO personal_cloud_outbox(mutation_id,product,instance_id,device_id,device_sequence,operation,entity_id,canonical_json,canonical_hash,created_at)
                VALUES(@cancel_id,'tasks','cloud_instance','desktop_test',4,'externalCommand.cancel',@task_id,@cancel_json,@cancel_hash,@created_at);
                INSERT INTO personal_cloud_outbox(mutation_id,product,instance_id,device_id,device_sequence,operation,entity_id,canonical_json,canonical_hash,created_at)
                VALUES(@edit_id,'tasks','cloud_instance','desktop_test',5,'task.updateOpenzaFields',@task_id,@edit_json,@edit_hash,@created_at);
                INSERT INTO personal_cloud_provider_command_cancellations(instance_id,device_id,task_id,requested_seq,reason,mutation_id,created_at)
                VALUES('cloud_instance','desktop_test',@task_id,2,'missing_source',@cancel_id,@created_at);
                UPDATE personal_cloud_device_state SET next_device_sequence=6
                  WHERE instance_id='cloud_instance' AND device_id='desktop_test';
                """;
            command.Parameters.AddWithValue("@cancel_id", cancelMutationId);
            command.Parameters.AddWithValue("@edit_id", editMutationId);
            command.Parameters.AddWithValue("@task_id", task.Id);
            command.Parameters.AddWithValue("@cancel_json", cancelJson);
            command.Parameters.AddWithValue("@cancel_hash", PersonalCloudK0Codec.ComputeCanonicalHash(cancelJson));
            command.Parameters.AddWithValue("@edit_json", editJson);
            command.Parameters.AddWithValue("@edit_hash", PersonalCloudK0Codec.ComputeCanonicalHash(editJson));
            command.Parameters.AddWithValue("@created_at", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            await command.ExecuteNonQueryAsync();
        }

        Assert.True(await store.DeferRejectedProviderObservedReopenAsync("cloud_instance", "desktop_test", pending.MutationId, "artifact-v1"));
        Assert.DoesNotContain(await store.GetPendingPersonalCloudOutboxAsync("cloud_instance", "desktop_test"),
            entry => entry.Operation == "task.providerObservedReopen");
        var cancellation = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync("cloud_instance", "desktop_test"),
            entry => entry.Operation == "externalCommand.cancel");
        var edit = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync("cloud_instance", "desktop_test"),
            entry => entry.Operation == "task.updateOpenzaFields");
        Assert.NotEqual(cancelMutationId, cancellation.MutationId);
        await using (var connection = new SqliteConnection($"Data Source={Path.Combine(_directory, "openza_tasks.db")}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT mutation_id FROM personal_cloud_provider_command_cancellations WHERE instance_id='cloud_instance' AND task_id=@task_id AND requested_seq=2";
            command.Parameters.AddWithValue("@task_id", task.Id);
            Assert.Equal(cancellation.MutationId, await command.ExecuteScalarAsync());
        }
        Assert.Equal(skippedVersion, await ScalarIntAsync("SELECT CAST(json_extract(canonical_json,'$.baseEntityVersion') AS INTEGER) FROM personal_cloud_outbox WHERE mutation_id=@task_id", edit.MutationId));
        Assert.True(await store.HasDeferredProviderCommandCancellationsAsync("cloud_instance"));
        var acceptedAt = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
        await store.AcknowledgePersonalCloudMutationAsync("cloud_instance", "desktop_test", System.Text.Json.JsonSerializer.Serialize(new
        {
            protocolVersion = 1, product = "tasks", mutationId = cancellation.MutationId, outcome = "accepted",
            entityId = task.Id, entityVersion = 2, changeSeq = 3, serverAcceptedAt = acceptedAt,
        }));
        Assert.False(await store.HasDeferredProviderCommandCancellationsAsync("cloud_instance"));
        await store.PrepareProviderObservedReopensAsync("cloud_instance", "desktop_test", "artifact-v1");
        Assert.DoesNotContain(await store.GetPendingPersonalCloudOutboxAsync("cloud_instance", "desktop_test"),
            entry => entry.Operation == "task.providerObservedReopen");

        await store.PrepareProviderObservedReopensAsync("cloud_instance", "desktop_test", "artifact-v2");
        Assert.Single(await store.GetPendingPersonalCloudOutboxAsync("cloud_instance", "desktop_test"),
            entry => entry.Operation == "task.providerObservedReopen");
        Assert.Equal(TaskCompletionState.Open, (await store.GetTaskAsync(task.Id))!.CompletionState);
    }

    [Fact]
    public async Task Sync_refreshes_open_recurring_provider_task_with_next_source_date()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var provider = new FakeProvider
        {
            Title = "Pay monthly bill",
            PlannedOn = new DateOnly(2026, 6, 6),
            RecurrenceRule = "every 6th",
        };
        var engine = new TaskSyncEngine(store);

        var firstSync = await engine.SyncAsync(provider);
        var task = Assert.Single(await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All }));

        provider.PlannedOn = new DateOnly(2026, 7, 6);
        provider.IncludeCompletedTask = true;
        var secondSync = await engine.SyncAsync(provider);

        var refreshed = await store.GetTaskAsync(task.Id);
        Assert.True(firstSync.Success);
        Assert.True(secondSync.Success);
        Assert.NotNull(refreshed);
        Assert.Equal(TaskCompletionState.Open, refreshed.CompletionState);
        Assert.Equal(new DateOnly(2026, 7, 6), refreshed.PlannedOn);
        Assert.Equal(new DateOnly(2026, 7, 6), refreshed.SourcePlannedOn);
        Assert.Equal("every 6th", refreshed.SourceRecurrenceRule);
        Assert.Null(refreshed.RecurrenceRule);
    }

    private SqliteTaskStore CreateStore(string databaseFileName = "openza_tasks.db")
    {
        Directory.CreateDirectory(_directory);
        return new SqliteTaskStore(Path.Combine(_directory, databaseFileName));
    }

    private async Task<(SqliteTaskStore Store, FakeProvider Provider, TaskItem Task, DateTimeOffset ConfirmedAt)> CreateConfirmedCloudTaskAsync(
        string title, bool repeating, bool legacyConfirmation = false, string databaseFileName = "openza_tasks.db")
    {
        var store = CreateStore(databaseFileName);
        await store.InitializeAsync();
        var provider = new FakeProvider
        {
            Title = title,
            PlannedOn = repeating ? new DateOnly(2026, 11, 26) : null,
            RecurrenceRule = repeating ? "daily" : null,
        };
        Assert.True((await new TaskSyncEngine(store).SyncAsync(provider)).Success);
        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true));
        var task = await store.AdoptProviderSourceItemAsync(source.Id);
        Assert.NotNull(task);
        await store.CompleteTaskWithPersonalCloudIntentAsync(task!.Id, DateTimeOffset.UtcNow.AddMinutes(-5), 1, "cloud_instance", "desktop_test");
        var confirmedAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE personal_cloud_outbox
                  SET acknowledged_at=@confirmed_at,server_change_seq=CASE WHEN @legacy=1 THEN NULL ELSE 1 END
                  WHERE entity_id=@task_id AND operation='task.complete';
                INSERT INTO personal_cloud_provider_sources(instance_id,task_id,source_json) VALUES('cloud_instance',@task_id,'{}');
                INSERT INTO personal_cloud_entity_versions(instance_id,product,entity_id,entity_version,updated_at)
                  VALUES('cloud_instance','tasks',@task_id,2,@updated_at)
                  ON CONFLICT(instance_id,product,entity_id) DO UPDATE SET entity_version=excluded.entity_version,updated_at=excluded.updated_at;
                INSERT INTO personal_cloud_provider_commands(instance_id,task_id,requested_seq,command,state)
                  VALUES('cloud_instance',@task_id,1,'complete','confirmed');
                """;
            command.Parameters.AddWithValue("@task_id", task.Id);
            command.Parameters.AddWithValue("@updated_at", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("@confirmed_at", confirmedAt.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("@legacy", legacyConfirmation ? 1 : 0);
            await command.ExecuteNonQueryAsync();
            if (!legacyConfirmation)
            {
                await using var confirmation = connection.CreateCommand();
                confirmation.CommandText = """
                    INSERT INTO personal_cloud_outbox
                        (mutation_id,product,instance_id,device_id,device_sequence,operation,entity_id,canonical_json,canonical_hash,created_at,acknowledged_at,server_change_seq)
                    VALUES('confirmation_test','tasks','cloud_instance','desktop_test',2,'externalCommand.confirm',@task_id,@json,@hash,@confirmed_at,@confirmed_at,2);
                    INSERT INTO provider_completion_confirmations(confirmation_id,instance_id,task_id,requested_change_seq,confirmed_at)
                    VALUES('confirmation_test','cloud_instance',@task_id,1,@confirmed_at)
                    """;
                confirmation.Parameters.AddWithValue("@task_id", task.Id);
                confirmation.Parameters.AddWithValue("@confirmed_at", confirmedAt.ToUnixTimeMilliseconds());
                confirmation.Parameters.AddWithValue("@json", System.Text.Json.JsonSerializer.Serialize(new
                {
                    payload = new { requestedChangeSeq = 1, resolvedAt = confirmedAt.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture) },
                }));
                confirmation.Parameters.AddWithValue("@hash", new string('a', 64));
                await confirmation.ExecuteNonQueryAsync();
            }
            else
            {
                await using var confirmation = connection.CreateCommand();
                confirmation.CommandText = """
                    INSERT INTO personal_cloud_outbox(mutation_id,product,instance_id,device_id,device_sequence,operation,entity_id,canonical_json,canonical_hash,created_at,acknowledged_at,server_change_seq)
                    VALUES('mutation_result','tasks','cloud_instance','desktop_test',2,'externalCommand.confirm',@task_id,@json,@hash,@confirmed_at,@confirmed_at,2)
                    """;
                confirmation.Parameters.AddWithValue("@task_id", task.Id);
                confirmation.Parameters.AddWithValue("@json", System.Text.Json.JsonSerializer.Serialize(new
                {
                    payload = new { requestedChangeSeq = 1, resolvedAt = confirmedAt.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture) },
                }));
                confirmation.Parameters.AddWithValue("@hash", new string('a', 64));
                confirmation.Parameters.AddWithValue("@confirmed_at", confirmedAt.ToUnixTimeMilliseconds());
                await confirmation.ExecuteNonQueryAsync();
            }
        }
        return (store, provider, task, confirmedAt);
    }

    private static async Task WaitUntilUnixSecondAfterAsync(DateTimeOffset timestamp)
    {
        var nextSecond = timestamp.ToUnixTimeSeconds() + 1;
        while (DateTimeOffset.UtcNow.ToUnixTimeSeconds() < nextSecond)
            await Task.Delay(10).ConfigureAwait(false);
    }

    private async Task<int> ScalarIntAsync(string sql, string taskId)
    {
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(_directory, "openza_tasks.db")}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("@task_id", taskId);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    public void Dispose()
    {
        TestDirectory.Delete(_directory);
    }

    private sealed class FakeProvider : ITaskDateUpdateProvider, ITaskProjectMoveProvider
    {
        public string IntegrationId => IntegrationIds.Todoist;
        public string Title { get; set; } = "Remote task";
        public string? Description { get; set; }
        public string? ProjectId { get; set; }
        public DateOnly? PlannedOn { get; set; }
        public string? RecurrenceRule { get; set; }
        public IReadOnlyList<LabelItem> Labels { get; set; } = [];
        public IReadOnlyList<ProjectItem> Projects { get; set; } = [];
        public IReadOnlyList<LabelItem> SnapshotLabels { get; set; } = [];
        public bool IncludeActiveTask { get; set; } = true;
        public bool IncludeCompletedTask { get; set; }
        public bool IncludeChildTask { get; set; }
        public DateTimeOffset? CompletedAt { get; set; }
        public int CompletedCalls { get; private set; }
        public List<string> CompletionIdsAttempted { get; } = [];
        public Func<PendingCompletion, Exception?>? CompletionFailure { get; set; }
        public Func<PendingTaskDateUpdate, Exception?>? DateUpdateFailure { get; set; }
        public Func<PendingCompletion, CancellationToken, Task<Exception?>>? AsyncCompletionFailure { get; set; }
        public Func<PendingTaskDateUpdate, CancellationToken, Task<Exception?>>? AsyncDateUpdateFailure { get; set; }
        public bool ThrowOnMove { get; set; }
        public List<string> OutboundOperationOrder { get; } = [];
        public List<PendingTaskDateUpdate> DateUpdates { get; } = [];
        public List<(string TaskId, string ProjectId)> ProjectMoves { get; } = [];

        public Task<ProviderSnapshot> FetchSnapshotAsync(CancellationToken cancellationToken = default)
        {
            List<TaskItem> tasks = [];
            if (IncludeActiveTask)
            {
                tasks.Add(new TaskItem
                {
                    Id = "todoist_remote_1",
                    ExternalId = "remote_1",
                    IntegrationId = IntegrationIds.Todoist,
                    Title = Title,
                    Description = Description,
                    ProjectId = ProjectId,
                    PlannedOn = PlannedOn,
                    RecurrenceRule = RecurrenceRule,
                    Labels = Labels,
                });
            }

            if (IncludeChildTask)
            {
                tasks.Add(new TaskItem
                {
                    Id = "todoist_remote_child",
                    ExternalId = "remote_child",
                    IntegrationId = IntegrationIds.Todoist,
                    Title = "Remote child",
                    ParentId = "todoist_remote_1",
                });
            }

            List<TaskItem> completedTasks = [];
            if (IncludeCompletedTask)
            {
                completedTasks.Add(new TaskItem
                {
                    Id = "todoist_remote_1",
                    ExternalId = "remote_1",
                    IntegrationId = IntegrationIds.Todoist,
                    Title = Title,
                    CompletionState = TaskCompletionState.Completed,
                    CompletedAt = CompletedAt ?? new DateTimeOffset(2026, 5, 17, 10, 0, 0, TimeSpan.Zero),
                });
            }

            return Task.FromResult(new ProviderSnapshot(
                tasks,
                Projects,
                SnapshotLabels)
            {
                CompletedTasks = completedTasks,
            });
        }

        public async Task CompleteTaskAsync(PendingCompletion completion, CancellationToken cancellationToken = default)
        {
            OutboundOperationOrder.Add("completion");
            CompletedCalls++;
            CompletionIdsAttempted.Add(completion.Id);
            if (AsyncCompletionFailure is not null && await AsyncCompletionFailure(completion, cancellationToken).ConfigureAwait(false) is { } asyncException)
                throw asyncException;
            if (CompletionFailure?.Invoke(completion) is { } exception) throw exception;
        }

        public async Task UpdateTaskDateAsync(PendingTaskDateUpdate update, CancellationToken cancellationToken = default)
        {
            OutboundOperationOrder.Add("date");
            DateUpdates.Add(update);
            if (AsyncDateUpdateFailure is not null && await AsyncDateUpdateFailure(update, cancellationToken).ConfigureAwait(false) is { } asyncException)
                throw asyncException;
            if (DateUpdateFailure?.Invoke(update) is { } exception) throw exception;
            PlannedOn = update.PlannedOn;
        }

        public Task MoveTaskAsync(string taskId, string projectId, CancellationToken cancellationToken = default)
        {
            OutboundOperationOrder.Add("move");
            if (ThrowOnMove)
            {
                throw new InvalidOperationException("Move failed.");
            }

            ProjectMoves.Add((taskId, projectId));
            ProjectId = $"todoist_{projectId}";
            return Task.CompletedTask;
        }
    }

    private sealed class EmptyProvider : ISyncProvider
    {
        public string IntegrationId => IntegrationIds.Todoist;

        public Task<ProviderSnapshot> FetchSnapshotAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ProviderSnapshot([], [], []));

        public Task CompleteTaskAsync(PendingCompletion completion, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
