using System.Globalization;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Core.Sync;

/// <summary>
/// Changes that another computer had not yet sent to a connected app when it made a backup.
/// They are kept as failed provider changes, which sync never sends. Only the user can send one.
/// </summary>
public static class RestoredProviderWrites
{
    public const string Marker = "Not sent (from a restored backup)";

    /// <summary>
    /// Moves every waiting change in a private copy to the failed list. Returns how many restored
    /// changes the list now holds and how many of them cannot be sent as things are.
    /// </summary>
    internal static async Task<(int Kept, int CannotSend)> KeepAsync(string databasePath, CancellationToken cancellationToken)
    {
        var store = new SqliteTaskStore(databasePath);
        var expected = (await store.GetFailedProviderWritesAsync(cancellationToken: cancellationToken).ConfigureAwait(false))
            .Select(write => (write.Type, write.Id)).ToHashSet();
        var now = DateTimeOffset.UtcNow;
        foreach (var provider in await ReadProvidersAsync(databasePath, cancellationToken).ConfigureAwait(false))
        {
            foreach (var waiting in await store.GetPendingCompletionsAsync(provider, cancellationToken).ConfigureAwait(false))
            {
                var exhausted = waiting with { RetryCount = Exhausted(waiting.RetryCount) };
                Require(await store.TryUpdatePendingCompletionRetryCountAsync(waiting, exhausted.RetryCount, cancellationToken).ConfigureAwait(false) &&
                    await store.MovePendingCompletionToFailedAsync(exhausted, Marker, now, cancellationToken).ConfigureAwait(false));
                expected.Add((ProviderWriteTypes.Completion, waiting.Id));
            }
            foreach (var waiting in await store.GetPendingTaskDateUpdatesAsync(provider, cancellationToken).ConfigureAwait(false))
            {
                var exhausted = waiting with { RetryCount = Exhausted(waiting.RetryCount) };
                Require(await store.TryUpdatePendingTaskDateUpdateRetryCountAsync(waiting, exhausted.RetryCount, cancellationToken).ConfigureAwait(false) &&
                    await store.MovePendingTaskDateUpdateToFailedAsync(exhausted, Marker, now, cancellationToken).ConfigureAwait(false));
                expected.Add((ProviderWriteTypes.DateUpdate, waiting.Id));
            }
            foreach (var waiting in await store.GetPendingTaskTitleUpdatesAsync(provider, cancellationToken).ConfigureAwait(false))
            {
                var exhausted = waiting with { RetryCount = Exhausted(waiting.RetryCount) };
                Require(await store.TryUpdatePendingTaskTitleUpdateRetryCountAsync(waiting, exhausted.RetryCount, cancellationToken).ConfigureAwait(false) &&
                    await store.MovePendingTaskTitleUpdateToFailedAsync(exhausted, Marker, now, cancellationToken).ConfigureAwait(false));
                expected.Add((ProviderWriteTypes.TitleUpdate, waiting.Id));
            }
        }

        // Failed changes share one ID column. Refuse the restore rather than lose an entry.
        var kept = await store.GetFailedProviderWritesAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        Require(expected.SetEquals(kept.Select(write => (write.Type, write.Id))) &&
            (await ReadProvidersAsync(databasePath, cancellationToken).ConfigureAwait(false)).Count == 0);
        var restored = kept.Where(write => write.IsFromRestoredBackup).ToList();
        var cannotSend = 0;
        foreach (var write in restored)
            if (await FindObstacleAsync(store, write, cancellationToken).ConfigureAwait(false) is not null) cannotSend++;
        return (restored.Count, cannotSend);
    }

