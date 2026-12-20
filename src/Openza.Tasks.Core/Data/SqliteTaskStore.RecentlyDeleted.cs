using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Core.Data;

public sealed partial class SqliteTaskStore
{
    private DateTimeOffset RecentlyDeletedCutoff => _timeProvider.GetUtcNow().AddDays(-30);

    private Task PurgeExpiredRecentlyDeletedAsync(SqliteConnection connection, CancellationToken cancellationToken) =>
        WorkspaceExecuteAsync(connection, """
            DELETE FROM tasks WHERE id IN (
                SELECT task_id FROM recently_deleted_tasks WHERE deleted_at<=@cutoff
                  AND NOT EXISTS (SELECT 1 FROM personal_cloud_outbox o WHERE o.entity_id=task_id AND o.acknowledged_at IS NULL));
            """, cancellationToken, ("@cutoff", RecentlyDeletedCutoff.ToUnixTimeMilliseconds()));

    private Task<IReadOnlyList<TaskItem>> ReadRecentlyDeletedTasksAsync(SqliteConnection connection, CancellationToken cancellationToken) =>
        SqliteTaskReadQueries.ReadTasksAsync(connection, cancellationToken, deletedSince: RecentlyDeletedCutoff);

    internal async Task<bool> HasDeferredTaskTrashAsync(string instanceId, string deviceId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS(SELECT 1 FROM personal_cloud_outbox WHERE instance_id=@i AND device_id=@d
              AND acknowledged_at IS NULL AND device_sequence IS NULL AND operation IN ('task.restore','task.purge'))
            """;
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@d", deviceId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0;
    }

    public async Task<int> ChangeRecentlyDeletedAsync(string? taskId, bool permanently, string? instanceId = null,
        string? deviceId = null, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = """
            WITH RECURSIVE family(id) AS (
                SELECT task_id FROM recently_deleted_tasks
                WHERE root_id=(SELECT root_id FROM recently_deleted_tasks WHERE task_id=@id)
                UNION
                SELECT other.task_id
                FROM family f JOIN tasks a ON a.id=f.id
                JOIN tasks b ON b.parent_id=a.id OR a.parent_id=b.id
                JOIN recently_deleted_tasks other ON other.task_id=b.id
                JOIN recently_deleted_tasks current ON current.task_id=f.id AND current.deleted_at=other.deleted_at
            )
            SELECT task_id,project_id,t.entity_version FROM recently_deleted_tasks trash
            LEFT JOIN personal_cloud_tombstones t ON t.instance_id=@instance AND t.product='tasks' AND t.entity_id=trash.task_id
            WHERE trash.deleted_at>@cutoff
              AND (@id IS NULL OR task_id IN (SELECT id FROM family))
            """;
        command.Parameters.AddWithValue("@cutoff", RecentlyDeletedCutoff.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("@id", (object?)taskId ?? DBNull.Value);
        command.Parameters.AddWithValue("@instance", (object?)instanceId ?? DBNull.Value);
        var entries = new List<(string Id, string? ProjectId, long? Version)>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                entries.Add((reader.GetString(0), GetNullableString(reader, 1), reader.IsDBNull(2) ? null : reader.GetInt64(2)));
        }
        foreach (var (id, projectId, version) in entries)
        {
            if (version is { } cloudVersion && instanceId is not null && deviceId is not null)
            {
                await AppendWorkspaceMutationAsync(connection, instanceId, deviceId,
                    permanently ? "task.purge" : "task.restore", id, cloudVersion, new { }, cancellationToken).ConfigureAwait(false);
                if (!permanently)
                    await WorkspaceExecuteAsync(connection, """
                        DELETE FROM personal_cloud_tombstones WHERE instance_id=@i AND product='tasks' AND entity_id=@id;
                        """, cancellationToken, ("@i", instanceId), ("@id", id)).ConfigureAwait(false);
            }
            await WorkspaceExecuteAsync(connection, permanently ? "DELETE FROM tasks WHERE id=@id" : """
                UPDATE tasks SET
                  project_id=(SELECT p.id FROM projects p WHERE p.id=@project AND p.space_id=tasks.space_id),
                  workflow_status=CASE WHEN @project IS NOT NULL AND NOT EXISTS
                    (SELECT 1 FROM projects p WHERE p.id=@project AND p.space_id=tasks.space_id)
                    THEN 'inbox' ELSE workflow_status END,
                  revision=revision+1
                WHERE id=@id;
                DELETE FROM recently_deleted_tasks WHERE task_id=@id;
                """, cancellationToken, ("@id", id), ("@project", projectId)).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return entries.Count;
    }

    private static Task RecordRecentlyDeletedSubtreeAsync(SqliteConnection connection, string id, string rootId,
        DateTimeOffset deletedAt, CancellationToken cancellationToken) =>
        WorkspaceExecuteAsync(connection, """
            INSERT OR IGNORE INTO recently_deleted_tasks(task_id,root_id,deleted_at,project_id)
            SELECT id,@root,@at,project_id FROM tasks WHERE id=@id
            """, cancellationToken, ("@id", id), ("@root", rootId), ("@at", deletedAt.ToUnixTimeMilliseconds()));
}
