using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Core.Sync;

namespace Openza.Tasks.Core.Data;

public sealed record LabelScopeRemoval(string SpaceName, int Count);

public sealed partial class SqliteTaskStore
{
    private static async Task<TaskItem> AttachTodoistSourceLabelsAsync(
        SqliteConnection connection, ProviderSourceItem source, TaskItem task, CancellationToken cancellationToken)
    {
        if (source.IntegrationId != IntegrationIds.Todoist) return task;
        var labels = new List<LabelItem>();
        foreach (var name in ProviderSourceRoutingPolicy.ReadSourceLabels(source.SnapshotJson)
            .Select(name => name.Trim()).Where(name => name.Length != 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(32))
        {
            var label = new LabelItem { Id = $"label_{Guid.NewGuid():N}", Name = name, SpaceId = task.SpaceId };
            var id = await ResolveAndUpsertLabelCoreAsync(connection, label, cancellationToken).ConfigureAwait(false);
            var command = connection.CreateCommand();
            command.CommandText = """
                SELECT id,external_id,integration_id,provider_connection_id,name,color,description,
                       sort_order,is_favorite,provider_metadata,created_at,space_id FROM labels WHERE id=@id
                """;
            command.Parameters.AddWithValue("@id", id);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) labels.Add(ReadLabel(reader));
        }
        return task with { Labels = labels };
    }

