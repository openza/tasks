using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Core.Data;

/// <summary>Something sync had to change that the user should know about. It stays until the user dismisses it.</summary>
public sealed record SyncNotice(long Id, string Message);

// A label the cloud refuses must neither block the uploads behind it nor change the user's choice in silence.
public sealed partial class SqliteTaskStore
{
    private sealed record WaitingUpload(string MutationId, long Order, string Operation, string EntityId, JsonObject Json);

    public async Task<IReadOnlyList<SyncNotice>> GetSyncNoticesAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT id,message FROM sync_notices ORDER BY id";
        var notices = new List<SyncNotice>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) notices.Add(new(reader.GetInt64(0), reader.GetString(1)));
        return notices;
    }

    public async Task DismissSyncNoticeAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await WorkspaceExecuteAsync(connection, "DELETE FROM sync_notices WHERE id=@id", cancellationToken, ("@id", id)).ConfigureAwait(false);
    }

    /// <summary>True when the refusal can only be judged with the cloud's current labels, so the download comes first.</summary>
    internal async Task<bool> NeedsCloudLabelsAsync(PersonalCloudK1OutboxEntry refused, string code, CancellationToken cancellationToken)
    {
        if (refused.Operation == "label.put")
            return code is "version_conflict" or "invalid_request" or "entity_not_found" or "entity_exists" or "parent_not_found" or "invalid_transition";
        // A new task refused because its project or Space is gone elsewhere: the download shows which, then it is moved on.
        if (refused.Operation == "task.createRich" && code == "parent_not_found") return true;
        if (refused.Operation is not ("task.createRich" or "task.addLabel") || code != "version_conflict") return false;
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        foreach (var label in EmbeddedLabels(JsonNode.Parse(refused.CanonicalJson)!.AsObject()))
            if (!await CloudKnowsLabelAsync(connection, refused.InstanceId, label.Id, cancellationToken).ConfigureAwait(false)) return true;
        return false;
    }

    /// <summary>Call after a completed download. True when the queue changed, so the waiting uploads can be sent.</summary>
    internal async Task<bool> SettleRefusedLabelAsync(PersonalCloudK1OutboxEntry refused, string code, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken, immediate: true).ConfigureAwait(false);
        var previous = _transactionConnection.Value;
        _transactionConnection.Value = connection;
        try
        {
            var row = (await ReadWaitingUploadsAsync(connection, refused, cancellationToken).ConfigureAwait(false)).Find(item => item.MutationId == refused.MutationId);
            if (row is null) return false;
            if (row.Operation == "label.put") await SettleLabelAsync(connection, refused, row, code, cancellationToken).ConfigureAwait(false);
            else if (!await SettleTaskLabelsAsync(connection, refused, row, cancellationToken).ConfigureAwait(false) &&
                !await ParkRejectedPersonalCloudTaskAsync(refused, code, cancellationToken).ConfigureAwait(false)) return false;
        }
        finally { _transactionConnection.Value = previous; }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task SettleLabelAsync(SqliteConnection connection, PersonalCloudK1OutboxEntry refused, WaitingUpload row, string code,
        CancellationToken cancellationToken)
    {
        var label = row.Json["payload"]!["label"]!;
        var (name, space) = ((string)label["name"]!, (string?)label["spaceId"]);
        if (await CloudKnowsLabelAsync(connection, refused.InstanceId, row.EntityId, cancellationToken).ConfigureAwait(false))
        {
            await UndoLabelChangeAsync(connection, refused, row, name, space, cancellationToken).ConfigureAwait(false);
            return;
        }
        if (code == "version_conflict" && row.Json["baseEntityVersion"] is null)
        {
            // Two computers can create the same label name before they sync. The cloud keeps the first one.
            if (await FindCloudLabelAsync(connection, refused.InstanceId, row.EntityId, name, space, cancellationToken).ConfigureAwait(false) is { } cloud)
            {
                await DropWaitingUploadAsync(connection, refused, row, cancellationToken).ConfigureAwait(false);
                await UseCloudLabelAsync(connection, refused, row.EntityId, space, cloud, cancellationToken).ConfigureAwait(false);
                return;
            }
            // The cloud's label belongs to one Space and this one to all, so they stay two labels.
            if (await RenameLabelAsync(connection, refused, row.EntityId, name, cancellationToken).ConfigureAwait(false)) return;
        }
        if (space is not null && await AddSyncNoticeAsync(connection, "label-space", row.EntityId,
            $"The label “{name}” could not be limited to {await SpaceNameAsync(connection, space, cancellationToken).ConfigureAwait(false)}, so it is available in all Spaces.",
            cancellationToken).ConfigureAwait(false))
        {
            label["spaceId"] = null;
            await SaveWaitingUploadAsync(connection, row, cancellationToken).ConfigureAwait(false);
            await WorkspaceExecuteAsync(connection, "UPDATE labels SET space_id=NULL WHERE id=@id", cancellationToken, ("@id", row.EntityId)).ConfigureAwait(false);
            return;
        }
        await DropWaitingUploadAsync(connection, refused, row, cancellationToken).ConfigureAwait(false);
        await AddSyncNoticeAsync(connection, "label-local", row.EntityId,
            $"Personal Cloud did not accept the label “{name}”. It stays on this computer.", cancellationToken).ConfigureAwait(false);
    }

    // A task is refused when it brings a new label whose name the cloud already uses.
    private async Task<bool> SettleTaskLabelsAsync(SqliteConnection connection, PersonalCloudK1OutboxEntry refused, WaitingUpload row, CancellationToken cancellationToken)
    {
        var changed = false;
        var taskSpace = await UploadSpaceAsync(connection, row, cancellationToken).ConfigureAwait(false);
        foreach (var label in EmbeddedLabels(row.Json))
        {
            if (await CloudKnowsLabelAsync(connection, refused.InstanceId, label.Id, cancellationToken).ConfigureAwait(false)) continue;
            if (await FindCloudLabelAsync(connection, refused.InstanceId, label.Id, label.Name, taskSpace, cancellationToken).ConfigureAwait(false) is { } cloud)
            {
                await UseCloudLabelAsync(connection, refused, label.Id, await LabelSpaceAsync(connection, label.Id, cancellationToken).ConfigureAwait(false),
                    cloud, cancellationToken).ConfigureAwait(false);
                changed = true;
            }
            else if (await FindCloudLabelAsync(connection, refused.InstanceId, label.Id, label.Name, null, cancellationToken, anySpace: true).ConfigureAwait(false) is not null)
                changed |= await RenameLabelAsync(connection, refused, label.Id, label.Name, cancellationToken).ConfigureAwait(false);
        }
        return changed;
    }

    /// <summary>Moves this computer's tasks and waiting changes from its own label to the cloud's label of the same name.</summary>
    private async Task UseCloudLabelAsync(SqliteConnection connection, PersonalCloudK1OutboxEntry queue, string from, string? space,
        (string Id, string Name, string? SpaceId) cloud, CancellationToken cancellationToken)
    {
        await WorkspaceExecuteAsync(connection, """
            INSERT INTO labels(id,integration_id,name,created_at,space_id) VALUES(@to,'openza_tasks',@name,@now,@space) ON CONFLICT(id) DO NOTHING;
            INSERT OR IGNORE INTO task_labels(task_id,label_id) SELECT task_id,@to FROM task_labels WHERE label_id=@from;
            DELETE FROM task_labels WHERE label_id=@from;
            DELETE FROM labels WHERE id=@from;
            """, cancellationToken, ("@to", cloud.Id), ("@from", from), ("@name", cloud.Name), ("@space", cloud.SpaceId),
            ("@now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())).ConfigureAwait(false);
        var changes = await ReplaceWaitingLabelAsync(connection, queue, from, cloud.Id, cloud.Name, cancellationToken).ConfigureAwait(false);
        await RebaseLabelChangesAsync(connection, queue, cloud.Id, cancellationToken).ConfigureAwait(false);
        await FitLabelToTasksAsync(connection, queue, cloud.Id, cloud.SpaceId, deleted: false, cancellationToken).ConfigureAwait(false);
        if (changes == 0 && cloud.SpaceId != space)
            await AddSyncNoticeAsync(connection, "label-space", cloud.Id,
                $"The label “{cloud.Name}” already exists for {await SpaceNameAsync(connection, cloud.SpaceId, cancellationToken).ConfigureAwait(false)}, so your new label of that name was joined with it.",
                cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> RenameLabelAsync(SqliteConnection connection, PersonalCloudK1OutboxEntry queue, string id, string name, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT name FROM labels UNION SELECT json_extract(canonical_json,'$.name') FROM personal_cloud_workspace_records WHERE instance_id=@i AND kind='labels'
              AND json_extract(canonical_json,'$.name') IS NOT NULL
            """;
        command.Parameters.AddWithValue("@i", queue.InstanceId);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) used.Add(reader.GetString(0).Trim());
        var number = 2;
        while (used.Contains($"{name.Trim()} ({number})")) number++;
        var free = $"{name.Trim()} ({number})";
        if (!await AddSyncNoticeAsync(connection, "label-name", id,
            $"Another label is already called “{name}”, so your new label is now “{free}”.", cancellationToken).ConfigureAwait(false)) return false;
        await WorkspaceExecuteAsync(connection, "UPDATE labels SET name=@name WHERE id=@id", cancellationToken, ("@name", free), ("@id", id)).ConfigureAwait(false);
        await ReplaceWaitingLabelAsync(connection, queue, id, id, free, cancellationToken).ConfigureAwait(false);
        return true;
    }

    // The cloud keeps its own Space for a label it already has. Later changes to the label are still tried.
    private async Task UndoLabelChangeAsync(SqliteConnection connection, PersonalCloudK1OutboxEntry refused, WaitingUpload row, string name, string? space,
        CancellationToken cancellationToken)
    {
        var tasks = await ReadStringsAsync(connection, "SELECT DISTINCT entity_id FROM personal_cloud_workspace_indirect_versions WHERE mutation_id=@m AND kind='tasks'",
            cancellationToken, ("@m", row.MutationId)).ConfigureAwait(false);
        await DropWaitingUploadAsync(connection, refused, row, cancellationToken).ConfigureAwait(false);
        if (await RebaseLabelChangesAsync(connection, refused, row.EntityId, cancellationToken).ConfigureAwait(false)) return;

        var record = await ReadWorkspaceRecordAsync(connection, refused.InstanceId, "labels", row.EntityId, cancellationToken).ConfigureAwait(false);
        var deleted = record is { } known && WText(known, "deletedAt") is not null;
        var cloudSpace = record is { } current ? WText(current, "spaceId") : null;
        if (record is { } stored) await ApplyWorkspaceLabelAsync(connection, refused.InstanceId, stored, cancellationToken, applyStored: true).ConfigureAwait(false);
        else await WorkspaceExecuteAsync(connection, "UPDATE labels SET space_id=NULL WHERE id=@id", cancellationToken, ("@id", row.EntityId)).ConfigureAwait(false);
        await FitLabelToTasksAsync(connection, refused, row.EntityId, cloudSpace, deleted, cancellationToken).ConfigureAwait(false);

        // The change took the label off tasks here. The cloud still has it on them.
        var records = new List<JsonElement>();
        foreach (var id in tasks)
            if (await ReadWorkspaceRecordAsync(connection, refused.InstanceId, "tasks", id, cancellationToken).ConfigureAwait(false) is { } task && WText(task, "deletedAt") is null)
                records.Add(task);
        await ApplyWorkspacePayloadAsync(connection, refused.InstanceId, JsonSerializer.SerializeToElement(new
        {
            spaces = Array.Empty<object>(), projects = Array.Empty<object>(), tasks = records,
        }), cancellationToken, applyStoredTask: true).ConfigureAwait(false);
        if (!deleted)
            await WorkspaceExecuteAsync(connection, """
                INSERT OR IGNORE INTO task_labels(task_id,label_id)
                SELECT t.id,@id FROM personal_cloud_workspace_records r JOIN tasks t ON t.id=r.entity_id
                WHERE r.instance_id=@i AND r.kind='tasks' AND json_extract(r.canonical_json,'$.deletedAt') IS NULL
                  AND (@space IS NULL OR t.space_id=@space)
                  AND EXISTS(SELECT 1 FROM json_each(r.canonical_json,'$.labels') l WHERE json_extract(l.value,'$.id')=@id)
                  AND NOT EXISTS(SELECT 1 FROM personal_cloud_outbox o WHERE o.instance_id=@i AND o.acknowledged_at IS NULL AND o.entity_id=t.id
                    AND (json_extract(o.canonical_json,'$.payload.labelId')=@id OR json_type(o.canonical_json,'$.payload.labelIds') IS NOT NULL))
                """, cancellationToken, ("@i", refused.InstanceId), ("@id", row.EntityId), ("@space", cloudSpace)).ConfigureAwait(false);
        if (deleted)
            await AddSyncNoticeAsync(connection, "label-undone", row.EntityId,
                $"The label “{name}” was deleted on another device, so your change to it was not saved.", cancellationToken).ConfigureAwait(false);
        else if (cloudSpace != space)
            await AddSyncNoticeAsync(connection, "label-undone", row.EntityId,
                $"The label “{name}” could not be changed to {await SpaceNameAsync(connection, space, cancellationToken).ConfigureAwait(false)}. Personal Cloud has it for {await SpaceNameAsync(connection, cloudSpace, cancellationToken).ConfigureAwait(false)}, so that is what this computer now uses.",
                cancellationToken).ConfigureAwait(false);
    }

    // The label's waiting changes follow the cloud's version of it. True when there are any.
    private static async Task<bool> RebaseLabelChangesAsync(SqliteConnection connection, PersonalCloudK1OutboxEntry queue, string labelId, CancellationToken cancellationToken)
    {
        var record = await ReadWorkspaceRecordAsync(connection, queue.InstanceId, "labels", labelId, cancellationToken).ConfigureAwait(false);
        var version = record is { } known ? known.GetProperty("entityVersion").GetInt64() : 0;
        var any = false;
        foreach (var row in (await ReadWaitingUploadsAsync(connection, queue, cancellationToken).ConfigureAwait(false))
            .Where(item => item.Operation == "label.put" && item.EntityId == labelId))
        {
            var label = row.Json["payload"]!["label"]!;
            row.Json["baseEntityVersion"] = version == 0 ? null : version;
            // The user agreed to take the label off this computer's tasks, not off tasks that only the cloud has it on.
            if ((string?)label["spaceId"] is { } space && (bool)label["allowRemoval"]! && await ScalarExistsAsync(connection, """
                SELECT 1 FROM personal_cloud_workspace_records r WHERE r.instance_id=@i AND r.kind='tasks' AND json_extract(r.canonical_json,'$.deletedAt') IS NULL
                  AND json_extract(r.canonical_json,'$.spaceId')<>@space
                  AND EXISTS(SELECT 1 FROM json_each(r.canonical_json,'$.labels') l WHERE json_extract(l.value,'$.id')=@id)
                  AND NOT EXISTS(SELECT 1 FROM personal_cloud_workspace_indirect_versions v WHERE v.mutation_id=@m AND v.kind='tasks' AND v.entity_id=r.entity_id)
                """, cancellationToken, ("@i", queue.InstanceId), ("@space", space), ("@id", labelId), ("@m", row.MutationId)).ConfigureAwait(false))
                label["allowRemoval"] = false;
            await SaveWaitingUploadAsync(connection, row, cancellationToken).ConfigureAwait(false);
            await WorkspaceExecuteAsync(connection, "UPDATE labels SET space_id=@space WHERE id=@id", cancellationToken,
                ("@space", (string?)label["spaceId"]), ("@id", labelId)).ConfigureAwait(false);
            version++;
            any = true;
        }
        return any;
    }

    // Follows the waiting task changes in order and leaves out what the cloud would refuse for this label.
    private async Task FitLabelToTasksAsync(SqliteConnection connection, PersonalCloudK1OutboxEntry queue, string labelId, string? space, bool deleted,
        CancellationToken cancellationToken)
    {
        var attached = new Dictionary<string, bool>(StringComparer.Ordinal);
        var drop = new List<WaitingUpload>();
        foreach (var row in await ReadWaitingUploadsAsync(connection, queue, cancellationToken).ConfigureAwait(false))
        {
            if (row.Operation == "label.put" && row.EntityId == labelId) { space = (string?)row.Json["payload"]!["label"]!["spaceId"]; continue; }
            if (!row.Operation.StartsWith("task.", StringComparison.Ordinal)) continue;
            var payload = row.Json["payload"]!;
            var labels = row.Operation == "task.createRich" ? payload["task"]!["labels"] as JsonArray : row.Operation == "task.patch" ? payload["labelIds"] as JsonArray : null;
            var addedId = row.Operation == "task.addLabel" ? (string?)payload["label"]!["id"] : null;
            var removedId = row.Operation == "task.removeLabel" ? (string?)payload["labelId"] : null;
            if (labels is null && addedId != labelId && removedId != labelId) continue;
            if (!attached.TryGetValue(row.EntityId, out var has))
                has = await ReadWorkspaceRecordAsync(connection, queue.InstanceId, "tasks", row.EntityId, cancellationToken).ConfigureAwait(false) is { } task &&
                    task.GetProperty("labels").EnumerateArray().Any(label => WText(label, "id") == labelId);
            var allowed = !deleted && (space is null || space == await UploadSpaceAsync(connection, row, cancellationToken).ConfigureAwait(false));
            if (labels is not null)
            {
                var mine = labels.Where(label => (label is JsonObject item ? (string?)item["id"] : (string?)label) == labelId).ToArray();
                if (mine.Length != 0 && !allowed)
                {
                    foreach (var label in mine) labels.Remove(label);
                    await SaveWaitingUploadAsync(connection, row, cancellationToken).ConfigureAwait(false);
                }
                has = mine.Length != 0 && allowed;
            }
            else if (addedId is not null)
            {
                if (has || !allowed) drop.Add(row); else has = true;
            }
            else if (!has) drop.Add(row);
            else has = false;
            attached[row.EntityId] = has;
        }
        // The last one first: dropping a change gives the ones behind it new ids.
        drop.Reverse();
        foreach (var row in drop) await DropWaitingUploadAsync(connection, queue, row, cancellationToken).ConfigureAwait(false);
        if (space is not null)
            await WorkspaceExecuteAsync(connection, """
                DELETE FROM task_labels WHERE label_id=@id AND task_id IN(SELECT id FROM tasks WHERE space_id<>@space)
                  AND task_id NOT IN(SELECT task_id FROM recently_deleted_tasks)
                """, cancellationToken, ("@id", labelId), ("@space", space)).ConfigureAwait(false);
    }

    private static async Task<int> ReplaceWaitingLabelAsync(SqliteConnection connection, PersonalCloudK1OutboxEntry queue, string from, string to, string name,
        CancellationToken cancellationToken)
    {
        var changes = 0;
        foreach (var row in await ReadWaitingUploadsAsync(connection, queue, cancellationToken).ConfigureAwait(false))
        {
            if (!row.Json.ToJsonString().Contains(from, StringComparison.Ordinal)) continue;
            ReplaceLabel(row.Json["payload"]!, from, to, name);
            if (row.Operation == "label.put" && row.EntityId == from)
            {
                row.Json["entityId"] = to;
                row.Json["payload"]!["label"]!["name"] = name;
                changes++;
            }
            await SaveWaitingUploadAsync(connection, row, cancellationToken).ConfigureAwait(false);
        }
        return changes;
    }

    private async Task DropWaitingUploadAsync(SqliteConnection connection, PersonalCloudK1OutboxEntry queue, WaitingUpload row, CancellationToken cancellationToken)
    {
        // Each task the change would have touched stays one version behind what later edits counted on.
        await WorkspaceExecuteAsync(connection, """
            UPDATE personal_cloud_outbox AS o SET canonical_json=json_set(canonical_json,'$.baseEntityVersion',json_extract(canonical_json,'$.baseEntityVersion')-1)
            WHERE instance_id=@i AND acknowledged_at IS NULL AND local_sequence>@o AND json_type(canonical_json,'$.baseEntityVersion')='integer'
              AND EXISTS(SELECT 1 FROM personal_cloud_workspace_indirect_versions v WHERE v.mutation_id=@m AND v.kind='tasks' AND v.entity_id=o.entity_id
                AND v.entity_version<=json_extract(o.canonical_json,'$.baseEntityVersion'));
            UPDATE personal_cloud_workspace_indirect_versions SET entity_version=entity_version-1
            WHERE instance_id=@i AND kind='tasks' AND entity_version>1
              AND mutation_id IN(SELECT mutation_id FROM personal_cloud_outbox WHERE instance_id=@i AND acknowledged_at IS NULL AND local_sequence>@o)
              AND entity_id IN(SELECT entity_id FROM personal_cloud_workspace_indirect_versions WHERE mutation_id=@m AND kind='tasks');
            DELETE FROM personal_cloud_workspace_indirect_versions WHERE mutation_id=@m;
            """, cancellationToken, ("@i", queue.InstanceId), ("@o", row.Order), ("@m", row.MutationId)).ConfigureAwait(false);
        foreach (var later in (await ReadWaitingUploadsAsync(connection, queue, cancellationToken).ConfigureAwait(false)).Where(item => item.Order > row.Order))
            await SaveWaitingUploadAsync(connection, later, cancellationToken).ConfigureAwait(false);
        if (!await DeferRejectedProviderObservedReopenAsync(queue.InstanceId, queue.DeviceId, row.MutationId, string.Empty, cancellationToken).ConfigureAwait(false))
            await WorkspaceExecuteAsync(connection, "DELETE FROM personal_cloud_outbox WHERE mutation_id=@m AND device_sequence IS NULL", cancellationToken,
                ("@m", row.MutationId)).ConfigureAwait(false);
    }

    private static async Task<List<WaitingUpload>> ReadWaitingUploadsAsync(SqliteConnection connection, PersonalCloudK1OutboxEntry queue, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT mutation_id,local_sequence,operation,entity_id,canonical_json FROM personal_cloud_outbox
            WHERE instance_id=@i AND device_id=@d AND acknowledged_at IS NULL ORDER BY local_sequence
            """;
        command.Parameters.AddWithValue("@i", queue.InstanceId);
        command.Parameters.AddWithValue("@d", queue.DeviceId);
        var rows = new List<WaitingUpload>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            rows.Add(new(reader.GetString(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3), JsonNode.Parse(reader.GetString(4))!.AsObject()));
        return rows;
    }

    private static Task SaveWaitingUploadAsync(SqliteConnection connection, WaitingUpload row, CancellationToken cancellationToken)
    {
        var json = PersonalCloudK0Codec.Canonicalize(row.Json.ToJsonString());
        return WorkspaceExecuteAsync(connection, "UPDATE personal_cloud_outbox SET entity_id=@e,canonical_json=@j,canonical_hash=@h WHERE mutation_id=@m",
            cancellationToken, ("@e", (string)row.Json["entityId"]!), ("@j", json), ("@h", PersonalCloudK0Codec.ComputeCanonicalHash(json)), ("@m", row.MutationId));
    }

    private static List<(string Id, string Name)> EmbeddedLabels(JsonObject envelope)
    {
        var payload = envelope["payload"]!;
        IEnumerable<JsonNode?> labels = (string?)envelope["operation"] == "task.addLabel" ? [payload["label"]] : payload["task"]!["labels"]!.AsArray();
        return labels.Select(label => ((string)label!["id"]!, (string)label["name"]!)).ToList();
    }

    private static async Task<bool> CloudKnowsLabelAsync(SqliteConnection connection, string instanceId, string id, CancellationToken cancellationToken) =>
        await ReadWorkspaceRecordAsync(connection, instanceId, "labels", id, cancellationToken).ConfigureAwait(false) is not null ||
        await CloudHasLabelAsync(connection, instanceId, id, cancellationToken).ConfigureAwait(false);

    private static async Task<string?> UploadSpaceAsync(SqliteConnection connection, WaitingUpload row, CancellationToken cancellationToken) =>
        row.Operation == "task.createRich" ? (string?)row.Json["payload"]!["task"]!["spaceId"]
            : (await ReadStringsAsync(connection, "SELECT space_id FROM tasks WHERE id=@id", cancellationToken, ("@id", row.EntityId)).ConfigureAwait(false)).FirstOrDefault();

    private static async Task<string?> LabelSpaceAsync(SqliteConnection connection, string id, CancellationToken cancellationToken) =>
        (await ReadStringsAsync(connection, "SELECT space_id FROM labels WHERE id=@id AND space_id IS NOT NULL", cancellationToken, ("@id", id)).ConfigureAwait(false)).FirstOrDefault();

    private static async Task<string> SpaceNameAsync(SqliteConnection connection, string? id, CancellationToken cancellationToken) =>
        id is null ? "all Spaces" : (await ReadStringsAsync(connection, "SELECT name FROM spaces WHERE id=@id", cancellationToken, ("@id", id)).ConfigureAwait(false)).FirstOrDefault() is { } name
            ? $"the Space “{name}”" : "that Space";

    private static async Task<List<string>> ReadStringsAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        var values = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) values.Add(reader.GetString(0));
        return values;
    }

    private static async Task<bool> ScalarExistsAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = $"SELECT EXISTS({sql})";
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0;
    }

    // One notice of a kind for each label. False when it was already there, which also keeps the same repair from repeating.
    private static async Task<bool> AddSyncNoticeAsync(SqliteConnection connection, string kind, string entityId, string message, CancellationToken cancellationToken)
    {
        var isNew = !await ScalarExistsAsync(connection, "SELECT 1 FROM sync_notices WHERE kind=@k AND entity_id=@e", cancellationToken,
            ("@k", kind), ("@e", entityId)).ConfigureAwait(false);
        await WorkspaceExecuteAsync(connection, """
            INSERT INTO sync_notices(kind,entity_id,message) VALUES(@k,@e,@m) ON CONFLICT(kind,entity_id) DO UPDATE SET message=excluded.message
            """, cancellationToken, ("@k", kind), ("@e", entityId), ("@m", message)).ConfigureAwait(false);
        return isNew;
    }
}
