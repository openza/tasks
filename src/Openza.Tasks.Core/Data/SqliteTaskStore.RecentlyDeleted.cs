using System.Text.Json;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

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
        string? deviceId = null, CancellationToken cancellationToken = default,
        IReadOnlyList<string>? visibleIds = null)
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
            SELECT trash.task_id,trash.project_id,t.entity_version,a.parent_id,trash.deleted_at FROM recently_deleted_tasks trash
            JOIN tasks a ON a.id=trash.task_id
            LEFT JOIN personal_cloud_tombstones t ON t.instance_id=@instance AND t.product='tasks' AND t.entity_id=trash.task_id
            WHERE trash.deleted_at>@cutoff
              AND (@visible IS NULL OR task_id IN (SELECT value FROM json_each(@visible)))
              AND (@id IS NULL OR (@permanent=0 AND task_id IN (SELECT id FROM family))
                    OR task_id=@id)
            """;
        command.Parameters.AddWithValue("@cutoff", RecentlyDeletedCutoff.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("@id", (object?)taskId ?? DBNull.Value);
        command.Parameters.AddWithValue("@instance", (object?)instanceId ?? DBNull.Value);
        command.Parameters.AddWithValue("@visible", visibleIds is null ? DBNull.Value : JsonSerializer.Serialize(visibleIds));
        command.Parameters.AddWithValue("@permanent", permanently);
        var entries = new List<(string Id, string? ProjectId, long? Version, string? ParentId, long DeletedAt)>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                entries.Add((reader.GetString(0), GetNullableString(reader, 1), reader.IsDBNull(2) ? null : reader.GetInt64(2),
                    GetNullableString(reader, 3), reader.GetInt64(4)));
        }
        var parents = entries.ToDictionary(entry => entry.Id, entry => entry.ParentId, StringComparer.Ordinal);
        int Depth(string id)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (seen.Add(id) && parents.TryGetValue(id, out var parent) && parent is not null)
                id = parent;
            return seen.Count;
        }
        var deletedAtById = entries.ToDictionary(entry => entry.Id, entry => entry.DeletedAt, StringComparer.Ordinal);
        foreach (var (id, projectId, version, parentId, deletedAt) in permanently ? entries : entries.OrderBy(entry => Depth(entry.Id)).AsEnumerable())
        {
            string? mutationId = null;
            if (version is { } cloudVersion && instanceId is not null && deviceId is not null)
            {
                var entry = await AppendWorkspaceMutationAsync(connection, instanceId, deviceId,
                    permanently ? "task.purge" : "task.restore", id, cloudVersion, new { }, cancellationToken).ConfigureAwait(false);
                mutationId = entry.MutationId;
                if (!permanently)
                    await WorkspaceExecuteAsync(connection, """
                        DELETE FROM personal_cloud_tombstones WHERE instance_id=@i AND product='tasks' AND entity_id=@id;
                        """, cancellationToken, ("@i", instanceId), ("@id", id)).ConfigureAwait(false);
            }
            if (permanently)
            {
                await WorkspaceExecuteAsync(connection, "DELETE FROM tasks WHERE id=@id", cancellationToken, ("@id", id)).ConfigureAwait(false);
                continue;
            }
            await WorkspaceExecuteAsync(connection, """
                WITH eligible_projects AS (
                    SELECT p.id,p.space_id FROM projects p JOIN spaces s ON s.id=p.space_id
                    WHERE s.is_archived=0 AND NOT EXISTS(
                        SELECT 1 FROM personal_cloud_workspace_records w WHERE w.kind='projects'
                          AND w.entity_id=p.id AND json_extract(w.canonical_json,'$.deletedAt') IS NOT NULL)
                ), live_parent AS (
                    SELECT p.space_id FROM tasks p JOIN spaces s ON s.id=p.space_id
                    WHERE p.id=(SELECT parent_id FROM tasks WHERE id=@id) AND s.is_archived=0
                      AND NOT EXISTS(SELECT 1 FROM recently_deleted_tasks WHERE task_id=p.id)
                      AND NOT EXISTS(SELECT 1 FROM personal_cloud_tombstones WHERE entity_id=p.id)
                ), destination AS (
                    SELECT COALESCE((SELECT space_id FROM live_parent WHERE @sameDeletion),
                        (SELECT space_id FROM eligible_projects WHERE id=@project),
                        (SELECT space_id FROM live_parent),
                        (SELECT s.id FROM spaces s JOIN tasks t ON t.space_id=s.id WHERE t.id=@id AND s.is_archived=0),
                        (SELECT s.id FROM spaces s WHERE s.id='space_default' AND s.is_archived=0),
                        (SELECT MIN(s.id) FROM spaces s WHERE s.is_archived=0)) AS space_id
                )
                UPDATE tasks SET
                  space_id=COALESCE((SELECT space_id FROM destination),space_id),
                  project_id=(SELECT p.id FROM eligible_projects p WHERE p.id=@project
                      AND p.space_id=(SELECT space_id FROM destination)),
                  workflow_status=CASE WHEN @project IS NOT NULL AND NOT EXISTS
                    (SELECT 1 FROM eligible_projects p WHERE p.id=@project AND p.space_id=(SELECT space_id FROM destination))
                    THEN 'inbox' ELSE workflow_status END,
                  revision=revision+1
                WHERE id=@id;
                UPDATE tasks SET parent_id=NULL WHERE id=@id AND parent_id IS NOT NULL AND (
                    NOT EXISTS(SELECT 1 FROM tasks p WHERE p.id=tasks.parent_id) OR EXISTS(
                    SELECT 1 FROM tasks p WHERE p.id=tasks.parent_id AND p.space_id<>tasks.space_id
                      AND NOT EXISTS(SELECT 1 FROM recently_deleted_tasks WHERE task_id=p.id)
                      AND NOT EXISTS(SELECT 1 FROM personal_cloud_tombstones WHERE entity_id=p.id)));
                DELETE FROM task_labels WHERE task_id=@id AND label_id IN(
                    SELECT l.id FROM labels l JOIN tasks t ON t.id=@id WHERE l.space_id<>t.space_id);
                DELETE FROM recently_deleted_tasks WHERE task_id=@id;
                """, cancellationToken, ("@id", id), ("@project", projectId),
                ("@sameDeletion", parentId is not null && deletedAtById.TryGetValue(parentId, out var parentDeletedAt) && parentDeletedAt == deletedAt)).ConfigureAwait(false);
            var move = connection.CreateCommand();
            move.CommandText = """
                WITH RECURSIVE tree(id) AS (
                    SELECT @id UNION SELECT t.id FROM tasks t JOIN tree p ON t.parent_id=p.id
                    WHERE NOT EXISTS(SELECT 1 FROM recently_deleted_tasks WHERE task_id=t.id)
                      AND NOT EXISTS(SELECT 1 FROM personal_cloud_tombstones WHERE entity_id=t.id)
                ), target(space_id) AS (SELECT space_id FROM tasks WHERE id=@id)
                UPDATE tasks SET space_id=(SELECT space_id FROM target),
                    project_id=CASE WHEN EXISTS(SELECT 1 FROM projects p WHERE p.id=tasks.project_id
                        AND p.is_archived=0 AND p.status<>'archived' AND p.space_id=(SELECT space_id FROM target))
                        THEN project_id ELSE NULL END,
                    revision=revision+1
                WHERE id IN(SELECT id FROM tree) AND id<>@id AND space_id<>(SELECT space_id FROM target)
                RETURNING id
                """;
            move.Parameters.AddWithValue("@id", id);
            var moved = new List<string>();
            await using (var reader = await move.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    moved.Add(reader.GetString(0));
            foreach (var childId in moved)
            {
                await WorkspaceExecuteAsync(connection, """
                    DELETE FROM task_labels WHERE task_id=@id AND label_id IN(
                        SELECT l.id FROM labels l JOIN tasks t ON t.id=@id WHERE l.space_id<>t.space_id)
                    """, cancellationToken, ("@id", childId)).ConfigureAwait(false);
                if (instanceId is not null && mutationId is not null &&
                    await ReadPersonalCloudEntityVersionAsync(connection, instanceId, childId, cancellationToken).ConfigureAwait(false) is { } childVersion)
                    await SaveIndirectWorkspaceVersionAsync(connection, instanceId, "tasks", childId, mutationId, childVersion, cancellationToken).ConfigureAwait(false);
            }
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return entries.Count;
    }

    private static async Task ApplyCloudTaskTombstoneAsync(SqliteConnection connection, string instanceId,
        PersonalCloudTaskDeletedChange deleted, bool recordTrash, CancellationToken cancellationToken)
    {
        var deletedAt = ParseProtocolTimestamp(deleted.Payload.Task.DeletedAt);
        await WorkspaceExecuteAsync(connection, """
            INSERT INTO personal_cloud_tombstones(instance_id,product,entity_id,entity_version,deleted_at,purge_after)
            VALUES(@i,'tasks',@e,@v,@a,NULL)
            ON CONFLICT(instance_id,product,entity_id) DO UPDATE SET
              entity_version=excluded.entity_version,deleted_at=excluded.deleted_at
            WHERE personal_cloud_tombstones.entity_version<=excluded.entity_version
            """, cancellationToken, ("@i", instanceId), ("@e", deleted.EntityId), ("@v", deleted.EntityVersion),
            ("@a", deletedAt.ToUnixTimeMilliseconds())).ConfigureAwait(false);
        if (recordTrash && deleted.Payload.Restorable)
            await RecordRecentlyDeletedSubtreeAsync(connection, deleted.EntityId, deleted.EntityId, deletedAt, cancellationToken).ConfigureAwait(false);
    }

    private static Task RecordRecentlyDeletedSubtreeAsync(SqliteConnection connection, string id, string rootId,
        DateTimeOffset deletedAt, CancellationToken cancellationToken) =>
        WorkspaceExecuteAsync(connection, """
            INSERT OR IGNORE INTO recently_deleted_tasks(task_id,root_id,deleted_at,project_id)
            SELECT id,@root,@at,project_id FROM tasks WHERE id=@id
            """, cancellationToken, ("@id", id), ("@root", rootId), ("@at", deletedAt.ToUnixTimeMilliseconds()));
}
