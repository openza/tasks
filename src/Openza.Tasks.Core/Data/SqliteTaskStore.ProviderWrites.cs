using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Core.Data;

public sealed partial class SqliteTaskStore
{
    public async Task DropPendingCompletionAsync(string completionId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM pending_completions WHERE id = @id";
        command.Parameters.AddWithValue("@id", completionId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        var clear = connection.CreateCommand();
        clear.CommandText = "DELETE FROM failed_provider_writes WHERE id=@id AND type=@type";
        clear.Parameters.AddWithValue("@id", completionId);
        clear.Parameters.AddWithValue("@type", ProviderWriteTypes.Completion);
        await clear.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdatePendingCompletionRetryCountAsync(string completionId, int retryCount, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = "UPDATE pending_completions SET retry_count = @retry_count WHERE id = @id";
        command.Parameters.AddWithValue("@retry_count", retryCount);
        command.Parameters.AddWithValue("@id", completionId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> TryDropPendingCompletionAsync(PendingCompletion expected, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM pending_completions
            WHERE id=@id AND task_id=@task_id AND provider=@provider AND provider_task_id=@provider_task_id
              AND completed=@completed AND completed_at IS @completed_at AND created_at=@created_at AND retry_count=@retry_count
            """;
        AddCompletionIdentity(command, expected);
        var changed = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
        if (changed)
            await DeleteFailedProviderWriteForCompletionAsync(connection, expected, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return changed;
    }

    private static async Task DeleteFailedProviderWriteForCompletionAsync(
        SqliteConnection connection,
        PendingCompletion expected,
        CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM failed_provider_writes
            WHERE id=@id AND type=@type AND task_id=@task_id AND provider=@provider AND provider_task_id=@provider_task_id
              AND completed=@completed AND completed_at IS @completed_at AND created_at=@created_at
            """;
        command.Parameters.AddWithValue("@id", expected.Id);
        command.Parameters.AddWithValue("@type", ProviderWriteTypes.Completion);
        command.Parameters.AddWithValue("@task_id", expected.TaskId);
        command.Parameters.AddWithValue("@provider", expected.Provider);
        command.Parameters.AddWithValue("@provider_task_id", expected.ProviderTaskId);
        command.Parameters.AddWithValue("@completed", expected.Completed ? 1 : 0);
        command.Parameters.AddWithValue("@completed_at", ToDbValue(expected.CompletedAt));
        command.Parameters.AddWithValue("@created_at", ToDbDate(expected.CreatedAt));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> TryUpdatePendingCompletionRetryCountAsync(PendingCompletion expected, int retryCount, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE pending_completions SET retry_count=@new_retry_count
            WHERE id=@id AND task_id=@task_id AND provider=@provider AND provider_task_id=@provider_task_id
              AND completed=@completed AND completed_at IS @completed_at AND created_at=@created_at AND retry_count=@retry_count
            """;
        AddCompletionIdentity(command, expected);
        command.Parameters.AddWithValue("@new_retry_count", retryCount);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    public async Task<bool> TryMarkCompletionSyncedAsync(PendingCompletion expected, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM pending_completions
            WHERE id=@id AND task_id=@task_id AND provider=@provider AND provider_task_id=@provider_task_id
              AND completed=@completed AND completed_at IS @completed_at AND created_at=@created_at AND retry_count=@retry_count
            """;
        AddCompletionIdentity(command, expected);
        var changed = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
        if (changed)
        {
            await ClearSupersededFailedProviderWritesAsync(connection, ProviderWriteTypes.Completion,
                expected.TaskId, expected.Provider, expected.ProviderTaskId, expected.CreatedAt, cancellationToken).ConfigureAwait(false);
            await RecordProviderStateConfirmationAsync(connection, null, expected.TaskId, expected.Id, null,
                DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return changed;
    }

    private static void AddCompletionIdentity(SqliteCommand command, PendingCompletion expected)
    {
        command.Parameters.AddWithValue("@id", expected.Id);
        command.Parameters.AddWithValue("@task_id", expected.TaskId);
        command.Parameters.AddWithValue("@provider", expected.Provider);
        command.Parameters.AddWithValue("@provider_task_id", expected.ProviderTaskId);
        command.Parameters.AddWithValue("@completed", expected.Completed ? 1 : 0);
        command.Parameters.AddWithValue("@completed_at", ToDbValue(expected.CompletedAt));
        command.Parameters.AddWithValue("@created_at", ToDbDate(expected.CreatedAt));
        command.Parameters.AddWithValue("@retry_count", expected.RetryCount);
    }

    private static async Task ClearSupersededFailedProviderWritesAsync(
        SqliteConnection connection,
        string type,
        string taskId,
        string provider,
        string providerTaskId,
        DateTimeOffset createdAt,
        CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM failed_provider_writes
            WHERE type=@type AND task_id=@task_id AND provider=@provider AND provider_task_id=@provider_task_id
              AND created_at <= @created_at
            """;
        command.Parameters.AddWithValue("@type", type);
        command.Parameters.AddWithValue("@task_id", taskId);
        command.Parameters.AddWithValue("@provider", provider);
        command.Parameters.AddWithValue("@provider_task_id", providerTaskId);
        command.Parameters.AddWithValue("@created_at", ToDbDate(createdAt));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task<bool> MovePendingCompletionToFailedAsync(
        PendingCompletion completion,
        string errorMessage,
        DateTimeOffset failedAt,
        CancellationToken cancellationToken = default) =>
        MovePendingProviderWriteToFailedAsync(new FailedProviderWrite
        {
            Id = completion.Id,
            Type = ProviderWriteTypes.Completion,
            TaskId = completion.TaskId,
            Provider = completion.Provider,
            ProviderTaskId = completion.ProviderTaskId,
            Completed = completion.Completed,
            CompletedAt = completion.CompletedAt,
            CreatedAt = completion.CreatedAt,
            FailedAt = failedAt,
            RetryCount = completion.RetryCount,
            ErrorMessage = errorMessage,
        }, cancellationToken);

    public async Task DropPendingTaskDateUpdateAsync(string updateId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM pending_task_date_updates WHERE id = @id";
        command.Parameters.AddWithValue("@id", updateId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        var clear = connection.CreateCommand();
        clear.CommandText = "DELETE FROM failed_provider_writes WHERE id=@id AND type=@type";
        clear.Parameters.AddWithValue("@id", updateId);
        clear.Parameters.AddWithValue("@type", ProviderWriteTypes.DateUpdate);
        await clear.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdatePendingTaskDateUpdateRetryCountAsync(string updateId, int retryCount, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = "UPDATE pending_task_date_updates SET retry_count = @retry_count WHERE id = @id";
        command.Parameters.AddWithValue("@retry_count", retryCount);
        command.Parameters.AddWithValue("@id", updateId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> TryDropPendingTaskDateUpdateAsync(PendingTaskDateUpdate expected, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM pending_task_date_updates
            WHERE id=@id AND task_id=@task_id AND provider=@provider AND provider_task_id=@provider_task_id
              AND planned_on IS @planned_on AND planned_at IS @planned_at AND created_at=@created_at AND retry_count=@retry_count
            """;
        AddTaskDateUpdateIdentity(command, expected);
        var changed = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
        if (changed)
            await DeleteFailedProviderWriteForDateUpdateAsync(connection, expected, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return changed;
    }

    private static async Task DeleteFailedProviderWriteForDateUpdateAsync(
        SqliteConnection connection,
        PendingTaskDateUpdate expected,
        CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM failed_provider_writes
            WHERE id=@id AND type=@type AND task_id=@task_id AND provider=@provider AND provider_task_id=@provider_task_id
              AND planned_on IS @planned_on AND planned_at IS @planned_at AND created_at=@created_at
            """;
        command.Parameters.AddWithValue("@id", expected.Id);
        command.Parameters.AddWithValue("@type", ProviderWriteTypes.DateUpdate);
        command.Parameters.AddWithValue("@task_id", expected.TaskId);
        command.Parameters.AddWithValue("@provider", expected.Provider);
        command.Parameters.AddWithValue("@provider_task_id", expected.ProviderTaskId);
        command.Parameters.AddWithValue("@planned_on", ToDbValue(expected.PlannedOn));
        command.Parameters.AddWithValue("@planned_at", ToDbValue(expected.PlannedAt));
        command.Parameters.AddWithValue("@created_at", ToDbDate(expected.CreatedAt));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> TryUpdatePendingTaskDateUpdateRetryCountAsync(PendingTaskDateUpdate expected, int retryCount, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE pending_task_date_updates SET retry_count=@new_retry_count
            WHERE id=@id AND task_id=@task_id AND provider=@provider AND provider_task_id=@provider_task_id
              AND planned_on IS @planned_on AND planned_at IS @planned_at AND created_at=@created_at AND retry_count=@retry_count
            """;
        AddTaskDateUpdateIdentity(command, expected);
        command.Parameters.AddWithValue("@new_retry_count", retryCount);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    public async Task<bool> TryMarkTaskDateUpdateSyncedAsync(PendingTaskDateUpdate expected, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM pending_task_date_updates
            WHERE id=@id AND task_id=@task_id AND provider=@provider AND provider_task_id=@provider_task_id
              AND planned_on IS @planned_on AND planned_at IS @planned_at AND created_at=@created_at AND retry_count=@retry_count
            """;
        AddTaskDateUpdateIdentity(command, expected);
        var changed = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
        if (changed)
            await ClearSupersededFailedProviderWritesAsync(connection, ProviderWriteTypes.DateUpdate,
                expected.TaskId, expected.Provider, expected.ProviderTaskId, expected.CreatedAt, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return changed;
    }

    private static void AddTaskDateUpdateIdentity(SqliteCommand command, PendingTaskDateUpdate expected)
    {
        command.Parameters.AddWithValue("@id", expected.Id);
        command.Parameters.AddWithValue("@task_id", expected.TaskId);
        command.Parameters.AddWithValue("@provider", expected.Provider);
        command.Parameters.AddWithValue("@provider_task_id", expected.ProviderTaskId);
        command.Parameters.AddWithValue("@planned_on", ToDbValue(expected.PlannedOn));
        command.Parameters.AddWithValue("@planned_at", ToDbValue(expected.PlannedAt));
        command.Parameters.AddWithValue("@created_at", ToDbDate(expected.CreatedAt));
        command.Parameters.AddWithValue("@retry_count", expected.RetryCount);
    }

    public Task<bool> MovePendingTaskDateUpdateToFailedAsync(
        PendingTaskDateUpdate update,
        string errorMessage,
        DateTimeOffset failedAt,
        CancellationToken cancellationToken = default) =>
        MovePendingProviderWriteToFailedAsync(new FailedProviderWrite
        {
            Id = update.Id,
            Type = ProviderWriteTypes.DateUpdate,
            TaskId = update.TaskId,
            Provider = update.Provider,
            ProviderTaskId = update.ProviderTaskId,
            PlannedOn = update.PlannedOn,
            PlannedAt = update.PlannedAt,
            CreatedAt = update.CreatedAt,
            FailedAt = failedAt,
            RetryCount = update.RetryCount,
            ErrorMessage = errorMessage,
        }, cancellationToken);

    public async Task<bool> TryDropPendingTaskTitleUpdateAsync(PendingTaskTitleUpdate expected, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM pending_task_title_updates
            WHERE id=@id AND task_id=@task_id AND provider=@provider AND provider_task_id=@provider_task_id
              AND title=@title AND created_at=@created_at AND retry_count=@retry_count
            """;
        AddTaskTitleUpdateIdentity(command, expected);
        var changed = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
        if (changed)
            await DeleteFailedProviderWriteForTitleUpdateAsync(connection, expected, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return changed;
    }

    private static async Task DeleteFailedProviderWriteForTitleUpdateAsync(
        SqliteConnection connection,
        PendingTaskTitleUpdate expected,
        CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM failed_provider_writes
            WHERE id=@id AND type=@type AND task_id=@task_id AND provider=@provider AND provider_task_id=@provider_task_id
              AND title=@title AND created_at=@created_at
            """;
        command.Parameters.AddWithValue("@id", expected.Id);
        command.Parameters.AddWithValue("@type", ProviderWriteTypes.TitleUpdate);
        command.Parameters.AddWithValue("@task_id", expected.TaskId);
        command.Parameters.AddWithValue("@provider", expected.Provider);
        command.Parameters.AddWithValue("@provider_task_id", expected.ProviderTaskId);
        command.Parameters.AddWithValue("@title", expected.Title);
        command.Parameters.AddWithValue("@created_at", ToDbDate(expected.CreatedAt));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<HashSet<string>> GetTableColumnNamesAsync(
        SqliteConnection connection,
        string tableName,
        CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({tableName})";
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            columns.Add(reader.GetString(1));
        return columns;
    }

    public async Task<bool> TryMarkTaskTitleUpdateSyncedAsync(PendingTaskTitleUpdate expected, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM pending_task_title_updates
            WHERE id=@id AND task_id=@task_id AND provider=@provider AND provider_task_id=@provider_task_id
              AND title=@title AND created_at=@created_at AND retry_count=@retry_count
            """;
        AddTaskTitleUpdateIdentity(command, expected);
        var changed = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
        if (changed)
            await ClearSupersededFailedProviderWritesAsync(connection, ProviderWriteTypes.TitleUpdate,
                expected.TaskId, expected.Provider, expected.ProviderTaskId, expected.CreatedAt, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return changed;
    }

    public async Task<bool> TryUpdatePendingTaskTitleUpdateRetryCountAsync(PendingTaskTitleUpdate expected, int retryCount, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE pending_task_title_updates SET retry_count=@new_retry_count
            WHERE id=@id AND task_id=@task_id AND provider=@provider AND provider_task_id=@provider_task_id
              AND title=@title AND created_at=@created_at AND retry_count=@retry_count
            """;
        AddTaskTitleUpdateIdentity(command, expected);
        command.Parameters.AddWithValue("@new_retry_count", retryCount);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    private static void AddTaskTitleUpdateIdentity(SqliteCommand command, PendingTaskTitleUpdate expected)
    {
        command.Parameters.AddWithValue("@id", expected.Id);
        command.Parameters.AddWithValue("@task_id", expected.TaskId);
        command.Parameters.AddWithValue("@provider", expected.Provider);
        command.Parameters.AddWithValue("@provider_task_id", expected.ProviderTaskId);
        command.Parameters.AddWithValue("@title", expected.Title);
        command.Parameters.AddWithValue("@created_at", ToDbDate(expected.CreatedAt));
        command.Parameters.AddWithValue("@retry_count", expected.RetryCount);
    }

    public Task<bool> MovePendingTaskTitleUpdateToFailedAsync(
        PendingTaskTitleUpdate update,
        string errorMessage,
        DateTimeOffset failedAt,
        CancellationToken cancellationToken = default) =>
        MovePendingProviderWriteToFailedAsync(new FailedProviderWrite
        {
            Id = update.Id,
            Type = ProviderWriteTypes.TitleUpdate,
            TaskId = update.TaskId,
            Provider = update.Provider,
            ProviderTaskId = update.ProviderTaskId,
            Title = update.Title,
            CreatedAt = update.CreatedAt,
            FailedAt = failedAt,
            RetryCount = update.RetryCount,
            ErrorMessage = errorMessage,
        }, cancellationToken);

    public async Task<IReadOnlyList<FailedProviderWrite>> GetFailedProviderWritesAsync(
        string? provider = null,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (!await TableExistsAsync(connection, "failed_provider_writes", cancellationToken).ConfigureAwait(false))
            return [];

        var columns = await GetTableColumnNamesAsync(connection, "failed_provider_writes", cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT id, type, task_id, provider, provider_task_id, completed, completed_at,
                   planned_on, planned_at, created_at, failed_at, retry_count, error_message,
                   {(columns.Contains("title") ? "title" : "NULL")}
            FROM failed_provider_writes
            WHERE @provider IS NULL OR provider = @provider
            ORDER BY failed_at DESC, id
            """;
        command.Parameters.AddWithValue("@provider", (object?)provider ?? DBNull.Value);
        var failed = new List<FailedProviderWrite>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            failed.Add(new FailedProviderWrite
            {
                Id = reader.GetString(0),
                Type = reader.GetString(1),
                TaskId = reader.GetString(2),
                Provider = reader.GetString(3),
                ProviderTaskId = reader.GetString(4),
                Completed = reader.IsDBNull(5) ? null : reader.GetInt32(5) != 0,
                CompletedAt = ReadDate(reader, 6),
                PlannedOn = ReadDateOnly(reader, 7),
                PlannedAt = ReadDate(reader, 8),
                CreatedAt = ReadDate(reader, 9) ?? DateTimeOffset.UtcNow,
                FailedAt = ReadDate(reader, 10) ?? DateTimeOffset.UtcNow,
                RetryCount = reader.GetInt32(11),
                ErrorMessage = reader.GetString(12).Replace("; this write remains queued", "", StringComparison.Ordinal),
                Title = reader.IsDBNull(13) ? null : reader.GetString(13),
            });
        }
        return failed;
    }

    public async Task ClearPendingProviderWriteErrorAsync(FailedProviderWrite expected, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM failed_provider_writes
            WHERE id=@id AND type=@type AND task_id=@task_id AND provider=@provider AND provider_task_id=@provider_task_id
              AND completed IS @completed AND completed_at IS @completed_at
              AND planned_on IS @planned_on AND planned_at IS @planned_at AND title IS @title
              AND created_at=@created_at AND retry_count=@retry_count
              AND (error_message LIKE 'Authentication required (HTTP 401)%'
                   OR error_message LIKE 'Permission denied (HTTP 403)%')
            """;
        command.Parameters.AddWithValue("@id", expected.Id);
        command.Parameters.AddWithValue("@type", expected.Type);
        command.Parameters.AddWithValue("@task_id", expected.TaskId);
        command.Parameters.AddWithValue("@provider", expected.Provider);
        command.Parameters.AddWithValue("@provider_task_id", expected.ProviderTaskId);
        command.Parameters.AddWithValue("@completed", expected.Completed is { } completed ? (completed ? 1 : 0) : DBNull.Value);
        command.Parameters.AddWithValue("@completed_at", ToDbValue(expected.CompletedAt));
        command.Parameters.AddWithValue("@planned_on", ToDbValue(expected.PlannedOn));
        command.Parameters.AddWithValue("@planned_at", ToDbValue(expected.PlannedAt));
        command.Parameters.AddWithValue("@title", ToDbValue(expected.Title));
        command.Parameters.AddWithValue("@created_at", ToDbDate(expected.CreatedAt));
        command.Parameters.AddWithValue("@retry_count", expected.RetryCount);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> DiscardFailedProviderWriteAsync(string id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var completion = connection.CreateCommand();
        completion.CommandText = """
            DELETE FROM pending_completions
            WHERE EXISTS (
                SELECT 1 FROM failed_provider_writes AS failed
                WHERE failed.id=@id AND failed.type=@type
                  AND failed.id=pending_completions.id
                  AND failed.task_id=pending_completions.task_id
                  AND failed.provider=pending_completions.provider
                  AND failed.provider_task_id=pending_completions.provider_task_id
                  AND failed.completed=pending_completions.completed
                  AND failed.completed_at IS pending_completions.completed_at
                  AND failed.created_at=pending_completions.created_at)
            """;
        completion.Parameters.AddWithValue("@id", id);
        completion.Parameters.AddWithValue("@type", ProviderWriteTypes.Completion);
        await completion.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        var dateUpdate = connection.CreateCommand();
        dateUpdate.CommandText = """
            DELETE FROM pending_task_date_updates
            WHERE EXISTS (
                SELECT 1 FROM failed_provider_writes AS failed
                WHERE failed.id=@id AND failed.type=@type
                  AND failed.id=pending_task_date_updates.id
                  AND failed.task_id=pending_task_date_updates.task_id
                  AND failed.provider=pending_task_date_updates.provider
                  AND failed.provider_task_id=pending_task_date_updates.provider_task_id
                  AND failed.planned_on IS pending_task_date_updates.planned_on
                  AND failed.planned_at IS pending_task_date_updates.planned_at
                  AND failed.created_at=pending_task_date_updates.created_at)
            """;
        dateUpdate.Parameters.AddWithValue("@id", id);
        dateUpdate.Parameters.AddWithValue("@type", ProviderWriteTypes.DateUpdate);
        await dateUpdate.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        var titleUpdate = connection.CreateCommand();
        titleUpdate.CommandText = """
            DELETE FROM pending_task_title_updates
            WHERE EXISTS (
                SELECT 1 FROM failed_provider_writes AS failed
                WHERE failed.id=@id AND failed.type=@type
                  AND failed.id=pending_task_title_updates.id
                  AND failed.task_id=pending_task_title_updates.task_id
                  AND failed.provider=pending_task_title_updates.provider
                  AND failed.provider_task_id=pending_task_title_updates.provider_task_id
                  AND failed.title=pending_task_title_updates.title
                  AND failed.created_at=pending_task_title_updates.created_at)
            """;
        titleUpdate.Parameters.AddWithValue("@id", id);
        titleUpdate.Parameters.AddWithValue("@type", ProviderWriteTypes.TitleUpdate);
        await titleUpdate.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        var failedWrite = connection.CreateCommand();
        failedWrite.CommandText = "DELETE FROM failed_provider_writes WHERE id = @id";
        failedWrite.Parameters.AddWithValue("@id", id);
        var discarded = await failedWrite.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return discarded;
    }

    public async Task<bool> RecordPendingProviderWriteErrorAsync(FailedProviderWrite failure, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var pending = connection.CreateCommand();
        pending.CommandText = failure.Type switch
        {
            ProviderWriteTypes.Completion => """
                SELECT EXISTS(
                    SELECT 1 FROM pending_completions
                    WHERE id=@id AND task_id=@task_id AND provider=@provider AND provider_task_id=@provider_task_id
                      AND completed=@completed AND completed_at IS @completed_at AND created_at=@created_at AND retry_count=@retry_count)
                """,
            ProviderWriteTypes.DateUpdate => """
                SELECT EXISTS(
                    SELECT 1 FROM pending_task_date_updates
                    WHERE id=@id AND task_id=@task_id AND provider=@provider AND provider_task_id=@provider_task_id
                      AND planned_on IS @planned_on AND planned_at IS @planned_at AND created_at=@created_at AND retry_count=@retry_count)
                """,
            ProviderWriteTypes.TitleUpdate => """
                SELECT EXISTS(
                    SELECT 1 FROM pending_task_title_updates
                    WHERE id=@id AND task_id=@task_id AND provider=@provider AND provider_task_id=@provider_task_id
                      AND title=@title AND created_at=@created_at AND retry_count=@retry_count)
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(failure), failure.Type, "Unknown provider write type."),
        };
        pending.Parameters.AddWithValue("@id", failure.Id);
        pending.Parameters.AddWithValue("@task_id", failure.TaskId);
        pending.Parameters.AddWithValue("@provider", failure.Provider);
        pending.Parameters.AddWithValue("@provider_task_id", failure.ProviderTaskId);
        pending.Parameters.AddWithValue("@created_at", ToDbDate(failure.CreatedAt));
        pending.Parameters.AddWithValue("@retry_count", failure.RetryCount);
        if (failure.Type == ProviderWriteTypes.Completion)
        {
            pending.Parameters.AddWithValue("@completed", failure.Completed == true ? 1 : 0);
            pending.Parameters.AddWithValue("@completed_at", ToDbValue(failure.CompletedAt));
        }
        else if (failure.Type == ProviderWriteTypes.DateUpdate)
        {
            pending.Parameters.AddWithValue("@planned_on", ToDbValue(failure.PlannedOn));
            pending.Parameters.AddWithValue("@planned_at", ToDbValue(failure.PlannedAt));
        }
        else
        {
            pending.Parameters.AddWithValue("@title", failure.Title);
        }
        if (Convert.ToInt32(await pending.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 1)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return false;
        }

        await InsertFailedProviderWriteAsync(connection, failure, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> MovePendingProviderWriteToFailedAsync(FailedProviderWrite failed, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var remove = connection.CreateCommand();
        remove.CommandText = failed.Type switch
        {
            ProviderWriteTypes.Completion => "DELETE FROM pending_completions WHERE id=@id AND task_id=@task_id AND provider=@provider AND provider_task_id=@provider_task_id AND completed=@completed AND completed_at IS @completed_at AND created_at=@created_at AND retry_count=@expected_retry_count",
            ProviderWriteTypes.DateUpdate => "DELETE FROM pending_task_date_updates WHERE id=@id AND task_id=@task_id AND provider=@provider AND provider_task_id=@provider_task_id AND planned_on IS @planned_on AND planned_at IS @planned_at AND created_at=@created_at AND retry_count=@expected_retry_count",
            ProviderWriteTypes.TitleUpdate => "DELETE FROM pending_task_title_updates WHERE id=@id AND task_id=@task_id AND provider=@provider AND provider_task_id=@provider_task_id AND title=@title AND created_at=@created_at AND retry_count=@expected_retry_count",
            _ => throw new ArgumentOutOfRangeException(nameof(failed), failed.Type, "Unknown provider write type."),
        };
        remove.Parameters.AddWithValue("@id", failed.Id);
        remove.Parameters.AddWithValue("@task_id", failed.TaskId);
        remove.Parameters.AddWithValue("@provider", failed.Provider);
        remove.Parameters.AddWithValue("@provider_task_id", failed.ProviderTaskId);
        remove.Parameters.AddWithValue("@created_at", ToDbDate(failed.CreatedAt));
        remove.Parameters.AddWithValue("@expected_retry_count", failed.RetryCount);
        if (failed.Type == ProviderWriteTypes.Completion)
        {
            remove.Parameters.AddWithValue("@completed", failed.Completed == true ? 1 : 0);
            remove.Parameters.AddWithValue("@completed_at", ToDbValue(failed.CompletedAt));
        }
        else if (failed.Type == ProviderWriteTypes.DateUpdate)
        {
            remove.Parameters.AddWithValue("@planned_on", ToDbValue(failed.PlannedOn));
            remove.Parameters.AddWithValue("@planned_at", ToDbValue(failed.PlannedAt));
        }
        else
        {
            remove.Parameters.AddWithValue("@title", failed.Title);
        }
        if (await remove.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return false;
        }

        await InsertFailedProviderWriteAsync(connection, failed, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static async Task InsertFailedProviderWriteAsync(
        SqliteConnection connection,
        FailedProviderWrite failed,
        CancellationToken cancellationToken)
    {
        var insert = connection.CreateCommand();
        insert.CommandText = """
            INSERT OR REPLACE INTO failed_provider_writes
                (id, type, task_id, provider, provider_task_id, completed, completed_at,
                 planned_on, planned_at, title, created_at, failed_at, retry_count, error_message)
            VALUES (@id, @type, @task_id, @provider, @provider_task_id, @completed, @completed_at,
                    @planned_on, @planned_at, @title, @created_at, @failed_at, @retry_count, @error_message)
            """;
        insert.Parameters.AddWithValue("@id", failed.Id);
        insert.Parameters.AddWithValue("@type", failed.Type);
        insert.Parameters.AddWithValue("@task_id", failed.TaskId);
        insert.Parameters.AddWithValue("@provider", failed.Provider);
        insert.Parameters.AddWithValue("@provider_task_id", failed.ProviderTaskId);
        insert.Parameters.AddWithValue("@completed", failed.Completed is null ? DBNull.Value : failed.Completed.Value ? 1 : 0);
        insert.Parameters.AddWithValue("@completed_at", ToDbValue(failed.CompletedAt));
        insert.Parameters.AddWithValue("@planned_on", ToDbValue(failed.PlannedOn));
        insert.Parameters.AddWithValue("@planned_at", ToDbValue(failed.PlannedAt));
        insert.Parameters.AddWithValue("@title", (object?)failed.Title ?? DBNull.Value);
        insert.Parameters.AddWithValue("@created_at", ToDbDate(failed.CreatedAt));
        insert.Parameters.AddWithValue("@failed_at", ToDbDate(failed.FailedAt));
        insert.Parameters.AddWithValue("@retry_count", failed.RetryCount);
        insert.Parameters.AddWithValue("@error_message", failed.ErrorMessage);
        await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
