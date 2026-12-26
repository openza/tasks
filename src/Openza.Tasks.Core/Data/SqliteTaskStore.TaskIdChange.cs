using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Core.Data;

/// <summary>A task ID change was refused. Nothing was changed.</summary>
public sealed class TaskIdChangeRefusedException(string code, string message) : InvalidOperationException(message)
{
    public string Code { get; } = code;
}

public sealed partial class SqliteTaskStore
{
    /// <summary>
    /// Every column that names a task here and moves with it. An ID changed in only some
    /// places loses data without an error, so a test lists the task columns from the schema
    /// and fails until a new one is added here or to <see cref="TaskIdChangeBlockingColumns"/>.
    /// </summary>
    internal static readonly (string Table, string Column)[] TaskIdChangeMovedColumns =
    [
        ("tasks", "id"),
        ("tasks", "parent_id"),
        ("task_labels", "task_id"),
        ("task_enhancements", "task_id"),
        ("task_external_links", "task_id"),
        ("time_entries", "task_id"),
        ("recently_deleted_tasks", "task_id"),
        ("recently_deleted_tasks", "root_id"),
        // Queued and failed Todoist and Microsoft To Do changes keep their own ID and attempt count.
        ("pending_completions", "task_id"),
        ("pending_task_date_updates", "task_id"),
        ("pending_task_title_updates", "task_id"),
        ("failed_provider_writes", "task_id"),
        // Connected stops offering the item, and a refresh finds the task under its new ID.
        ("provider_source_items", "adopted_task_id"),
        ("sync_item_links", "local_task_id"),
        ("provider_completion_confirmations", "task_id"),
        ("provider_ignored_completions", "task_id"),
        ("sync_notices", "entity_id"),
        // Each task as it was at pairing, so edits made before the choice are still found.
        ("personal_cloud_pairing_base", "task_id"),
    ];

    /// <summary>
    /// Columns that tie a task to what Personal Cloud has or was sent. A task named in any of them
    /// is not only on this computer, or has a change on its way or with an unknown outcome, so its
    /// ID is never changed here.
    /// </summary>
    internal static readonly (string Table, string Column)[] TaskIdChangeBlockingColumns =
    [
        ("personal_cloud_outbox", "entity_id"),
        ("personal_cloud_applied_changes", "entity_id"),
        ("personal_cloud_deferred_changes", "entity_id"),
        ("personal_cloud_deferred_historical_completions", "entity_id"),
        ("personal_cloud_entity_versions", "entity_id"),
        ("personal_cloud_replica_entities", "entity_id"),
        ("personal_cloud_task_conflicts", "entity_id"),
        ("personal_cloud_task_recovery", "task_id"),
        ("personal_cloud_tombstones", "entity_id"),
        ("personal_cloud_workspace_records", "entity_id"),
        ("personal_cloud_workspace_indirect_versions", "entity_id"),
        ("personal_cloud_workspace_bootstrap_keys", "entity_id"),
        ("personal_cloud_provider_sources", "task_id"),
        ("personal_cloud_provider_commands", "task_id"),
        ("personal_cloud_provider_attempts", "task_id"),
        ("personal_cloud_provider_command_cancellations", "task_id"),
        ("personal_cloud_provider_observed_reopens", "task_id"),
        ("personal_cloud_provider_intent_actions", "adopted_task_id"),
        ("personal_cloud_source_observations", "task_id"),
        ("personal_cloud_reminders", "task_id"),
    ];

    /// <summary>
    /// Gives tasks that exist only on this computer new IDs, with everything that refers to them,
    /// in one transaction. Subtasks with their own new ID are changed in the same call, so parent
    /// links are right before they are checked. Rows that would become duplicates under the new ID
    /// (the same label twice, for example) are kept once. Refused without any change when a task is
    /// missing, a new ID is already used here, or a task is tied to Personal Cloud.
    /// Not used by the app yet: "Combine both" uses it when a task here matches a cloud task.
    /// </summary>
    public async Task ChangeTaskIdsAsync(IReadOnlyDictionary<string, string> newIds, CancellationToken cancellationToken = default)
    {
        if (newIds.Count == 0) return;
        foreach (var (oldId, newId) in newIds)
        {
            if (string.IsNullOrWhiteSpace(oldId) || string.IsNullOrWhiteSpace(newId) || oldId == newId)
                throw new TaskIdChangeRefusedException("invalid_id", "A task ID change needs two different IDs.");
            try { PersonalCloudK0Codec.ValidateIdentifier(newId, "taskId"); }
            catch (PersonalCloudK0ContractException) { throw new TaskIdChangeRefusedException("invalid_id", "The new task ID is not valid."); }
        }
        if (newIds.Values.Distinct(StringComparer.Ordinal).Count() != newIds.Count)
            throw new TaskIdChangeRefusedException("duplicate_id", "Two tasks cannot take the same new ID.");

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken, immediate: true).ConfigureAwait(false);
        await ChangeTaskIdsCoreAsync(connection, newIds, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The ID change inside the caller's transaction, after the IDs themselves were checked.</summary>
    private static async Task ChangeTaskIdsCoreAsync(SqliteConnection connection, IReadOnlyDictionary<string, string> newIds, CancellationToken cancellationToken)
    {
        foreach (var (oldId, newId) in newIds)
        {
            if (!await TaskRowExistsAsync(connection, oldId, cancellationToken).ConfigureAwait(false))
                throw new TaskIdChangeRefusedException("task_not_found", "The task does not exist.");
            if (await TaskRowExistsAsync(connection, newId, cancellationToken).ConfigureAwait(false))
                throw new TaskIdChangeRefusedException("id_in_use", "Another task here already has that ID.");
            foreach (var (table, column) in TaskIdChangeBlockingColumns)
            {
                if (!await SqliteReadValues.TableExistsAsync(connection, table, cancellationToken).ConfigureAwait(false)) continue;
                var check = connection.CreateCommand();
                check.CommandText = $"SELECT EXISTS(SELECT 1 FROM {table} WHERE {column}=@id)";
                check.Parameters.AddWithValue("@id", oldId);
                if (Convert.ToInt64(await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0)
                    throw new TaskIdChangeRefusedException("personal_cloud", "The task is already tied to Personal Cloud, so its ID stays.");
            }
        }

        // Checked at commit, so the task and the rows that point at it can change in any order.
        var defer = connection.CreateCommand();
        defer.CommandText = "PRAGMA defer_foreign_keys = ON";
        await defer.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        foreach (var (oldId, newId) in newIds)
        foreach (var (table, column) in TaskIdChangeMovedColumns)
        {
            if (!await SqliteReadValues.TableExistsAsync(connection, table, cancellationToken).ConfigureAwait(false)) continue;
            var move = connection.CreateCommand();
            // A row that already exists under the new ID is the same fact; the old copy is removed.
            move.CommandText = $"""
                UPDATE OR IGNORE {table} SET {column}=@new WHERE {column}=@old;
                DELETE FROM {table} WHERE {column}=@old;
                """;
            move.Parameters.AddWithValue("@old", oldId);
            move.Parameters.AddWithValue("@new", newId);
            await move.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<bool> TaskRowExistsAsync(SqliteConnection connection, string id, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM tasks WHERE id=@id)";
        command.Parameters.AddWithValue("@id", id);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0;
    }
}
