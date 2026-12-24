using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Core.Data;

public sealed partial class SqliteTaskStore
{
    private DateTimeOffset RecentlyDeletedCutoff => _timeProvider.GetUtcNow().AddDays(-30);

    /// <summary>A problem that did not stop the database opening. Hosts must show it to the user.</summary>
    public string? StartupWarning { get; private set; }

    // Housekeeping must never keep the user out of their tasks, so each row is removed on its
    // own and a failure is reported instead of thrown. The next start tries again.
    private async Task PurgeExpiredRecentlyDeletedAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        StartupWarning = null;
        SqliteException? failure = null;
        try
        {
            var cutoff = RecentlyDeletedCutoff.ToUnixTimeMilliseconds();
            foreach (var id in await ReadExpiredTaskIdsAsync(connection, cutoff, null, cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    // Another process may have restored or changed the task since the rows were selected,
                    // so check it again while holding the write lock.
                    await using var transaction = connection.BeginTransaction(deferred: false);
                    if ((await ReadExpiredTaskIdsAsync(connection, cutoff, id, cancellationToken).ConfigureAwait(false)).Count == 0) continue;
                    await DeleteTaskRowAsync(connection, id, cancellationToken).ConfigureAwait(false);
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                }
                // Another process holding the database would make every remaining row wait too.
                catch (SqliteException exception) when (exception.SqliteErrorCode is not (5 or 6))
                {
                    failure = exception;
                }
            }
        }
        catch (SqliteException exception)
        {
            failure = exception;
        }
        if (failure is null) return;
        StartupWarning = "Some expired tasks could not be removed from Recently deleted. Openza will try again the next time it starts.";
        Trace.TraceWarning("Recently deleted cleanup failed: SQLite error {0}/{1}: {2}",
            failure.SqliteErrorCode, failure.SqliteExtendedErrorCode, failure.Message);
    }

    private static async Task<IReadOnlyList<string>> ReadExpiredTaskIdsAsync(SqliteConnection connection, long cutoff, string? taskId,
        CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT trash.task_id FROM recently_deleted_tasks trash
            WHERE trash.deleted_at<=@cutoff AND (@id IS NULL OR trash.task_id=@id) AND NOT ({UnsettledTaskSql("trash.task_id")})
            """;
        command.Parameters.AddWithValue("@cutoff", cutoff);
        command.Parameters.AddWithValue("@id", (object?)taskId ?? DBNull.Value);
        var ids = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            ids.Add(reader.GetString(0));
        return ids;
    }

    // No purge may remove a task while this holds: its row can be the only copy of the user's change.
    private static string UnsettledTaskSql(string taskId) => $"""
        EXISTS(SELECT 1 FROM personal_cloud_outbox o WHERE o.entity_id={taskId} AND o.acknowledged_at IS NULL AND o.operation<>'task.purge')
        OR EXISTS(SELECT 1 FROM personal_cloud_task_conflicts c WHERE c.entity_id={taskId})
        OR EXISTS(SELECT 1 FROM personal_cloud_workspace_indirect_versions v JOIN personal_cloud_task_conflicts c ON c.mutation_id=v.mutation_id
            WHERE v.kind='tasks' AND v.entity_id={taskId})
        """;

    private static async Task<bool> IsTaskUnsettledAsync(SqliteConnection connection, string taskId, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = $"SELECT {UnsettledTaskSql("@id")}";
        command.Parameters.AddWithValue("@id", taskId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0;
    }

    private static PersonalCloudK0ContractException UnsettledTaskException() => new("pending_intents",
        "Nothing was deleted. This task or one of its subtasks has changes that have not synced yet, or a sync conflict. Sync and resolve any conflict, then try again.");

    // provider_source_items and sync_item_links reference tasks without an ON DELETE action.
    private static async Task ClearTaskReferencesAsync(SqliteConnection connection, string taskId, CancellationToken cancellationToken)
    {
        await WorkspaceExecuteAsync(connection, """
            UPDATE sync_item_links SET local_task_id=NULL,updated_at=@now WHERE local_task_id=@id;
            UPDATE provider_source_items SET adopted_task_id=NULL,updated_at=@now,
              adoption_state=CASE WHEN adoption_state=@adopted THEN @missing ELSE adoption_state END
              WHERE adopted_task_id=@id;
            """, cancellationToken, ("@id", taskId), ("@now", ToDbDate(DateTimeOffset.UtcNow)),
            ("@adopted", ProviderSourceAdoptionStates.Adopted), ("@missing", ProviderSourceAdoptionStates.Missing)).ConfigureAwait(false);
        await ClearPendingProviderWritesForDeletedTaskAsync(connection, taskId, cancellationToken).ConfigureAwait(false);
    }

    private static async Task DeleteTaskRowAsync(SqliteConnection connection, string taskId, CancellationToken cancellationToken)
    {
        await ClearTaskReferencesAsync(connection, taskId, cancellationToken).ConfigureAwait(false);
        await WorkspaceExecuteAsync(connection, "DELETE FROM tasks WHERE id=@id", cancellationToken, ("@id", taskId)).ConfigureAwait(false);
    }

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
        IReadOnlyList<string>? visibleIds = null, ICollection<string>? keptIds = null)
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
        var kept = 0;
        foreach (var (id, projectId, version, parentId, deletedAt) in permanently ? entries : entries.OrderBy(entry => Depth(entry.Id)).AsEnumerable())
        {
            if (permanently && await IsTaskUnsettledAsync(connection, id, cancellationToken).ConfigureAwait(false))
            {
                if (taskId is not null) throw UnsettledTaskException();
                kept++;
                keptIds?.Add(id);
                continue;
            }
            string? mutationId = null;
            if (version is { } cloudVersion && instanceId is not null && deviceId is not null)
            {
                var entry = await AppendWorkspaceMutationAsync(connection, instanceId, deviceId,
                    permanently ? "task.purge" : "task.restore", id, cloudVersion, new { }, cancellationToken).ConfigureAwait(false);
                mutationId = entry.MutationId;
                // The cached deleted record stays until the cloud accepts the restore, so a rejected
                // restore can still be settled as deleted.
                if (!permanently)
                    await WorkspaceExecuteAsync(connection,
                        "DELETE FROM personal_cloud_tombstones WHERE instance_id=@i AND product='tasks' AND entity_id=@id",
                        cancellationToken, ("@i", instanceId), ("@id", id)).ConfigureAwait(false);
            }
            if (permanently)
            {
                await DeleteTaskRowAsync(connection, id, cancellationToken).ConfigureAwait(false);
                continue;
            }
            // A cloud that is not connected now still has the task as deleted. Its mark would hide the task,
            // so keep that only in the cached record. Pairing with that cloud again sends the restore.
            await WorkspaceExecuteAsync(connection, """
                INSERT INTO personal_cloud_workspace_records(instance_id,kind,entity_id,entity_version,canonical_json)
                SELECT instance_id,'tasks',entity_id,entity_version,json_object('deletedAt',strftime('%Y-%m-%dT%H:%M:%fZ',deleted_at/1000.0,'unixepoch'),
                    'entityVersion',entity_version,'id',entity_id)
                FROM personal_cloud_tombstones WHERE product='tasks' AND entity_id=@id
                ON CONFLICT(instance_id,kind,entity_id) DO UPDATE SET entity_version=excluded.entity_version,
                  canonical_json=json_set(canonical_json,'$.entityVersion',excluded.entity_version,
                    '$.deletedAt',json_extract(excluded.canonical_json,'$.deletedAt'))
                WHERE personal_cloud_workspace_records.entity_version<=excluded.entity_version;
                DELETE FROM personal_cloud_tombstones WHERE product='tasks' AND entity_id=@id;
                """, cancellationToken, ("@id", id)).ConfigureAwait(false);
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
        return entries.Count - kept;
    }

    /// <summary>
    /// Queues the restores that were made while this cloud was not connected. Without them the task stays deleted
    /// in the cloud, and the cloud's own clean-up later erases it here too. Run before the first sync after pairing.
    /// </summary>
    public async Task<int> StageUnconnectedTaskRestoresAsync(string instanceId, string deviceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT r.canonical_json FROM personal_cloud_workspace_records r JOIN tasks t ON t.id=r.entity_id
            WHERE r.instance_id=@i AND r.kind='tasks' AND json_extract(r.canonical_json,'$.deletedAt') IS NOT NULL
              AND NOT EXISTS(SELECT 1 FROM recently_deleted_tasks WHERE task_id=r.entity_id)
              AND NOT EXISTS(SELECT 1 FROM personal_cloud_tombstones WHERE instance_id=@i AND product='tasks' AND entity_id=r.entity_id)
              AND NOT EXISTS(SELECT 1 FROM personal_cloud_entity_versions e WHERE e.instance_id=@i AND e.product='tasks'
                AND e.entity_id=r.entity_id AND e.entity_version>r.entity_version)
              AND NOT EXISTS(SELECT 1 FROM personal_cloud_outbox WHERE instance_id=@i AND entity_id=r.entity_id AND acknowledged_at IS NULL)
              AND NOT EXISTS(SELECT 1 FROM personal_cloud_task_conflicts WHERE instance_id=@i AND entity_id=r.entity_id)
            """;
        command.Parameters.AddWithValue("@i", instanceId);
        var records = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var record = JsonNode.Parse(reader.GetString(0))!.AsObject();
                records[record["id"]!.GetValue<string>()] = record;
            }
        if (records.Count == 0) return 0;
        var tasks = (await ReadTasksAsync(connection, cancellationToken).ConfigureAwait(false)).ToDictionary(task => task.Id, StringComparer.Ordinal);
        int Depth(string id)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (seen.Add(id) && tasks.TryGetValue(id, out var task) && task.ParentId is { } parent) id = parent;
            return seen.Count;
        }
        var canPatch = await WorkspaceEnabledAsync(connection, instanceId, cancellationToken).ConfigureAwait(false);
        foreach (var (id, record) in records.OrderBy(entry => Depth(entry.Key)))
        {
            var version = record["entityVersion"]!.GetValue<long>();
            await AppendWorkspaceMutationAsync(connection, instanceId, deviceId, "task.restore", id, version, new { }, cancellationToken).ConfigureAwait(false);
            // The cloud answers with its own copy, which would replace edits made since the restore.
            var edits = canPatch && tasks.TryGetValue(id, out var task) ? ChangedTaskFields(task, record) : [];
            if (edits.Count > 0)
                await AppendWorkspaceMutationAsync(connection, instanceId, deviceId, "task.patch", id, ++version, new { fields = edits }, cancellationToken).ConfigureAwait(false);
            // Finishing a repeating task also made its next round here, so the cloud must not reopen the finished one.
            // The connected app decides for a linked task.
            if (!tasks.TryGetValue(id, out var current) || current.SourceIntegrationId is not null) continue;
            var completedInCloud = WText(JsonSerializer.SerializeToElement(record), "completionState");
            if (current.IsCompleted && completedInCloud == "open")
                await AppendWorkspaceMutationAsync(connection, instanceId, deviceId, "task.complete", id, version + 1,
                    new { completedAt = PersonalCloudK0Mapper.FormatTimestamp(current.CompletedAt ?? DateTimeOffset.UtcNow) }, cancellationToken).ConfigureAwait(false);
            else if (current.IsOpen && completedInCloud == "completed")
                await AppendWorkspaceMutationAsync(connection, instanceId, deviceId, "task.reopen", id, version + 1,
                    new { reopenedAt = PersonalCloudK0Mapper.FormatTimestamp(DateTimeOffset.UtcNow) }, cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return records.Count;
    }

    private static JsonObject ChangedTaskFields(TaskItem task, JsonObject record)
    {
        var fields = JsonSerializer.SerializeToNode(new Dictionary<string, object?>
        {
            ["title"] = task.Title, ["notes"] = task.Notes, ["workflowStatus"] = task.WorkflowStatus.ToStorageValue(), ["priority"] = task.Priority,
            ["plannedOn"] = task.PlannedAt is null ? DayString(task.PlannedOn) : null, ["plannedAt"] = MomentString(task.PlannedAt),
            ["deadlineOn"] = task.DeadlineAt is null ? DayString(task.DeadlineOn) : null, ["deadlineAt"] = MomentString(task.DeadlineAt),
            ["scheduledStart"] = MomentString(task.ScheduledStart), ["scheduledEnd"] = MomentString(task.ScheduledEnd),
            ["durationMinutes"] = task.DurationMinutes, ["recurrenceRule"] = task.RecurrenceRule,
        })!.AsObject();
        // The connected app owns the title of a linked task.
        if (task.SourceIntegrationId is not null) fields.Remove("title");
        bool Differs(string name) => record.ContainsKey(name) && !JsonNode.DeepEquals(fields[name], record[name]);
        // A date is a day or an exact time, so both halves go together.
        var planned = Differs("plannedOn") || Differs("plannedAt");
        var deadline = Differs("deadlineOn") || Differs("deadlineAt");
        foreach (var name in fields.Select(field => field.Key).ToArray())
            if (!(name.StartsWith("planned", StringComparison.Ordinal) ? planned : name.StartsWith("deadline", StringComparison.Ordinal) ? deadline : Differs(name)))
                fields.Remove(name);
        return fields;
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
        await SaveDeletedTaskRecordAsync(connection, instanceId, deleted.EntityId, deleted.EntityVersion, deletedAt, purged: false, cancellationToken).ConfigureAwait(false);
        if (recordTrash && deleted.Payload.Restorable)
            await RecordRecentlyDeletedSubtreeAsync(connection, deleted.EntityId, deleted.EntityId, deletedAt, cancellationToken).ConfigureAwait(false);
    }

    // Keeps the cached cloud record in step with a deletion the cloud has confirmed. A record left live
    // here would bring the task back when a conflict is settled with the cloud version.
    private static async Task SaveDeletedTaskRecordAsync(SqliteConnection connection, string instanceId, string id, long version,
        DateTimeOffset deletedAt, bool purged, CancellationToken cancellationToken)
    {
        if (!await WorkspaceEnabledAsync(connection, instanceId, cancellationToken).ConfigureAwait(false)) return;
        var cached = await ReadWorkspaceRecordAsync(connection, instanceId, "tasks", id, cancellationToken).ConfigureAwait(false);
        if (cached is { } newer && newer.GetProperty("entityVersion").GetInt64() > version) return;
        var record = cached is { } known ? JsonNode.Parse(known.GetRawText())!.AsObject() : new JsonObject();
        // A purged task keeps only what the conflict card needs to name it.
        if (purged) record = new JsonObject { ["title"] = record["title"]?.DeepClone(), ["purged"] = true };
        record["id"] = id;
        record["entityVersion"] = version;
        record["deletedAt"] = PersonalCloudK0Mapper.FormatTimestamp(deletedAt);
        await WorkspaceExecuteAsync(connection, """
            INSERT INTO personal_cloud_workspace_records(instance_id,kind,entity_id,entity_version,canonical_json)
            VALUES(@i,'tasks',@id,@v,@j) ON CONFLICT(instance_id,kind,entity_id) DO UPDATE SET
              entity_version=excluded.entity_version,canonical_json=excluded.canonical_json
            """, cancellationToken, ("@i", instanceId), ("@id", id), ("@v", version),
            ("@j", PersonalCloudK0Codec.Canonicalize(record.ToJsonString()))).ConfigureAwait(false);
    }

    // The tombstone at the purge version, with no cached record, is all that remains of a purged task.
    private static async Task RemovePurgedTaskAsync(SqliteConnection connection, string instanceId, string id, long version,
        DateTimeOffset purgedAt, CancellationToken cancellationToken)
    {
        await DeleteTaskRowAsync(connection, id, cancellationToken).ConfigureAwait(false);
        await WorkspaceExecuteAsync(connection, """
            DELETE FROM personal_cloud_workspace_records WHERE instance_id=@i AND kind='tasks' AND entity_id=@id AND entity_version<=@v;
            INSERT INTO personal_cloud_tombstones(instance_id,product,entity_id,entity_version,deleted_at,purge_after)
            VALUES(@i,'tasks',@id,@v,@at,@at) ON CONFLICT(instance_id,product,entity_id) DO UPDATE SET
              entity_version=excluded.entity_version,purge_after=excluded.purge_after
            """, cancellationToken, ("@i", instanceId), ("@id", id), ("@v", version), ("@at", purgedAt.ToUnixTimeMilliseconds())).ConfigureAwait(false);
    }

    // projectId is the original project when the row itself could not reference it.
    private static Task RecordRecentlyDeletedSubtreeAsync(SqliteConnection connection, string id, string rootId,
        DateTimeOffset deletedAt, CancellationToken cancellationToken, string? projectId = null) =>
        WorkspaceExecuteAsync(connection, """
            INSERT OR IGNORE INTO recently_deleted_tasks(task_id,root_id,deleted_at,project_id)
            SELECT id,@root,@at,COALESCE(project_id,@project) FROM tasks WHERE id=@id
            """, cancellationToken, ("@id", id), ("@root", rootId), ("@at", deletedAt.ToUnixTimeMilliseconds()), ("@project", projectId));

    private static async Task ApplyCloudTaskTrashAsync(SqliteConnection connection, string instanceId, PersonalCloudWorkspaceChange change,
        CancellationToken cancellationToken)
    {
        if (PersonalCloudWorkspaceCodec.Text(change.Payload, "taskTrash") == "purged")
        {
            var purgedAt = ParseProtocolTimestamp(change.ServerAcceptedAt);
            // The row and its unsent change stay visible; settling the conflict finishes the deletion.
            if (await IsTaskUnsettledAsync(connection, change.EntityId, cancellationToken).ConfigureAwait(false))
                await SaveDeletedTaskRecordAsync(connection, instanceId, change.EntityId, change.EntityVersion, purgedAt, purged: true, cancellationToken).ConfigureAwait(false);
            else
                await RemovePurgedTaskAsync(connection, instanceId, change.EntityId, change.EntityVersion, purgedAt, cancellationToken).ConfigureAwait(false);
        }
        else
            // A tombstone at or above this version is a newer delete, so its trash row stays. A stored
            // deleted record would otherwise make the restored record look like a resurrection.
            await WorkspaceExecuteAsync(connection, """
                DELETE FROM personal_cloud_tombstones WHERE instance_id=@i AND product='tasks' AND entity_id=@id AND entity_version<@v;
                DELETE FROM personal_cloud_workspace_records WHERE instance_id=@i AND kind='tasks' AND entity_id=@id AND entity_version<@v
                  AND json_extract(canonical_json,'$.deletedAt') IS NOT NULL;
                DELETE FROM recently_deleted_tasks WHERE task_id=@id
                  AND NOT EXISTS(SELECT 1 FROM personal_cloud_tombstones WHERE instance_id=@i AND product='tasks' AND entity_id=@id);
                """, cancellationToken, ("@i", instanceId), ("@id", change.EntityId), ("@v", change.EntityVersion)).ConfigureAwait(false);
        await UpsertPersonalCloudEntityVersionAsync(connection, instanceId, change.EntityId, change.EntityVersion, cancellationToken).ConfigureAwait(false);
    }
}
