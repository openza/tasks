using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Core.Data;

public sealed partial class SqliteTaskStore
{
    private sealed record LabelQueueEntry(string Id, string Operation, string EntityId, long? Sequence, string Json);

    private static Task SaveTaskMoveDependenciesAsync(SqliteConnection connection, string instanceId,
        string mutationId, IEnumerable<string?> references, CancellationToken cancellationToken) =>
        WorkspaceExecuteAsync(connection, """
            INSERT INTO personal_cloud_workspace_indirect_versions(instance_id,kind,entity_id,mutation_id,entity_version)
            SELECT @i,'move_dependency',value,@m,0 FROM json_each(@ids)
            """, cancellationToken, ("@i", instanceId), ("@m", mutationId),
            ("@ids", JsonSerializer.Serialize(references.OfType<string>().Distinct(StringComparer.Ordinal))));

    internal async Task<bool> HasDeferredProjectMovesAsync(string instanceId, string deviceId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS(SELECT 1 FROM personal_cloud_outbox WHERE instance_id=@i AND device_id=@d
              AND acknowledged_at IS NULL AND device_sequence IS NULL AND operation='project.move')
            """;
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@d", deviceId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0;
    }

    internal async Task<(IReadOnlyList<PersonalCloudK1OutboxEntry> Pending, bool Deferred)> PreparePersonalCloudLabelQueueAsync(
        string instanceId, string deviceId, bool supportsLabelSpaces, CancellationToken cancellationToken) =>
        await PreparePersonalCloudLabelQueueAsync(instanceId, deviceId, supportsLabelSpaces, false, cancellationToken).ConfigureAwait(false);

    internal async Task<(IReadOnlyList<PersonalCloudK1OutboxEntry> Pending, bool Deferred)> PreparePersonalCloudLabelQueueAsync(
        string instanceId, string deviceId, bool supportsLabelSpaces, bool supportsProjectMove,
        CancellationToken cancellationToken, bool supportsTaskTrash = false, bool supportsBulkTaskEdits = false, bool supportsSourceUnlink = true,
        bool supportsChecklistOrder = true)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (await HasProjectMoveConflictAsync(connection, instanceId, deviceId, cancellationToken).ConfigureAwait(false))
            return ([], false);
        var pending = await ReadLabelQueueAsync(connection, instanceId, deviceId, cancellationToken).ConfigureAwait(false);

        async Task<(IReadOnlyList<PersonalCloudK1OutboxEntry>, bool)> SnapshotAsync(bool deferred)
        {
            var ready = await ReadPendingPersonalCloudOutboxAsync(connection, instanceId, deviceId, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return (ready, deferred);
        }

        var waitingUnlinks = pending.Count == 0 ? [] : await ReadWaitingSourceUnlinksAsync(connection, instanceId, cancellationToken).ConfigureAwait(false);
        if (pending.Count == 0 || supportsLabelSpaces && supportsProjectMove && supportsTaskTrash && supportsBulkTaskEdits && supportsSourceUnlink && supportsChecklistOrder && waitingUnlinks.Count == 0 && pending.All(row => row.Sequence is not null))
            return await SnapshotAsync(false).ConfigureAwait(false);
        var dependencies = await ReadLabelQueueDependenciesAsync(connection, instanceId, deviceId, cancellationToken).ConfigureAwait(false);
        var heldEntities = new HashSet<string>(StringComparer.Ordinal);
        var held = new List<LabelQueueEntry>();
        var hadDeferred = pending.Any(row => row.Sequence is null);
        foreach (var row in pending)
        {
            var entities = LabelQueueEntities(row, dependencies);
            // The result of a request may be what the held uploads wait for, and it depends on none of them.
            var defer = row.Sequence is null || NeedsUpgrade(row) ||
                row.Operation is not ("externalCommand.confirm" or "externalCommand.reject") && entities.Overlaps(heldEntities);
            if (!defer) continue;
            held.Add(row);
            heldEntities.UnionWith(entities);
        }
        if (held.Count == 0) return await SnapshotAsync(false).ConfigureAwait(false);

        var command = connection.CreateCommand();
        command.CommandText = "SELECT next_device_sequence FROM personal_cloud_device_state WHERE instance_id=@i AND device_id=@d";
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@d", deviceId);
        var next = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
        var newlyHeld = held.Where(row => row.Sequence is not null).OrderBy(row => row.Sequence).ToArray();
        if (newlyHeld.Length != 0)
        {
            var ids = JsonSerializer.Serialize(newlyHeld.Select(row => row.Id));
            // Keep the envelopes in the same journal so optimistic overlays and pending-intent guards still see them.
            await WorkspaceExecuteAsync(connection, """
                UPDATE personal_cloud_outbox AS o
                SET deferred_label_seed=MAX(deferred_label_seed, EXISTS(SELECT 1 FROM personal_cloud_initial_sync s
                    WHERE s.instance_id=@i AND s.device_id=@d AND o.device_sequence<=s.seed_end_sequence)),
                    device_sequence=NULL
                WHERE mutation_id IN(SELECT value FROM json_each(@ids))
                """, cancellationToken, ("@i", instanceId), ("@d", deviceId), ("@ids", ids)).ConfigureAwait(false);
            var first = newlyHeld[0].Sequence!.Value;
            await WorkspaceExecuteAsync(connection, """
                UPDATE personal_cloud_initial_sync SET seed_end_sequence=seed_end_sequence-(
                    SELECT COUNT(*) FROM json_each(@sequences) WHERE value<=seed_end_sequence)
                WHERE instance_id=@i AND device_id=@d
                """, cancellationToken, ("@i", instanceId), ("@d", deviceId),
                ("@sequences", JsonSerializer.Serialize(newlyHeld.Select(row => row.Sequence!.Value)))).ConfigureAwait(false);
            var parkedIds = newlyHeld.Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
            var sequence = first;
            foreach (var row in pending.Where(row => row.Sequence >= first && !parkedIds.Contains(row.Id)).OrderBy(row => row.Sequence))
                await ResequenceLabelQueueEntryAsync(connection, row, sequence++, cancellationToken).ConfigureAwait(false);
            next -= newlyHeld.Length;
        }

        var blocked = held.Any(NeedsUpgrade);
        if (!blocked && (hadDeferred || newlyHeld.Length != 0))
        {
            foreach (var row in held)
                await ResequenceLabelQueueEntryAsync(connection, row with { Sequence = null }, next++, cancellationToken).ConfigureAwait(false);
        }
        await WorkspaceExecuteAsync(connection,
            "UPDATE personal_cloud_device_state SET next_device_sequence=@q WHERE instance_id=@i AND device_id=@d",
            cancellationToken, ("@i", instanceId), ("@d", deviceId), ("@q", next)).ConfigureAwait(false);
        return await SnapshotAsync(blocked).ConfigureAwait(false);

        bool NeedsUpgrade(LabelQueueEntry row) => row.Operation == "label.put" && !supportsLabelSpaces ||
            row.Operation == "project.move" && !supportsProjectMove ||
            !supportsTaskTrash && row.Operation is ("task.restore" or "task.purge") ||
            // The cloud can't restore a task that was linked when it was deleted, so the deletion waits with the unlink.
            (!supportsSourceUnlink || waitingUnlinks.Contains(row.Id)) && row.Operation == PersonalCloudK0Protocol.SourceUnlinkOperation &&
                pending.Any(later => later.Operation == "task.delete" && later.EntityId == row.EntityId) ||
            !supportsBulkTaskEdits && row.Operation == "task.patch" && IsBulkTaskPatch(row.Json) ||
            // A checklist order waits on this computer until the cloud can keep it.
            !supportsChecklistOrder && row.Operation == "task.patch" && IsChecklistOrderPatch(row.Json);
    }

    private static async Task<List<LabelQueueEntry>> ReadLabelQueueAsync(SqliteConnection connection, string instanceId, string deviceId,
        CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT mutation_id,operation,entity_id,device_sequence,canonical_json FROM personal_cloud_outbox
            WHERE instance_id=@i AND device_id=@d AND product='tasks' AND acknowledged_at IS NULL
              AND EXISTS(SELECT 1 FROM personal_cloud_outbox
                  WHERE instance_id=@i AND device_id=@d AND product='tasks' AND acknowledged_at IS NULL
                    AND (operation IN ('label.put','project.move','task.restore','task.purge','task.patch','source.unlink') OR device_sequence IS NULL))
            ORDER BY local_sequence
            """;
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@d", deviceId);
        var pending = new List<LabelQueueEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            pending.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetInt64(3), reader.GetString(4)));
        return pending;
    }

    private static HashSet<string> LabelQueueEntities(LabelQueueEntry row, Dictionary<string, HashSet<string>> dependencies)
    {
        var entities = dependencies.GetValueOrDefault(row.Id) ?? new HashSet<string>(StringComparer.Ordinal);
        entities.Add(row.EntityId);
        AddLabelQueuePayloadDependencies(row, entities);
        return entities;
    }

    // Follows the held queue from the waiting unlinks, in the same way as the hold itself spread.
    private static async Task<long> CountHeldForTaskLinkAsync(SqliteConnection connection, string instanceId, string deviceId, CancellationToken cancellationToken)
    {
        var waitingUnlinks = await ReadWaitingSourceUnlinksAsync(connection, instanceId, cancellationToken).ConfigureAwait(false);
        if (waitingUnlinks.Count == 0) return 0;
        var held = (await ReadLabelQueueAsync(connection, instanceId, deviceId, cancellationToken).ConfigureAwait(false)).Where(row => row.Sequence is null).ToArray();
        if (!held.Any(row => waitingUnlinks.Contains(row.Id))) return 0;
        var dependencies = await ReadLabelQueueDependenciesAsync(connection, instanceId, deviceId, cancellationToken).ConfigureAwait(false);
        var linked = new HashSet<string>(StringComparer.Ordinal);
        var count = 0;
        foreach (var row in held)
        {
            var entities = LabelQueueEntities(row, dependencies);
            if (!waitingUnlinks.Contains(row.Id) && !entities.Overlaps(linked)) continue;
            linked.UnionWith(entities);
            count++;
        }
        return count;
    }

    internal async Task<bool> HasDeferredBulkTaskEditsAsync(string instanceId, string deviceId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT canonical_json FROM personal_cloud_outbox WHERE instance_id=@i AND device_id=@d
              AND acknowledged_at IS NULL AND device_sequence IS NULL AND operation='task.patch'
            """;
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@d", deviceId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            if (IsBulkTaskPatch(reader.GetString(0))) return true;
        return false;
    }

    internal async Task<bool> HasDeferredChecklistOrdersAsync(string instanceId, string deviceId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT canonical_json FROM personal_cloud_outbox WHERE instance_id=@i AND device_id=@d
              AND acknowledged_at IS NULL AND device_sequence IS NULL AND operation='task.patch'
            """;
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@d", deviceId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            if (IsChecklistOrderPatch(reader.GetString(0))) return true;
        return false;
    }

    private static bool IsChecklistOrderPatch(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("payload").TryGetProperty("fields", out var fields) &&
            fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty("checklistOrder", out _);
    }

    private static bool IsBulkTaskPatch(string json)
    {
        using var document = JsonDocument.Parse(json);
        var payload = document.RootElement.GetProperty("payload");
        return payload.TryGetProperty("labelIds", out _) || payload.TryGetProperty("parentId", out _);
    }

    private static async Task<Dictionary<string, HashSet<string>>> ReadLabelQueueDependenciesAsync(
        SqliteConnection connection, string instanceId, string deviceId, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = """
            WITH pending AS (
                SELECT mutation_id,operation,entity_id FROM personal_cloud_outbox
                WHERE instance_id=@i AND device_id=@d AND acknowledged_at IS NULL
            )
            SELECT p.mutation_id,v.entity_id FROM pending p
                JOIN personal_cloud_workspace_indirect_versions v ON v.instance_id=@i AND v.mutation_id=p.mutation_id
            UNION ALL
            SELECT p.mutation_id,l.task_id FROM pending p JOIN task_labels l ON l.label_id=p.entity_id
                WHERE p.operation='label.put'
            UNION ALL
            SELECT p.mutation_id,r.entity_id FROM personal_cloud_workspace_records r
                JOIN json_each(r.canonical_json,'$.labels') l
                JOIN pending p ON p.entity_id=json_extract(l.value,'$.id') AND p.operation='label.put'
                WHERE r.instance_id=@i AND r.kind='tasks'
            UNION ALL
            SELECT p.mutation_id,h.entity_id FROM pending p JOIN personal_cloud_outbox h
              ON h.instance_id=@i AND h.device_id=@d AND h.operation='task.addLabel'
                AND json_extract(h.canonical_json,'$.payload.label.id')=p.entity_id
              WHERE p.operation='label.put'
                AND NOT EXISTS(SELECT 1 FROM personal_cloud_outbox n
                  WHERE n.instance_id=@i AND n.entity_id=h.entity_id AND n.local_sequence>h.local_sequence
                    AND n.operation='task.removeLabel' AND json_extract(n.canonical_json,'$.payload.labelId')=p.entity_id)
            UNION ALL
            SELECT p.mutation_id,reference.value FROM pending p
                JOIN personal_cloud_workspace_records r ON r.instance_id=@i AND r.kind='tasks' AND r.entity_id=p.entity_id
                JOIN json_each(r.canonical_json) reference ON reference.key IN ('projectId','parentId','spaceId') AND reference.type='text'
                WHERE p.operation IN ('task.move','task.moveTree') AND NOT EXISTS(
                    SELECT 1 FROM personal_cloud_workspace_indirect_versions v
                    WHERE v.instance_id=@i AND v.mutation_id=p.mutation_id AND v.kind='move_dependency')
            """;
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@d", deviceId);
        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var id = reader.GetString(0);
            if (!result.TryGetValue(id, out var entities))
                result[id] = entities = new(StringComparer.Ordinal);
            entities.Add(reader.GetString(1));
        }
        return result;
    }

    private static void AddLabelQueuePayloadDependencies(LabelQueueEntry row, HashSet<string> entities)
    {
        if (row.Operation is not ("task.addLabel" or "task.removeLabel" or "task.createRich" or "task.setParent" or
            "task.setProject" or "task.patch" or "project.put" or "project.move"))
            return;
        using var document = JsonDocument.Parse(row.Json);
        var payload = document.RootElement.GetProperty("payload");
        void Add(JsonElement value, string key)
        {
            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var id) && id.ValueKind == JsonValueKind.String)
                entities.Add(id.GetString()!);
        }
        switch (row.Operation)
        {
            case "task.addLabel": Add(payload.GetProperty("label"), "id"); break;
            case "task.removeLabel": Add(payload, "labelId"); break;
            case "task.setParent": Add(payload, "parentId"); break;
            case "task.setProject": Add(payload.GetProperty("project"), "id"); break;
            case "task.patch":
                Add(payload.GetProperty("fields"), "projectId");
                Add(payload, "parentId");
                if (payload.TryGetProperty("labelIds", out var labelIds))
                    foreach (var id in labelIds.EnumerateArray()) entities.Add(id.GetString()!);
                break;
            case "project.put": Add(payload.GetProperty("project"), "parentId"); break;
            case "project.move":
                Add(payload, "spaceId");
                foreach (var label in payload.GetProperty("labels").EnumerateArray())
                {
                    Add(label, "id");
                    Add(label, "targetId");
                }
                break;
            case "task.createRich":
                var task = payload.GetProperty("task");
                Add(task, "projectId");
                foreach (var label in task.GetProperty("labels").EnumerateArray()) Add(label, "id");
                break;
        }
    }

    private static Task ResequenceLabelQueueEntryAsync(SqliteConnection connection, LabelQueueEntry entry, long sequence,
        CancellationToken cancellationToken)
    {
        if (entry.Sequence == sequence) return Task.CompletedTask;
        var node = JsonNode.Parse(entry.Json)!.AsObject();
        node["deviceSequence"] = sequence;
        var json = PersonalCloudK0Codec.Canonicalize(node.ToJsonString());
        return WorkspaceExecuteAsync(connection, """
            UPDATE personal_cloud_outbox SET device_sequence=@q,canonical_json=@j,canonical_hash=@h WHERE mutation_id=@m
            """, cancellationToken, ("@q", sequence), ("@j", json), ("@h", PersonalCloudK0Codec.ComputeCanonicalHash(json)),
            ("@m", entry.Id));
    }
}