    /// <summary>
    /// Makes every kept change in a private copy wait for a sync after this restore. A last-seen
    /// time of zero means "not seen since the restore". Only a successful pull replaces it, so no
    /// computer's clock matters.
    /// </summary>
    internal static async Task RequireNewPullAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE provider_source_items SET last_seen_at=0
            WHERE EXISTS(SELECT 1 FROM failed_provider_writes w WHERE w.error_message LIKE @marker
              AND w.provider=provider_source_items.integration_id AND w.provider_task_id=provider_source_items.provider_task_id);
            -- A time from a computer whose clock was ahead would hide the app's current state after a discard.
            UPDATE provider_completion_confirmations SET confirmed_at=MIN(confirmed_at,@now)
            WHERE task_id IN (SELECT task_id FROM failed_provider_writes WHERE error_message LIKE @marker);
            """;
        command.Parameters.AddWithValue("@marker", Marker + "%");
        command.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Says what a kept change is and whether it can be sent now.</summary>
    public static async Task<(string Text, bool CanSend)> DescribeAsync(ITaskStore store, FailedProviderWrite write, CancellationToken cancellationToken = default)
    {
        var date = write.PlannedAt is { } time ? time.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
            : write.PlannedOn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var change = write.Type switch
        {
            ProviderWriteTypes.Completion => write.Completed == true ? "Mark as completed" : "Mark as not completed",
            ProviderWriteTypes.DateUpdate => date is null ? "Remove the date" : $"Change the date to {date}",
            _ => $"Change the title to \"{write.Title}\"",
        };
        var refusal = await FindRefusalAsync(store, write, cancellationToken).ConfigureAwait(false);
        return ($"{Marker}: {change}. " + (refusal ?? $"Send it to {IntegrationIds.DisplayName(write.Provider)}, or discard it."), refusal is null);
    }

    /// <summary>
    /// Drops a change. For a kept completion, the next pull may then reopen the task if it is
    /// still open in the connected app.
    /// </summary>
    public static Task<bool> DiscardAsync(ITaskStore store, string id, CancellationToken cancellationToken = default)
    {
        return store is SqliteTaskStore sqlite
            ? sqlite.ExecuteInTransactionAsync(async () =>
            {
                var write = (await store.GetFailedProviderWritesAsync(cancellationToken: cancellationToken).ConfigureAwait(false))
                    .FirstOrDefault(item => item.Id == id);
                if (write is { IsFromRestoredBackup: true, Type: ProviderWriteTypes.Completion, Completed: true })
                    await sqlite.AcceptProviderStateForDiscardedCompletionAsync(write, cancellationToken).ConfigureAwait(false);
                return await store.DiscardFailedProviderWriteAsync(id, cancellationToken).ConfigureAwait(false);
            }, cancellationToken, immediate: true)
            : store.DiscardFailedProviderWriteAsync(id, cancellationToken);
    }

    /// <summary>
    /// Queues one kept change because the user asked for it; the next sync sends it. Returns null
    /// when it was queued, or the reason it was not.
    /// </summary>
    public static Task<string?> TryQueueAsync(ITaskStore store, FailedProviderWrite write, CancellationToken cancellationToken = default)
    {
        // The checks and the move must see the same data.
        return store is SqliteTaskStore sqlite
            ? sqlite.ExecuteInTransactionAsync(QueueAsync, cancellationToken, immediate: true)
            : QueueAsync();

        async Task<string?> QueueAsync()
        {
            if (!write.IsFromRestoredBackup)
                return "Only changes from a restored backup can be sent from here. Discard this change, or make it again on the task.";
            if (await FindRefusalAsync(store, write, cancellationToken).ConfigureAwait(false) is { } refusal)
                return refusal;
            if (!await store.DiscardFailedProviderWriteAsync(write.Id, cancellationToken).ConfigureAwait(false))
                return "This change is no longer in the list.";
            switch (write.Type)
            {
                case ProviderWriteTypes.Completion:
                    await store.QueueCompletionAsync(new()
                    {
                        Id = write.Id, TaskId = write.TaskId, Provider = write.Provider, ProviderTaskId = write.ProviderTaskId,
                        Completed = write.Completed == true, CompletedAt = write.CompletedAt, CreatedAt = write.CreatedAt,
                    }, cancellationToken).ConfigureAwait(false);
                    break;
                case ProviderWriteTypes.DateUpdate:
                    await store.QueueTaskDateUpdateAsync(new()
                    {
                        Id = write.Id, TaskId = write.TaskId, Provider = write.Provider, ProviderTaskId = write.ProviderTaskId,
                        PlannedOn = write.PlannedOn, PlannedAt = write.PlannedAt, CreatedAt = write.CreatedAt,
                    }, cancellationToken).ConfigureAwait(false);
                    break;
                default:
                    await store.QueueTaskTitleUpdateAsync(new()
                    {
                        Id = write.Id, TaskId = write.TaskId, Provider = write.Provider, ProviderTaskId = write.ProviderTaskId,
                        Title = write.Title!, CreatedAt = write.CreatedAt,
                    }, cancellationToken).ConfigureAwait(false);
                    break;
            }
            return null;
        }
    }

    private static async Task<string?> FindRefusalAsync(ITaskStore store, FailedProviderWrite write, CancellationToken cancellationToken)
    {
        var app = IntegrationIds.DisplayName(write.Provider);
        if (await FindObstacleAsync(store, write, cancellationToken).ConfigureAwait(false) is { } obstacle)
            return obstacle;
        var integration = (await store.GetIntegrationsAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(item => item.Id == write.Provider);
        if (integration?.IsConfigured != true)
            return $"Connect {app} in Settings and sync, then send this change.";
        // A pull since the restore proves that the link and any repeat rule are current.
        var source = (await FindSourceAsync(store, write, cancellationToken).ConfigureAwait(false))!;
        if (source.LastSeenAt <= DateTimeOffset.UnixEpoch)
            return $"Sync {app} first, so Openza can check the task there. Then send this change, or discard it.";
        var task = (await store.GetTaskAsync(write.TaskId, cancellationToken).ConfigureAwait(false))!;
        if (!MatchesTask(write, task))
            return "This task has a different value now, so the older change can't be sent. Discard it, or edit the task to send a new value.";
        if (write.Type == ProviderWriteTypes.Completion && store is SqliteTaskStore cloudStore &&
            await cloudStore.IsPersonalCloudCompletionManagedAsync(write.TaskId, cancellationToken).ConfigureAwait(false))
            return "Personal Cloud already handles completing this task, so this change can't be sent a second time. Discard it.";
        return null;
    }

    // Reasons that sending could reach the wrong task or complete an extra occurrence.
    private static async Task<string?> FindObstacleAsync(ITaskStore store, FailedProviderWrite write, CancellationToken cancellationToken)
    {
        var app = IntegrationIds.DisplayName(write.Provider);
        if (await store.GetTaskAsync(write.TaskId, cancellationToken).ConfigureAwait(false) is not { } task)
            return "The task is no longer here, so this change can't be sent. You can discard it.";
        if (await FindSourceAsync(store, write, cancellationToken).ConfigureAwait(false) is not { } source)
            return $"The task is not linked to {app}, so this change can't be sent. Update {app} yourself if needed, then discard it.";
        if (store is SqliteTaskStore sqlite && (await sqlite.GetMissingProviderTasksAsync(cancellationToken).ConfigureAwait(false)).Any(missing => missing.SourceItemId == source.Id))
            return $"The task is no longer in {app}, so this change can't be sent. You can discard it.";
        if (write.Type != ProviderWriteTypes.TitleUpdate &&
            !(string.IsNullOrWhiteSpace(source.RecurrenceRule) && string.IsNullOrWhiteSpace(task.EffectiveRecurrenceRule)))
            return $"The task repeats and {app} may already be on a later date, so this change can't be sent. Update {app} yourself if needed, then discard it.";
        return null;
    }

    private static async Task<ProviderSourceItem?> FindSourceAsync(ITaskStore store, FailedProviderWrite write, CancellationToken cancellationToken) =>
        (await store.GetProviderSourceItemsAsync(write.Provider, includeAdopted: true, cancellationToken: cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(source => source.AdoptionState == ProviderSourceAdoptionStates.Adopted &&
                source.AdoptedTaskId == write.TaskId && source.ProviderTaskId == write.ProviderTaskId);

    private static bool MatchesTask(FailedProviderWrite write, TaskItem task) => write.Type switch
    {
        ProviderWriteTypes.Completion => task.IsCompleted == write.Completed,
        ProviderWriteTypes.TitleUpdate => string.Equals(task.Title.Trim(), write.Title?.Trim(), StringComparison.Ordinal),
        // Microsoft To Do keeps its date in Openza's Deadline.
        ProviderWriteTypes.DateUpdate when write.Provider == IntegrationIds.MicrosoftToDo => SameDate(write, task.DeadlineOn, task.DeadlineAt),
        ProviderWriteTypes.DateUpdate => SameDate(write, task.PlannedOn, task.PlannedAt),
        _ => false,
    };

    private static bool SameDate(FailedProviderWrite write, DateOnly? on, DateTimeOffset? at) => write.PlannedAt is null
        ? at is null && on == write.PlannedOn
        : at?.ToUnixTimeSeconds() == write.PlannedAt.Value.ToUnixTimeSeconds();

    // Pulls keep the local value only for changes that have used all their attempts.
    private static int Exhausted(int retryCount) => Math.Max(retryCount, TaskSyncEngine.MaxProviderWriteAttempts);

    private static void Require(bool kept)
    {
        if (!kept)
            throw new PersonalCloudK0ContractException("waiting_changes_conflict", "Restore is refused because Openza can't safely keep a change in this backup that was waiting for a connected app. Your current data was not changed. Choose another backup.");
    }

    private static async Task<IReadOnlyList<string>> ReadProvidersAsync(string databasePath, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false,
        }.ToString());
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var providers = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var table in new[] { "pending_completions", "pending_task_date_updates", "pending_task_title_updates" })
        {
            var exists = connection.CreateCommand();
            exists.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name=@table)";
            exists.Parameters.AddWithValue("@table", table);
            if (Convert.ToInt64(await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) == 0) continue;
            var read = connection.CreateCommand();
            read.CommandText = $"SELECT DISTINCT provider FROM {table}";
            await using var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) providers.Add(reader.GetString(0));
        }
        return [.. providers];
    }
}