    public async Task<IReadOnlyList<LabelScopeRemoval>> GetLabelScopeRemovalsAsync(
        string labelId, string? spaceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ReadLabelScopeRemovalsAsync(connection, labelId, spaceId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<LabelScopeRemoval>> ChangeLabelScopeAsync(
        LabelItem label, bool force, CancellationToken cancellationToken = default, PersonalCloudConnectionProfile? cloud = null)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (await FindLabelIdByNameAsync(connection, label, cancellationToken).ConfigureAwait(false) is not null)
            throw new ArgumentException("A visible label with that name already exists.", nameof(label));
        var removals = await ReadLabelScopeRemovalsAsync(connection, label.Id, label.SpaceId, cancellationToken).ConfigureAwait(false);
        if (!force && removals.Count != 0)
            return removals;
        if (cloud is not null)
        {
            var entry = (await AppendLabelScopeAsync(connection, label, cloud.InstanceId, cloud.DeviceId, force, cancellationToken).ConfigureAwait(false))!;
            await WorkspaceExecuteAsync(connection, """
                INSERT INTO personal_cloud_workspace_indirect_versions(instance_id,kind,entity_id,mutation_id,entity_version)
                SELECT @i,'label_dependency',task_id,@m,0 FROM task_labels WHERE label_id=@id
                """, cancellationToken, ("@i", cloud.InstanceId), ("@m", entry.MutationId), ("@id", label.Id)).ConfigureAwait(false);
            if (label.SpaceId is not null && removals.Count != 0)
            {
                var command = connection.CreateCommand();
                command.CommandText = "SELECT task_id FROM task_labels JOIN tasks ON tasks.id=task_id WHERE label_id=@id AND space_id<>@space AND NOT EXISTS(SELECT 1 FROM recently_deleted_tasks r WHERE r.task_id=tasks.id)";
                command.Parameters.AddWithValue("@id", label.Id);
                command.Parameters.AddWithValue("@space", label.SpaceId);
                var affectedTaskIds = new List<string>();
                await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                        affectedTaskIds.Add(reader.GetString(0));
                foreach (var taskId in affectedTaskIds)
                    if (await ReadPersonalCloudEntityVersionAsync(connection, cloud.InstanceId, taskId, cancellationToken).ConfigureAwait(false) is { } version)
                        await SaveIndirectWorkspaceVersionAsync(connection, cloud.InstanceId, "tasks", taskId, entry.MutationId, version, cancellationToken).ConfigureAwait(false);
            }
        }
        if (label.SpaceId is not null && removals.Count != 0)
        {
            await WorkspaceExecuteAsync(connection, """
                UPDATE tasks SET revision=revision+1,updated_at=@now
                WHERE space_id<>@space AND id IN(SELECT task_id FROM task_labels WHERE label_id=@id)
                  AND id NOT IN(SELECT task_id FROM recently_deleted_tasks);
                DELETE FROM task_labels WHERE label_id=@id AND task_id IN(SELECT id FROM tasks WHERE space_id<>@space)
                  AND task_id NOT IN(SELECT task_id FROM recently_deleted_tasks);
                """, cancellationToken, ("@now", ToDbDate(DateTimeOffset.UtcNow)), ("@space", label.SpaceId), ("@id", label.Id)).ConfigureAwait(false);
        }
        await UpsertLabelCoreAsync(connection, label, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return [];
    }

    private static async Task<PersonalCloudK1OutboxEntry?> AppendLabelScopeAsync(SqliteConnection connection, LabelItem label, string instanceId,
        string deviceId, bool allowRemoval, CancellationToken cancellationToken, bool onlyIfUnknown = false)
    {
        var version = await WorkspaceVersionAsync(connection, instanceId, "labels", label.Id, cancellationToken).ConfigureAwait(false);
        if (onlyIfUnknown && version is not null) return null;
        return await AppendWorkspaceMutationAsync(connection, instanceId, deviceId, "label.put", label.Id, version,
            new { label = new { name = label.Name, spaceId = label.SpaceId, allowRemoval } }, cancellationToken).ConfigureAwait(false);
    }

    // Cloud labels at version 0 have no record of their own, so bootstrap and pull note them as "cloudLabels".
    private static async Task<bool> CloudHasLabelAsync(SqliteConnection connection, string instanceId, string labelId,
        CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS(SELECT 1 FROM personal_cloud_workspace_records
                    WHERE instance_id=@i AND kind='cloudLabels' AND entity_id=@l)
                OR EXISTS(SELECT 1 FROM personal_cloud_workspace_records r, json_each(r.canonical_json,'$.labels') l
                    WHERE r.instance_id=@i AND r.kind='tasks' AND json_extract(l.value,'$.id')=@l)
                OR EXISTS(SELECT 1 FROM personal_cloud_outbox WHERE instance_id=@i AND acknowledged_at IS NOT NULL
                    AND operation='task.addLabel' AND json_extract(canonical_json,'$.payload.label.id')=@l)
                OR EXISTS(SELECT 1 FROM personal_cloud_outbox o, json_each(o.canonical_json,'$.payload.task.labels') l
                    WHERE o.instance_id=@i AND o.acknowledged_at IS NOT NULL AND o.operation='task.createRich'
                      AND json_extract(l.value,'$.id')=@l)
            """;
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@l", labelId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0;
    }

    public async Task QueueScopedLabelAsync(LabelItem label, PersonalCloudConnectionProfile cloud, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await AppendLabelScopeAsync(connection, label, cloud.InstanceId, cloud.DeviceId, false, cancellationToken, onlyIfUnknown: true).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    // Tasks in Recently deleted are not counted or changed: restoring one removes labels outside its Space.
    private static async Task<IReadOnlyList<LabelScopeRemoval>> ReadLabelScopeRemovalsAsync(
        SqliteConnection connection, string labelId, string? spaceId, CancellationToken cancellationToken)
    {
        if (spaceId is null) return [];
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT spaces.name, count(*) FROM task_labels
            JOIN tasks ON tasks.id=task_labels.task_id JOIN spaces ON spaces.id=tasks.space_id
            WHERE label_id=@id AND tasks.space_id<>@space
              AND NOT EXISTS(SELECT 1 FROM recently_deleted_tasks r WHERE r.task_id=tasks.id)
            GROUP BY spaces.id, spaces.name ORDER BY spaces.name, spaces.id
            """;
        command.Parameters.AddWithValue("@id", labelId);
        command.Parameters.AddWithValue("@space", spaceId);
        var removals = new List<LabelScopeRemoval>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            removals.Add(new(reader.GetString(0), reader.GetInt32(1)));
        return removals;
    }

    private static Task RemoveOutOfScopeTaskLabelsAsync(
        SqliteConnection connection, string taskId, string spaceId, CancellationToken cancellationToken) =>
        WorkspaceExecuteAsync(connection, """
            DELETE FROM task_labels WHERE task_id=@id
                AND label_id IN(SELECT id FROM labels WHERE space_id<>@space)
            """, cancellationToken, ("@id", taskId), ("@space", spaceId));

    private static Task RemoveOutOfScopeTaskTreeLabelsAsync(
        SqliteConnection connection, string taskId, string spaceId, CancellationToken cancellationToken) =>
        WorkspaceExecuteAsync(connection, """
            WITH RECURSIVE moved(id) AS(
                SELECT @id UNION SELECT t.id FROM tasks t JOIN moved ON moved.id=t.parent_id
            )
            DELETE FROM task_labels WHERE task_id IN(SELECT id FROM moved)
                AND label_id IN(SELECT id FROM labels WHERE space_id<>@space)
            """, cancellationToken, ("@id", taskId), ("@space", spaceId));
}
