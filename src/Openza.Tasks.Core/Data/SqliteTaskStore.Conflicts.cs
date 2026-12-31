using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Core.Data;

public sealed record PersonalCloudConflictField(string Name, string DesktopValue, string CloudValue)
{
    public string DisplayName => Name switch
    {
        "title" => "Title", "notes" => "Notes", "workflowStatus" => "Workflow status", "priority" => "Priority",
        "plannedOn" => "Planned date", "plannedAt" => "Planned time", "deadlineOn" => "Deadline date",
        "deadlineAt" => "Deadline time", "scheduledStart" => "Scheduled start", "scheduledEnd" => "Scheduled end",
        "durationMinutes" => "Duration (minutes)", "recurrenceRule" => "Recurrence", "projectId" => "Project", "checklistOrder" => "Checklist position",
        "reminderAt" => "Reminder", "reminderHandledAt" => "Reminder dealt with", _ => Name,
    };
}
public sealed record PersonalCloudTaskConflict(string TaskId, string Title, IReadOnlyList<PersonalCloudConflictField> Fields)
{
    public string RevisionToken { get; init; } = string.Empty;
    public bool CanKeepDesktop { get; init; } = true;
    public bool IsProjectMove { get; init; }
    public string ResolutionNotice { get; init; } = string.Empty;
    /// <summary>What this computer did to the task besides field edits, such as completing it.</summary>
    public string Changes { get; init; } = string.Empty;
    public bool HasChanges => Changes.Length > 0;
}

public sealed partial class SqliteTaskStore
{
    public async Task<bool> ParkPersonalCloudTaskConflictAsync(PersonalCloudK1OutboxEntry rejected, CancellationToken cancellationToken = default)
        => await ParkRejectedPersonalCloudTaskAsync(rejected, "version_conflict", cancellationToken).ConfigureAwait(false);

    internal async Task<bool> ParkRejectedPersonalCloudTaskAsync(PersonalCloudK1OutboxEntry rejected, string code, CancellationToken cancellationToken,
        string? artifactVersion = null)
    {
        if (PersonalCloudProviderObservationCodec.IsObservation(rejected.Operation) &&
            code is "invalid_request" or "unsupported_protocol" or "upgrade_required" && !string.IsNullOrWhiteSpace(artifactVersion))
            return await DeferRejectedProviderObservedReopenAsync(rejected.InstanceId, rejected.DeviceId, rejected.MutationId, artifactVersion, cancellationToken).ConfigureAwait(false);
        if (await ResolveRefusedUploadAsync(rejected, code, cancellationToken).ConfigureAwait(false)) return true;
        // These are semantic rejections, not transport failures or indications that the
        // server's sequence/idempotency state differs from ours.
        if (rejected.Operation == "project.put" ? code != "version_conflict" :
            rejected.Operation == "project.move" ? code is not ("version_conflict" or "entity_not_found") :
            !rejected.Operation.StartsWith("task.", StringComparison.Ordinal) ||
            code is not ("version_conflict" or "entity_not_found" or "entity_exists" or "invalid_transition" or "parent_not_found" or "source_identity_conflict"))
            return false;
        if (code == "parent_not_found" && rejected.Operation == "task.createRich")
            return await RehomeNewTaskFromRemovedParentAsync(rejected, cancellationToken).ConfigureAwait(false);
        if (code == "parent_not_found" && rejected.Operation != "task.setParent") return false;
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await WorkspaceEnabledAsync(connection, rejected.InstanceId, cancellationToken).ConfigureAwait(false)) return false;
        await ParkTaskConflictAsync(connection, rejected.InstanceId, rejected.DeviceId, rejected.EntityId, rejected.DeviceSequence, cancellationToken,
            expectedMutationId: rejected.MutationId, rejectionCode: code == "version_conflict" ? null : code).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static async Task ParkTaskConflictAsync(SqliteConnection connection, string instanceId, string deviceId, string entityId, long sequence,
        CancellationToken cancellationToken, string? expectedMutationId = null, string? rejectionCode = null)
    {
        var command = connection.CreateCommand();
        // Edits held for an older Worker have no sequence yet. They are parked with the edits they follow, or an
        // upgrade would send them with a stale base and undo another computer's change.
        command.CommandText = """
            SELECT local_sequence,mutation_id,entity_id,COALESCE(device_sequence,json_extract(canonical_json,'$.deviceSequence')),
                canonical_json,created_at,operation,deferred_label_seed,device_sequence IS NULL
            FROM personal_cloud_outbox WHERE instance_id=@i AND device_id=@d AND acknowledged_at IS NULL
              AND (device_sequence IS NULL OR device_sequence>=@q)
            ORDER BY device_sequence IS NULL,device_sequence,local_sequence
            """;
        command.Parameters.AddWithValue("@i", instanceId); command.Parameters.AddWithValue("@d", deviceId); command.Parameters.AddWithValue("@q", sequence);
        var tail = new List<(long Local, string Id, string Entity, long Sequence, string Json, long CreatedAt, string Operation, long LabelSeed, bool Held)>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) tail.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetString(4), reader.GetInt64(5), reader.GetString(6), reader.GetInt64(7), reader.GetBoolean(8)));
        if (tail.Count == 0 || tail[0].Held || tail[0].Entity != entityId || tail[0].Sequence != sequence ||
            expectedMutationId is not null && tail[0].Id != expectedMutationId)
            throw new PersonalCloudK0ContractException("version_conflict", "The pending queue changed; sync again before resolving conflicts.");
        var indirect = await ReadConflictIndirectTasksAsync(connection, instanceId, cancellationToken).ConfigureAwait(false);
        var affected = new HashSet<string>(StringComparer.Ordinal) { entityId };
        var parkedIds = new HashSet<string>(StringComparer.Ordinal);
        if (tail[0].Operation.StartsWith("project.", StringComparison.Ordinal))
            parkedIds.Add(tail[0].Id);
        foreach (var row in tail.Where(r => tail[0].Operation is "project.put" or "project.delete"
            ? r.Operation.StartsWith("project.", StringComparison.Ordinal) && r.Entity == entityId
            : tail[0].Operation != "project.move" && r.Operation.StartsWith("task.", StringComparison.Ordinal)))
        {
            var targets = indirect.GetValueOrDefault(row.Id) ?? [];
            if (!affected.Contains(row.Entity) && !targets.Any(affected.Contains)) continue;
            parkedIds.Add(row.Id); affected.Add(row.Entity); affected.UnionWith(targets);
        }
        foreach (var row in tail.Where(r => parkedIds.Contains(r.Id)))
        {
            var cloud = await ReadWorkspaceRecordAsync(connection, instanceId, ConflictRecordKind(row.Operation), row.Entity, cancellationToken).ConfigureAwait(false);
            using var mutation = JsonDocument.Parse(row.Json);
            var baseVersion = mutation.RootElement.GetProperty("baseEntityVersion");
            var baseJson = cloud is { } record && baseVersion.ValueKind == JsonValueKind.Number && record.GetProperty("entityVersion").GetInt64() == baseVersion.GetInt64() ? record.GetRawText() : null;
            await WorkspaceExecuteAsync(connection, "INSERT INTO personal_cloud_task_conflicts(mutation_id,instance_id,device_id,entity_id,device_sequence,canonical_json,base_record_json,rejection_code) VALUES(@m,@i,@d,@e,@q,@j,@b,@code)", cancellationToken,
                ("@m", row.Id), ("@i", instanceId), ("@d", deviceId), ("@e", row.Entity), ("@q", row.Sequence), ("@j", row.Json), ("@b", baseJson),
                ("@code", row.Id == tail[0].Id ? rejectionCode : null)).ConfigureAwait(false);
        }
        await WorkspaceExecuteAsync(connection, "UPDATE personal_cloud_initial_sync SET seed_end_sequence=seed_end_sequence-(SELECT COUNT(*) FROM personal_cloud_outbox WHERE mutation_id IN(SELECT value FROM json_each(@ids)) AND device_sequence<=seed_end_sequence) WHERE instance_id=@i AND device_id=@d AND seed_end_sequence>=@q", cancellationToken,
            ("@q", sequence), ("@i", instanceId), ("@d", deviceId), ("@ids", JsonSerializer.Serialize(parkedIds))).ConfigureAwait(false);
        await WorkspaceExecuteAsync(connection, "DELETE FROM personal_cloud_outbox WHERE instance_id=@i AND device_id=@d AND acknowledged_at IS NULL AND device_sequence>=@q", cancellationToken, ("@i", instanceId), ("@d", deviceId), ("@q", sequence)).ConfigureAwait(false);
        await WorkspaceExecuteAsync(connection, "DELETE FROM personal_cloud_outbox WHERE mutation_id IN(SELECT value FROM json_each(@ids))", cancellationToken,
            ("@ids", JsonSerializer.Serialize(tail.Where(r => r.Held && parkedIds.Contains(r.Id)).Select(r => r.Id)))).ConfigureAwait(false);
        var next = sequence;
        foreach (var row in tail.Where(r => !r.Held && !parkedIds.Contains(r.Id)))
        {
            foreach (var parked in tail.Where(p => !p.Held && parkedIds.Contains(p.Id) && p.Sequence < row.Sequence))
            {
                var versionedTasks = new HashSet<string>(indirect.GetValueOrDefault(parked.Id) ?? [], StringComparer.Ordinal) { parked.Entity };
                await WorkspaceExecuteAsync(connection, """
                    UPDATE personal_cloud_workspace_indirect_versions AS v
                    SET entity_version=MAX(entity_version-1, COALESCE((SELECT r.entity_version+1
                        FROM personal_cloud_workspace_records r WHERE r.instance_id=@i AND r.kind='tasks' AND r.entity_id=v.entity_id),1))
                    WHERE instance_id=@i AND mutation_id=@m AND kind='tasks' AND entity_id IN(SELECT value FROM json_each(@ids))
                    """, cancellationToken, ("@i", instanceId), ("@m", row.Id), ("@ids", JsonSerializer.Serialize(versionedTasks))).ConfigureAwait(false);
            }
            var node = JsonNode.Parse(row.Json)!.AsObject(); var id = $"mutation_{Guid.NewGuid():N}";
            node["mutationId"] = id; node["deviceSequence"] = next++;
            var json = PersonalCloudK0Codec.Canonicalize(node.ToJsonString());
            await WorkspaceExecuteAsync(connection, "INSERT INTO personal_cloud_outbox(local_sequence,mutation_id,product,instance_id,device_id,device_sequence,operation,entity_id,canonical_json,canonical_hash,created_at,deferred_label_seed) VALUES(@l,@m,'tasks',@i,@d,@q,@o,@e,@j,@h,@a,@seed)", cancellationToken,
                ("@l", row.Local), ("@m", id), ("@i", instanceId), ("@d", deviceId), ("@q", next - 1), ("@o", node["operation"]!.GetValue<string>()), ("@e", row.Entity), ("@j", json), ("@h", PersonalCloudK0Codec.ComputeCanonicalHash(json)), ("@a", row.CreatedAt), ("@seed", row.LabelSeed)).ConfigureAwait(false);
            await WorkspaceExecuteAsync(connection, "UPDATE personal_cloud_workspace_indirect_versions SET mutation_id=@n WHERE mutation_id=@m", cancellationToken, ("@n", id), ("@m", row.Id)).ConfigureAwait(false);
            await WorkspaceExecuteAsync(connection, "UPDATE personal_cloud_provider_attempts SET result_mutation_id=@n WHERE result_mutation_id=@m", cancellationToken, ("@n", id), ("@m", row.Id)).ConfigureAwait(false);
        }
        await WorkspaceExecuteAsync(connection, "UPDATE personal_cloud_device_state SET next_device_sequence=@q WHERE instance_id=@i AND device_id=@d", cancellationToken, ("@q", next), ("@i", instanceId), ("@d", deviceId)).ConfigureAwait(false);
    }

    private sealed record ConflictState(string Id, string DeviceId, JsonObject? Base, JsonObject? Cloud, JsonObject Fields, bool Supported, IReadOnlyList<string> Operations)
    {
        public bool RetainsRecoveryCopy => Cloud is null && Base is null && Operations.Any(operation => operation is "task.create" or "task.createRich");
        public string? RejectionCode { get; init; }
        public IReadOnlyList<string> TaskIds { get; init; } = [Id];
        public IReadOnlyList<ConflictState> Dependents { get; init; } = [];
        public string RevisionToken { get; init; } = string.Empty;
        public bool IsProjectMove => Operations.Contains("project.move");
        public bool IsProjectEdit { get; init; }
        /// <summary>The task a parked <c>task.createRich</c> would have created.</summary>
        public JsonObject? CreatedTask { get; init; }
        /// <summary>The connected-app item a parked <c>task.createRich</c> named, if any.</summary>
        public JsonObject? CreatedSource { get; init; }
    }

    private static string ConflictRecordKind(string operation) => operation.Split('.')[0] switch
    {
        "project" => "projects", "label" => "labels", "space" => "spaces", _ => "tasks",
    };

    private static async Task<Dictionary<string, HashSet<string>>> ReadConflictIndirectTasksAsync(SqliteConnection connection, string instanceId, CancellationToken cancellationToken, bool allKinds = false)
    {
        var command = connection.CreateCommand();
        command.CommandText = "SELECT mutation_id,entity_id FROM personal_cloud_workspace_indirect_versions WHERE instance_id=@i AND (kind='tasks' OR (@all=1 AND kind IN('projects','labels')))";
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@all", allKinds);
        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var id = reader.GetString(0);
            if (!result.TryGetValue(id, out var tasks)) result[id] = tasks = new(StringComparer.Ordinal);
            tasks.Add(reader.GetString(1));
        }
        return result;
    }

    private static async Task<bool> HasProjectMoveConflictAsync(SqliteConnection connection, string instanceId, string deviceId, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS(SELECT 1 FROM personal_cloud_task_conflicts WHERE instance_id=@i AND device_id=@d
              AND json_extract(canonical_json,'$.operation')='project.move')
            """;
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@d", deviceId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0;
    }

    private static async Task<IReadOnlyList<ConflictState>> ReadTaskConflictsAsync(SqliteConnection connection, string instanceId, CancellationToken cancellationToken)
    {
        if (!await TableExistsAsync(connection, "personal_cloud_task_conflicts", cancellationToken).ConfigureAwait(false)) return [];
        var command = connection.CreateCommand();
        command.CommandText = "SELECT entity_id,device_id,canonical_json,base_record_json,rejection_code FROM personal_cloud_task_conflicts WHERE instance_id=@i ORDER BY rowid";
        command.Parameters.AddWithValue("@i", instanceId);
        var rows = new List<(string Id, string Device, string Json, string? Base, string? Code)>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), GetNullableString(reader, 3), GetNullableString(reader, 4)));
        var conflicts = new List<ConflictState>();
        foreach (var group in rows.GroupBy(r => r.Id))
        {
            var fields = new JsonObject(); var supported = true; var operations = new List<string>();
            var isProjectEdit = false; JsonObject? createdTask = null, createdSource = null;
            foreach (var row in group)
            {
                var mutation = JsonNode.Parse(row.Json)!;
                var operation = mutation["operation"]!.GetValue<string>();
                if (operation == "project.put")
                {
                    isProjectEdit = true;
                    foreach (var field in mutation["payload"]!["project"]!.AsObject())
                        if (field.Key is not ("spaceId" or "createdAt")) fields[field.Key] = field.Value?.DeepClone();
                    continue;
                }
                if (operation == "task.createRich")
                {
                    createdTask = mutation["payload"]?["task"]?.DeepClone() as JsonObject;
                    createdSource = mutation["payload"]?["source"]?.DeepClone() as JsonObject;
                }
                // A new subtask is queued as its create followed by the move under its parent.
                if (operation == "task.setParent" && createdTask is not null && operations.SequenceEqual(["task.createRich"]))
                {
                    createdTask["parentId"] = mutation["payload"]?["parentId"]?.DeepClone();
                    operations.Add(operation);
                    continue;
                }
                if (operation is not ("task.patch" or "task.updateOpenzaFields")) { supported = false; operations.Add(operation); continue; }
                if (operation == "task.patch" && IsBulkTaskPatch(row.Json)) { supported = false; operations.Add(operation); continue; }
                var patch = (operation == "task.patch" ? mutation["payload"]!["fields"]! : mutation["payload"]!).AsObject();
                foreach (var field in patch) fields[field.Key] = field.Value?.DeepClone();
                foreach (var (day, exact) in new[] { ("plannedOn", "plannedAt"), ("deadlineOn", "deadlineAt") })
                {
                    if (patch.ContainsKey(day) && !patch.ContainsKey(exact)) fields[exact] = null;
                    if (patch.ContainsKey(exact) && !patch.ContainsKey(day)) fields[day] = null;
                }
            }
            var first = group.First();
            var cloud = await ReadWorkspaceRecordAsync(connection, instanceId, ConflictRecordKind(JsonNode.Parse(first.Json)!["operation"]!.GetValue<string>()), group.Key, cancellationToken).ConfigureAwait(false);
            conflicts.Add(new(group.Key, first.Device, first.Base is null ? null : JsonNode.Parse(first.Base)!.AsObject(), cloud is { } value ? JsonNode.Parse(value.GetRawText())!.AsObject() : null, fields, supported, operations)
            { RejectionCode = group.FirstOrDefault(r => r.Code is not null).Code, IsProjectEdit = isProjectEdit, CreatedTask = createdTask, CreatedSource = createdSource });
        }
        var indirect = await ReadConflictIndirectTasksAsync(connection, instanceId, cancellationToken).ConfigureAwait(false);
        var allIndirect = conflicts.Any(c => c.IsProjectMove)
            ? await ReadConflictIndirectTasksAsync(connection, instanceId, cancellationToken, allKinds: true).ConfigureAwait(false) : indirect;
        var groups = new List<ConflictState>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        foreach (var conflict in conflicts.OrderByDescending(c => c.IsProjectMove))
        {
            if (visited.Contains(conflict.Id)) continue;
            var ids = new HashSet<string>(StringComparer.Ordinal) { conflict.Id };
            bool expanded;
            do
            {
                expanded = false;
                foreach (var row in rows)
                {
                    var mutation = JsonNode.Parse(row.Json)!;
                    var mutationId = mutation["mutationId"]!.GetValue<string>();
                    var targets = new HashSet<string>((conflict.IsProjectMove ? allIndirect : indirect).GetValueOrDefault(mutationId) ?? [], StringComparer.Ordinal);
                    if (!ids.Contains(row.Id) && !targets.Overlaps(ids)) continue;
                    if (ids.Add(row.Id)) expanded = true;
                    foreach (var id in targets) if (ids.Add(id)) expanded = true;
                }
            } while (expanded);
            visited.UnionWith(ids);
            var records = new List<string?>();
            foreach (var id in ids.Order(StringComparer.Ordinal))
                foreach (var kind in conflict.IsProjectMove ? new[] { "projects", "labels", "spaces", "tasks" } : conflict.IsProjectEdit ? ["projects"] : ["tasks"])
                    records.Add((await ReadWorkspaceRecordAsync(connection, instanceId, kind, id, cancellationToken).ConfigureAwait(false))?.GetRawText());
            groups.Add(conflict with
            {
                TaskIds = ids.Order(StringComparer.Ordinal).ToArray(),
                Dependents = conflicts.Where(c => c.Id != conflict.Id && ids.Contains(c.Id)).ToArray(),
                RevisionToken = PersonalCloudK0Codec.ComputeCanonicalHash(PersonalCloudK0Codec.Serialize(new
                {
                    rows = rows.Where(r => ids.Contains(r.Id)).Select(r => new { r.Json, r.Base, r.Code }).ToArray(),
                    affected = ids.Order(StringComparer.Ordinal).ToArray(), records,
                })),
            });
        }
        return groups;
    }

    public async Task<IReadOnlyList<PersonalCloudTaskConflict>> GetPersonalCloudTaskConflictsAsync(string instanceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var result = new List<PersonalCloudTaskConflict>();
        foreach (var c in (await ReadTaskConflictsAsync(connection, instanceId, cancellationToken).ConfigureAwait(false)).Where(c => !IsHeldHere(c)))
        {
            var fields = new List<PersonalCloudConflictField>();
            foreach (var field in c.Fields.Where(f => c.Cloud is null || !JsonNode.DeepEquals(f.Value, c.Cloud[f.Key])))
                fields.Add(new(field.Key,
                    await DisplayConflictFieldValueAsync(connection, instanceId, field.Key, field.Value, cancellationToken).ConfigureAwait(false),
                    await DisplayConflictFieldValueAsync(connection, instanceId, field.Key, c.Cloud?[field.Key], cancellationToken).ConfigureAwait(false)));
            var dependentOperations = new List<string>();
            foreach (var dependent in c.Dependents)
            {
                var title = await ConflictTitleAsync(connection, dependent, cancellationToken).ConfigureAwait(false);
                dependentOperations.AddRange(dependent.Operations.Select(operation => $"{OperationLabel(operation)}: {title}"));
                foreach (var field in dependent.Fields)
                {
                    var label = new PersonalCloudConflictField(field.Key, "", "").DisplayName;
                    fields.Add(new($"{title} — {label}",
                        await DisplayConflictFieldValueAsync(connection, instanceId, field.Key, field.Value, cancellationToken).ConfigureAwait(false),
                        await DisplayConflictFieldValueAsync(connection, instanceId, field.Key, dependent.Cloud?[field.Key], cancellationToken).ConfigureAwait(false)));
                }
            }
            // The computer that owns the item was asked to add it; once it does, the copies join. Nothing to choose yet.
            if (await OwnerAddRequestOpenAsync(connection, instanceId, c, cancellationToken).ConfigureAwait(false)) continue;
            var name = await ConflictTitleAsync(connection, c, cancellationToken).ConfigureAwait(false);
            if (await PlanRefusedCopyJoinAsync(connection, instanceId, c, cancellationToken).ConfigureAwait(false) is { } join)
            {
                var differing = new List<PersonalCloudConflictField>();
                foreach (var (field, values) in join.Differing)
                    differing.Add(new(field,
                        await DisplayConflictFieldValueAsync(connection, instanceId, field, values.Here, cancellationToken).ConfigureAwait(false),
                        await DisplayConflictFieldValueAsync(connection, instanceId, field, values.There, cancellationToken).ConfigureAwait(false)));
                result.Add(new(c.Id, name, differing)
                {
                    Changes = ConflictChangeSummary(c),
                    RevisionToken = await ConflictRevisionAsync(connection, instanceId, c, cancellationToken).ConfigureAwait(false),
                    ResolutionNotice = "Another computer added this task to Personal Cloud first, so there are two copies of it. " +
                        "Both choices join them into one task on all your computers. Choose which version of the details above to keep.",
                });
                continue;
            }
            var reason = await ConflictReplayRestrictionAsync(connection, instanceId, c, cancellationToken).ConfigureAwait(false);
            result.Add(new(c.Id, c.IsProjectMove ? $"Move project: {name}" : name, fields)
            {
                Changes = ConflictChangeSummary(c),
                RevisionToken = c.RevisionToken,
                CanKeepDesktop = reason is null,
                IsProjectMove = c.IsProjectMove,
                ResolutionNotice = (IsRefusedThenDeleted(c) && await IsDeletedHereAsync(connection, c.Id, cancellationToken).ConfigureAwait(false)
                    ? "You deleted this task here, and Personal Cloud never accepted it. Use cloud version clears this card and the task stays deleted."
                    : c.IsProjectMove
                    ? "Uploads are paused until you choose Use cloud version. To retry, open Move to space… and review the new preview."
                    : c.RetainsRecoveryCopy
                    ? "Personal Cloud never accepted this new task, so your other computers and the web app don't have it. " +
                      "Use cloud version keeps it on this desktop only: it is not deleted, but it and later changes to it won't sync" +
                      (c.RetainsRecoveryCopy && await HasConnectedAppLinkAsync(connection, c.Id, cancellationToken).ConfigureAwait(false)
                          ? ", and it is no longer linked to its connected app." : ".")
                    : c.Cloud is null
                    ? "No cached cloud record is available. Use cloud version discards the parked changes and restores the last known base when available; otherwise the local task is kept as a recovery copy until the next cloud download."
                    : reason is not null ? reason + " Only Use cloud version is available; it discards all parked desktop changes for this task."
                        + (c.Cloud["deletedAt"] is not null && !c.IsProjectEdit
                            ? " The task is deleted in the cloud, so this also removes it from this device. Copy anything you want to keep first." : string.Empty)
                    : fields.Count == 0 ? "These field values already match the cloud. Choose a version to clear the parked changes." : string.Empty)
                    + (dependentOperations.Count == 0 ? string.Empty : " Use cloud version also discards: " + string.Join("; ", dependentOperations) + "."),
            });
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    public async Task<bool> IsPersonalCloudTaskRecoveryCopyAsync(string instanceId, string taskId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS(SELECT 1 FROM personal_cloud_task_recovery WHERE instance_id=@i AND task_id=@e)
              AND NOT EXISTS(SELECT 1 FROM personal_cloud_replica_entities WHERE instance_id=@i AND entity_id=@e AND product='tasks')
            """;
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@e", taskId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0;
    }

    /// <summary>A name people recognise. The internal ID is never shown, even when no copy carries a title.</summary>
    private static async Task<string> ConflictTitleAsync(SqliteConnection connection, ConflictState conflict, CancellationToken cancellationToken)
    {
        var key = conflict.IsProjectEdit || conflict.IsProjectMove ? "name" : "title";
        foreach (var record in new[] { conflict.Fields, conflict.CreatedTask, conflict.Cloud, conflict.Base })
            if (record?[key] is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text)) return text;
        var command = connection.CreateCommand();
        command.CommandText = key == "name" ? "SELECT name FROM projects WHERE id=@id" : "SELECT title FROM tasks WHERE id=@id";
        command.Parameters.AddWithValue("@id", conflict.Id);
        try
        {
            if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is string local && !string.IsNullOrWhiteSpace(local)) return local;
        }
        catch (SqliteException) { /* An old or partial database still gets a readable name below. */ }
        return key == "name" ? "A project without a name" : "A task without a title";
    }

    private static async Task<bool> HasConnectedAppLinkAsync(SqliteConnection connection, string taskId, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM tasks WHERE id=@id AND source_integration_id IS NOT NULL)";
        command.Parameters.AddWithValue("@id", taskId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0;
    }

    /// <summary>Changes that are not field values, such as completing or deleting, in plain words.</summary>
    private static string ConflictChangeSummary(ConflictState conflict)
    {
        var labels = conflict.Operations.Where(operation => operation != "task.setParent" || conflict.CreatedTask is null)
            .Select(operation => operation is "task.create" or "task.createRich" ? "Added on this desktop" : OperationLabel(operation))
            .Distinct().ToArray();
        return labels.Length == 0 ? string.Empty : "Changed on this desktop: " + string.Join(", ", labels);
    }

    private static string DisplayConflictValue(JsonNode? value) => value is null ? "(empty)" : value is JsonValue v && v.TryGetValue<string>(out var s) ? s : value.ToJsonString();

    private static async Task<string> DisplayConflictFieldValueAsync(SqliteConnection connection, string instanceId, string field, JsonNode? value, CancellationToken cancellationToken)
    {
        if (field != "projectId" || value is null) return DisplayConflictValue(value);
        var id = value.GetValue<string>();
        var project = await ReadWorkspaceRecordAsync(connection, instanceId, "projects", id, cancellationToken).ConfigureAwait(false);
        if (project is { } record && WText(record, "name") is { } name) return name;
        var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM projects WHERE id=@id";
        command.Parameters.AddWithValue("@id", id);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string ?? "(unavailable project)";
    }

    private static async Task ParkNewTaskMutationAsync(SqliteConnection connection, string instanceId, string deviceId, string mutationId, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT entity_id,device_sequence,operation FROM personal_cloud_outbox o WHERE mutation_id=@m
              AND (operation GLOB 'task.*' OR operation GLOB 'project.*')
              AND EXISTS(SELECT 1 FROM personal_cloud_task_conflicts c WHERE c.instance_id=o.instance_id)
            """;
        command.Parameters.AddWithValue("@m", mutationId);
        string entityId, operation; long sequence;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return;
            entityId = reader.GetString(0); sequence = reader.GetInt64(1); operation = reader.GetString(2);
        }
        var groups = await ReadTaskConflictsAsync(connection, instanceId, cancellationToken).ConfigureAwait(false);
        if (operation.StartsWith("project.", StringComparison.Ordinal))
        {
            if (operation == "project.move" || !groups.Any(c => c.DeviceId == deviceId && c.IsProjectEdit && !c.IsProjectMove && c.Id == entityId)) return;
        }
        else
        {
            var targets = (await ReadConflictIndirectTasksAsync(connection, instanceId, cancellationToken).ConfigureAwait(false)).GetValueOrDefault(mutationId) ?? [];
            if (!groups.Any(c => !c.IsProjectMove && !c.IsProjectEdit && (c.TaskIds.Contains(entityId) || c.TaskIds.Any(targets.Contains)))) return;
        }
        await ParkTaskConflictAsync(connection, instanceId, deviceId, entityId, sequence, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> HasConflictUploadsAsync(SqliteConnection connection, string instanceId, IReadOnlyList<string> taskIds, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS(SELECT 1 FROM personal_cloud_outbox o WHERE o.instance_id=@i AND o.acknowledged_at IS NULL
              AND (o.entity_id IN(SELECT value FROM json_each(@ids))
                OR EXISTS(SELECT 1 FROM personal_cloud_workspace_indirect_versions v WHERE v.mutation_id=o.mutation_id
                  AND v.instance_id=@i AND v.kind='tasks' AND v.entity_id IN(SELECT value FROM json_each(@ids)))))
            """;
        command.Parameters.AddWithValue("@i", instanceId); command.Parameters.AddWithValue("@ids", JsonSerializer.Serialize(taskIds));
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0;
    }

    private static async Task<string?> ConflictReplayRestrictionAsync(SqliteConnection connection, string instanceId, ConflictState conflict, CancellationToken cancellationToken)
    {
        if (conflict.Dependents.Count > 0)
            return "Parked changes include dependent task edits. Choosing the cloud version also discards the dependent edits shown below.";
        if (conflict.RejectionCode is { } code)
            return $"Personal Cloud rejected this edit ({code}). It cannot be safely replayed.";
        if (!conflict.Supported)
            return "Parked desktop operations cannot be safely replayed: " + string.Join(", ", conflict.Operations.Distinct().Select(OperationLabel)) + ".";
        if (conflict.Cloud is null || conflict.Cloud["deletedAt"] is not null)
            return conflict.IsProjectEdit ? "The cloud project is unavailable or deleted." : "The cloud task is unavailable or deleted.";
        if (conflict.IsProjectEdit) return null;
        if (conflict.Cloud["source"] is not null && conflict.Fields.ContainsKey("title") && !JsonNode.DeepEquals(conflict.Fields["title"], conflict.Cloud["title"]))
            return "Title is now owned by the source provider and cannot be changed here.";
        if (conflict.Fields.TryGetPropertyValue("projectId", out var project) && project is not null && !JsonNode.DeepEquals(project, conflict.Cloud["projectId"]))
        {
            var record = await ReadWorkspaceRecordAsync(connection, instanceId, "projects", project.GetValue<string>(), cancellationToken).ConfigureAwait(false);
            if (record is null || record.Value.GetProperty("deletedAt").ValueKind != JsonValueKind.Null ||
                record.Value.GetProperty("status").GetString() == "archived" ||
                record.Value.GetProperty("spaceId").GetString() != conflict.Cloud["spaceId"]?.GetValue<string>())
                return "The desktop project is deleted, archived, unavailable, or in another Space.";
        }
        return null;
    }

    private static string OperationLabel(string operation) => operation switch
    {
        "project.move" => "Move project",
        "project.put" => "Edit project",
        "task.complete" => "Complete task", "task.reopen" => "Reopen task", "task.delete" => "Delete task",
        "task.restore" => "Restore task", "task.purge" => "Delete permanently",
        "task.move" or "task.moveTree" => "Move task", "task.setProject" => "Change project",
        "task.addLabel" => "Add label", "task.removeLabel" => "Remove label", "task.setParent" => "Change parent",
        "task.create" or "task.createRich" => "Add task", "task.patch" => "Edit several tasks at once",
        _ => "Other change",
    };

    public async Task<int> AutoResolvePersonalCloudTaskConflictsAsync(string instanceId, CancellationToken cancellationToken = default,
        bool cloudClaimsListedSources = false)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var resolved = 0;
        foreach (var conflict in (await ReadTaskConflictsAsync(connection, instanceId, cancellationToken).ConfigureAwait(false)).Where(c => !IsHeldHere(c)))
        {
            if (!await HasConflictUploadsAsync(connection, instanceId, conflict.TaskIds, cancellationToken).ConfigureAwait(false) &&
                await PlanRefusedCopyJoinAsync(connection, instanceId, conflict, cancellationToken).ConfigureAwait(false) is { Differing.Count: 0 } join)
            {
                await JoinRefusedCopyAsync(connection, instanceId, conflict, join, keepDesktop: false, cancellationToken).ConfigureAwait(false); resolved++;
                continue;
            }
            if (cloudClaimsListedSources && await ResendTaskForListedSourceAsync(connection, instanceId, conflict, cancellationToken).ConfigureAwait(false))
            {
                resolved++;
                continue;
            }
            // The item belongs to another computer that has not added it: ask that computer to add it, then join its copy.
            if (await AskOwnerToAddRefusedCopyAsync(connection, instanceId, conflict, cancellationToken).ConfigureAwait(false)) continue;
            // Added here, refused by the cloud and then deleted here: there is nothing left to choose.
            if (IsRefusedThenDeleted(conflict) && await IsDeletedHereAsync(connection, conflict.Id, cancellationToken).ConfigureAwait(false) &&
                !await HasConflictUploadsAsync(connection, instanceId, conflict.TaskIds, cancellationToken).ConfigureAwait(false))
            {
                await ResolveTaskConflictAsync(connection, instanceId, conflict, false, cancellationToken).ConfigureAwait(false); resolved++;
                continue;
            }
            if (IsDuplicateRepeatFinish(conflict) && !await HasConflictUploadsAsync(connection, instanceId, conflict.TaskIds, cancellationToken).ConfigureAwait(false))
            {
                await ResolveTaskConflictAsync(connection, instanceId, conflict, false, cancellationToken).ConfigureAwait(false); resolved++;
                continue;
            }
            if (conflict.Cloud is null || await HasConflictUploadsAsync(connection, instanceId, conflict.TaskIds, cancellationToken).ConfigureAwait(false) ||
                // The cloud copy changed since its record was downloaded, so the record can't tell whether nothing would be lost.
                await CloudRecordIsOutdatedAsync(connection, instanceId, conflict, cancellationToken).ConfigureAwait(false) ||
                await ConflictReplayRestrictionAsync(connection, instanceId, conflict, cancellationToken).ConfigureAwait(false) is not null ||
                !conflict.Fields.All(f => JsonNode.DeepEquals(f.Value, conflict.Cloud[f.Key]) || conflict.Base is not null && JsonNode.DeepEquals(conflict.Base[f.Key], conflict.Cloud[f.Key]))) continue;
            await ResolveTaskConflictAsync(connection, instanceId, conflict, true, cancellationToken).ConfigureAwait(false); resolved++;
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return resolved;
    }

    /// <summary>
    /// The saved cloud record is older than the cloud copy: an edit refused as out of date was based on this very record, or a
    /// newer version of the task arrived here and waits.
    /// </summary>
    private static async Task<bool> CloudRecordIsOutdatedAsync(SqliteConnection connection, string instanceId, ConflictState conflict,
        CancellationToken cancellationToken)
    {
        if (conflict.Cloud?["entityVersion"]?.GetValue<long>() is not { } recorded) return false;
        // Only matters when something would be sent again: details that already match the record are dropped either way.
        if (conflict.RejectionCode is null && conflict.Base?["entityVersion"]?.GetValue<long>() == recorded &&
            conflict.Fields.Any(field => !JsonNode.DeepEquals(field.Value, conflict.Cloud[field.Key]))) return true;
        return await NewestKnownTaskVersionAsync(connection, instanceId, conflict.Id, cancellationToken).ConfigureAwait(false) > recorded;
    }

    /// <summary>The newest version of a task known here: applied, or arrived and waiting behind this computer's edits.</summary>
    private static async Task<long> NewestKnownTaskVersionAsync(SqliteConnection connection, string instanceId, string taskId, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT MAX(COALESCE((SELECT entity_version FROM personal_cloud_entity_versions WHERE instance_id=@i AND product='tasks' AND entity_id=@e),0),
                COALESCE((SELECT MAX(json_extract(canonical_json,'$.entityVersion')) FROM personal_cloud_deferred_changes WHERE instance_id=@i AND entity_id=@e),0))
            """;
        command.Parameters.AddWithValue("@i", instanceId); command.Parameters.AddWithValue("@e", taskId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// Two computers finished the same Openza repeating round: Personal Cloud already has the
    /// finished round, or the next round with the same derived ID, and this computer's copy of
    /// that change was refused. Nothing of this computer's would be lost, so the cloud copy is kept.
    /// </summary>
    /// <summary>A new task the cloud refused that was later deleted here. It never reached the cloud.</summary>
    private static bool IsRefusedThenDeleted(ConflictState conflict) =>
        conflict.RetainsRecoveryCopy && !conflict.IsProjectEdit && !conflict.IsProjectMove &&
        conflict.Dependents.Count == 0 && conflict.TaskIds.Count == 1 &&
        // "Already exists" means the cloud has it and the record has only not arrived yet.
        conflict.RejectionCode is not (null or "entity_exists") &&
        conflict.Operations.Any(operation => operation is "task.delete" or "task.purge");

    /// <summary>In Recently deleted, hidden by a delete from before that existed, or gone: a task restored since is none of these.</summary>
    private static async Task<bool> IsDeletedHereAsync(SqliteConnection connection, string taskId, CancellationToken cancellationToken) =>
        await ScalarTextAsync(connection, """
            SELECT id FROM tasks WHERE id=@id AND NOT EXISTS(SELECT 1 FROM recently_deleted_tasks WHERE task_id=@id)
              AND NOT EXISTS(SELECT 1 FROM personal_cloud_tombstones WHERE product='tasks' AND entity_id=@id)
            """, cancellationToken, ("@id", taskId)).ConfigureAwait(false) is null;

    private static bool IsDuplicateRepeatFinish(ConflictState conflict)
    {
        if (conflict.Cloud is not { } cloud || cloud["deletedAt"] is not null || conflict.Dependents.Count > 0 || conflict.Fields.Count > 0 ||
            conflict.IsProjectEdit || conflict.IsProjectMove)
            return false;
        if (conflict.Operations.Count > 0 && conflict.Operations.All(operation => operation == "task.complete"))
            return RepeatRule.IsOpenzaRule(Text(cloud["recurrenceRule"])) &&
                conflict.RejectionCode is "invalid_transition" or "version_conflict" or null && Text(cloud["completionState"]) == "completed";
        // The next round, or one of its subtask copies: same derived ID, made the same way.
        return conflict.Operations is ["task.createRich"] or ["task.createRich", "task.setParent"] && conflict.RejectionCode == "entity_exists" &&
            conflict.CreatedTask is { } created &&
            (RepeatRule.IsOpenzaRule(Text(cloud["recurrenceRule"])) || Text(cloud["parentId"]) is not null) &&
            Text(created["recurrenceRule"]) == Text(cloud["recurrenceRule"]) && Text(created["title"]) == Text(cloud["title"]) &&
            Text(created["parentId"]) == Text(cloud["parentId"]) && Text(created["spaceId"]) == Text(cloud["spaceId"]);

        static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    }

    public async Task ResolvePersonalCloudTaskConflictAsync(string instanceId, string taskId, bool keepDesktop, CancellationToken cancellationToken = default, string? expectedRevision = null)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var conflict = (await ReadTaskConflictsAsync(connection, instanceId, cancellationToken).ConfigureAwait(false)).SingleOrDefault(c => c.Id == taskId && !IsHeldHere(c))
            ?? throw new PersonalCloudK0ContractException("entity_not_found", "This conflict no longer exists.");
        if (expectedRevision is not null && !string.Equals(expectedRevision, await ConflictRevisionAsync(connection, instanceId, conflict, cancellationToken).ConfigureAwait(false), StringComparison.Ordinal))
            throw new PersonalCloudK0ContractException("conflict_changed", "This conflict changed. Review the refreshed card and choose again.");
        await ResolveTaskConflictAsync(connection, instanceId, conflict, keepDesktop, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task ResolveTaskConflictAsync(SqliteConnection connection, string instanceId, ConflictState conflict, bool keepDesktop, CancellationToken cancellationToken)
    {
        // Two copies of one connected-app task: both choices join them, and the choice only says whose differing details stay.
        if (await PlanRefusedCopyJoinAsync(connection, instanceId, conflict, cancellationToken).ConfigureAwait(false) is { } join)
        {
            if (await HasConflictUploadsAsync(connection, instanceId, conflict.TaskIds, cancellationToken).ConfigureAwait(false))
                throw new PersonalCloudK0ContractException("pending_intents", "Sync the latest desktop edits before choosing a version.");
            await JoinRefusedCopyAsync(connection, instanceId, conflict, join, keepDesktop, cancellationToken).ConfigureAwait(false);
            return;
        }
        if (keepDesktop && await ConflictReplayRestrictionAsync(connection, instanceId, conflict, cancellationToken).ConfigureAwait(false) is not null)
            throw new PersonalCloudK0ContractException("invalid_transition", "Sync the latest cloud record before resolving this task. This edit cannot be safely replayed.");
        if (conflict.IsProjectMove)
        {
            await ResolveProjectMoveConflictAsync(connection, instanceId, conflict, cancellationToken).ConfigureAwait(false);
            return;
        }
        if (await HasConflictUploadsAsync(connection, instanceId, conflict.TaskIds, cancellationToken).ConfigureAwait(false))
            throw new PersonalCloudK0ContractException("pending_intents", "Sync the latest desktop edits before choosing a version.");
        if (conflict.IsProjectEdit)
        {
            var project = (conflict.Cloud ?? conflict.Base)?.DeepClone().AsObject();
            var affected = new List<(string Kind, string Id)>();
            if (conflict.Operations.Contains("project.delete"))
            {
                var command = connection.CreateCommand();
                command.CommandText = """
                    SELECT DISTINCT v.kind,v.entity_id FROM personal_cloud_workspace_indirect_versions v
                    JOIN personal_cloud_task_conflicts c ON c.mutation_id=v.mutation_id
                    WHERE c.instance_id=@i AND c.entity_id=@e AND v.kind IN ('projects','tasks')
                      AND json_extract(c.canonical_json,'$.operation')='project.delete'
                    """;
                command.Parameters.AddWithValue("@i", instanceId);
                command.Parameters.AddWithValue("@e", conflict.Id);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    affected.Add((reader.GetString(0), reader.GetString(1)));
            }
            await WorkspaceExecuteAsync(connection, """
                DELETE FROM personal_cloud_workspace_indirect_versions WHERE mutation_id IN (
                    SELECT mutation_id FROM personal_cloud_task_conflicts WHERE instance_id=@i AND entity_id=@e);
                DELETE FROM personal_cloud_task_conflicts WHERE instance_id=@i AND entity_id=@e;
                """,
                cancellationToken, ("@i", instanceId), ("@e", conflict.Id)).ConfigureAwait(false);
            var projects = new List<JsonElement>();
            var tasks = new List<JsonElement>();
            var changed = false;
            if (keepDesktop && project is not null)
            {
                foreach (var field in conflict.Fields)
                    project[field.Key] = field.Value?.DeepClone();
                if (project["parentId"]?.GetValue<string>() is { } parentId)
                {
                    var parent = await ReadWorkspaceRecordAsync(connection, instanceId, "projects", parentId, cancellationToken).ConfigureAwait(false);
                    if (parent is null || WText(parent.Value, "deletedAt") is not null || WText(parent.Value, "spaceId") != (string?)project["spaceId"])
                        project["parentId"] = null;
                }
                changed = conflict.Fields.Any(f => !JsonNode.DeepEquals(project[f.Key], conflict.Cloud![f.Key]));
            }
            if (project is not null) projects.Add(JsonSerializer.SerializeToElement(project));
            foreach (var (kind, id) in affected)
                if (await ReadWorkspaceRecordAsync(connection, instanceId, kind, id, cancellationToken).ConfigureAwait(false) is { } affectedRecord)
                    (kind == "projects" ? projects : tasks).Add(affectedRecord);
            await ApplyWorkspacePayloadAsync(connection, instanceId, JsonSerializer.SerializeToElement(new
            {
                spaces = Array.Empty<object>(), projects, tasks,
            }), cancellationToken, applyStoredTask: true, applyStoredMetadata: true).ConfigureAwait(false);
            if (changed && project is not null)
            {
                var projectPayload = project.Where(f => f.Key is not ("id" or "updatedAt" or "deletedAt" or "entityVersion"))
                    .ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal);
                await AppendWorkspaceMutationAsync(connection, instanceId, conflict.DeviceId, "project.put", conflict.Id,
                    (long)project["entityVersion"]!, new { project = projectPayload }, cancellationToken).ConfigureAwait(false);
            }
            return;
        }
        var providerOwnedTitles = await ReadProviderOwnedTaskTitlesAsync(connection, conflict.TaskIds, cancellationToken).ConfigureAwait(false);
        if (!keepDesktop)
        {
            var related = conflict.Dependents.Prepend(conflict).ToArray();
            var recoveryTaskIds = related.Where(c => c.RetainsRecoveryCopy).Select(c => c.Id).Distinct().ToArray();
            var dateTasks = related
                .Where(c => c.Fields.ContainsKey("plannedOn") || c.Fields.ContainsKey("plannedAt")).Select(c => c.Id)
                .Concat(recoveryTaskIds).Distinct().ToArray();
            var titleTasks = related.Where(c => c.Fields.ContainsKey("title") && !providerOwnedTitles.ContainsKey(c.Id)).Select(c => c.Id)
                .Concat(related.Where(c => c.RetainsRecoveryCopy).Select(c => c.Id)).Distinct().ToArray();
            await WorkspaceExecuteAsync(connection, "DELETE FROM pending_task_date_updates WHERE task_id IN(SELECT value FROM json_each(@ids))", cancellationToken,
                ("@ids", JsonSerializer.Serialize(dateTasks))).ConfigureAwait(false);
            await WorkspaceExecuteAsync(connection, "DELETE FROM failed_provider_writes WHERE type='date-update' AND task_id IN(SELECT value FROM json_each(@ids))", cancellationToken,
                ("@ids", JsonSerializer.Serialize(dateTasks))).ConfigureAwait(false);
            await WorkspaceExecuteAsync(connection, "DELETE FROM pending_completions WHERE task_id IN(SELECT value FROM json_each(@ids))", cancellationToken,
                ("@ids", JsonSerializer.Serialize(recoveryTaskIds))).ConfigureAwait(false);
            await WorkspaceExecuteAsync(connection, "DELETE FROM failed_provider_writes WHERE type='completion' AND task_id IN(SELECT value FROM json_each(@ids))", cancellationToken,
                ("@ids", JsonSerializer.Serialize(recoveryTaskIds))).ConfigureAwait(false);
            await WorkspaceExecuteAsync(connection, "DELETE FROM pending_task_title_updates WHERE task_id IN(SELECT value FROM json_each(@ids))", cancellationToken,
                ("@ids", JsonSerializer.Serialize(titleTasks))).ConfigureAwait(false);
            await WorkspaceExecuteAsync(connection, "DELETE FROM failed_provider_writes WHERE type='title-update' AND task_id IN(SELECT value FROM json_each(@ids))", cancellationToken,
                ("@ids", JsonSerializer.Serialize(titleTasks))).ConfigureAwait(false);
            foreach (var recovery in conflict.Dependents.Prepend(conflict).Where(c => c.RetainsRecoveryCopy))
            {
                await WorkspaceExecuteAsync(connection, """
                    INSERT OR IGNORE INTO personal_cloud_task_recovery(instance_id,task_id)
                    SELECT @i,id FROM tasks WHERE id=@e
                    """, cancellationToken, ("@i", instanceId), ("@e", recovery.Id)).ConfigureAwait(false);
                await WorkspaceExecuteAsync(connection, """
                    UPDATE provider_source_items SET
                        adoption_state=CASE WHEN adoption_state=@adopted THEN @ignored ELSE adoption_state END,
                        adopted_task_id=NULL, updated_at=@now
                    WHERE adopted_task_id=@e;
                    UPDATE tasks SET source_integration_id=NULL, source_connection_id=NULL, source_external_id=NULL,
                        source_provider_task_id=NULL, source_url=NULL,
                        source_metadata=CASE WHEN json_extract(source_metadata,'$.msToDoReminderApplied')=1
                            THEN '{"msToDoReminderApplied":true}' ELSE NULL END, revision=revision+1
                    WHERE id=@e AND source_integration_id IS NOT NULL;
                    """, cancellationToken, ("@e", recovery.Id), ("@ignored", ProviderSourceAdoptionStates.Ignored),
                    ("@adopted", ProviderSourceAdoptionStates.Adopted),
                    ("@now", ToDbDate(DateTimeOffset.UtcNow))).ConfigureAwait(false);
            }
        }
        // A new task the cloud never accepted, deleted here, stays in Recently deleted: there is no cloud copy to bring it back from.
        var staysDeleted = new List<string>();
        if (!keepDesktop)
            foreach (var recovery in conflict.Dependents.Prepend(conflict).Where(c => c.RetainsRecoveryCopy))
                if (await IsDeletedHereAsync(connection, recovery.Id, cancellationToken).ConfigureAwait(false))
                    staysDeleted.Add(recovery.Id);
        var records = new List<JsonObject>();
        foreach (var id in conflict.TaskIds.Where(id => id != conflict.Id))
        {
            var cached = await ReadWorkspaceRecordAsync(connection, instanceId, "tasks", id, cancellationToken).ConfigureAwait(false);
            var restored = cached is { } cloud ? JsonNode.Parse(cloud.GetRawText())!.AsObject() : conflict.Dependents.FirstOrDefault(c => c.Id == id)?.Base?.DeepClone().AsObject();
            if (restored is not null) records.Add(restored);
        }
        var ids = JsonSerializer.Serialize(conflict.TaskIds);
        await WorkspaceExecuteAsync(connection, "DELETE FROM personal_cloud_workspace_indirect_versions WHERE mutation_id IN (SELECT mutation_id FROM personal_cloud_task_conflicts WHERE instance_id=@i AND entity_id IN(SELECT value FROM json_each(@ids)))", cancellationToken, ("@i", instanceId), ("@ids", ids)).ConfigureAwait(false);
        await WorkspaceExecuteAsync(connection, "DELETE FROM personal_cloud_task_conflicts WHERE instance_id=@i AND entity_id IN(SELECT value FROM json_each(@ids))", cancellationToken, ("@i", instanceId), ("@ids", ids)).ConfigureAwait(false);
        if (!keepDesktop)
            await WorkspaceExecuteAsync(connection, "DELETE FROM personal_cloud_workspace_indirect_versions WHERE instance_id=@i AND kind='tasks' AND entity_id IN(SELECT value FROM json_each(@ids))", cancellationToken,
                ("@i", instanceId), ("@ids", ids)).ConfigureAwait(false);
        await WorkspaceExecuteAsync(connection, "DELETE FROM personal_cloud_tombstones WHERE instance_id=@i AND product='tasks' AND entity_id IN(SELECT value FROM json_each(@ids))", cancellationToken, ("@i", instanceId),
            ("@ids", JsonSerializer.Serialize(records.Where(r => r["deletedAt"] is null).Select(r => r["id"]!.GetValue<string>())))).ConfigureAwait(false);
        var record = (conflict.Cloud ?? conflict.Base)?.DeepClone().AsObject();
        // Without a Recently deleted entry, the tombstone is all that keeps a deleted task hidden.
        if (record?["deletedAt"] is null && !(staysDeleted.Contains(conflict.Id) &&
            await ScalarTextAsync(connection, "SELECT task_id FROM recently_deleted_tasks WHERE task_id=@id", cancellationToken, ("@id", conflict.Id)).ConfigureAwait(false) is null))
            await WorkspaceExecuteAsync(connection, "DELETE FROM personal_cloud_tombstones WHERE instance_id=@i AND product='tasks' AND entity_id=@e", cancellationToken, ("@i", instanceId), ("@e", conflict.Id)).ConfigureAwait(false);
        var differing = new Dictionary<string, object?>();
        if (keepDesktop)
            foreach (var field in conflict.Fields.Where(f => !JsonNode.DeepEquals(f.Value, record![f.Key])).ToArray())
            {
                if (field.Key == "title" && providerOwnedTitles.ContainsKey(conflict.Id)) continue;
                record![field.Key] = field.Value?.DeepClone(); differing[field.Key] = field.Value?.DeepClone();
            }
        if (record is not null) records.Insert(0, record);
        if (!keepDesktop)
        {
            var deferred = connection.CreateCommand();
            deferred.CommandText = """
                SELECT canonical_json FROM personal_cloud_deferred_changes
                WHERE instance_id=@i AND product='tasks' AND entity_id IN(SELECT value FROM json_each(@ids))
                  AND json_extract(canonical_json,'$.operation')='task.deleted'
                ORDER BY change_seq
                """;
            deferred.Parameters.AddWithValue("@i", instanceId);
            deferred.Parameters.AddWithValue("@ids", ids);
            var deletions = new Dictionary<string, PersonalCloudTaskDeletedChange>(StringComparer.Ordinal);
            await using (var reader = await deferred.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var deletion = PersonalCloudK0Codec.Deserialize<PersonalCloudTaskDeletedChange>(reader.GetString(0));
                    deletions[deletion.EntityId] = deletion;
                }
            foreach (var deletion in deletions.Values)
            {
                var confirmed = await ReadStoredPersonalCloudEntityVersionAsync(connection, instanceId, deletion.EntityId, cancellationToken).ConfigureAwait(false);
                if (confirmed is null || deletion.EntityVersion > confirmed)
                {
                    records.RemoveAll(task => task["id"]?.GetValue<string>() == deletion.EntityId);
                    await WorkspaceExecuteAsync(connection, """
                        DELETE FROM recently_deleted_tasks WHERE task_id=@e AND (NOT @restorable OR deleted_at<>@a)
                        """, cancellationToken, ("@e", deletion.EntityId), ("@restorable", deletion.Payload.Restorable),
                        ("@a", ParseProtocolTimestamp(deletion.Payload.Task.DeletedAt).ToUnixTimeMilliseconds())).ConfigureAwait(false);
                    await ApplyCloudTaskTombstoneAsync(connection, instanceId, deletion, recordTrash: true, cancellationToken).ConfigureAwait(false);
                    await UpsertPersonalCloudEntityVersionAsync(connection, instanceId, deletion.EntityId, deletion.EntityVersion, cancellationToken).ConfigureAwait(false);
                }
                await WorkspaceExecuteAsync(connection, """
                    DELETE FROM personal_cloud_deferred_changes WHERE instance_id=@i AND product='tasks' AND entity_id=@e AND change_seq<=@q
                    """, cancellationToken, ("@i", instanceId), ("@e", deletion.EntityId), ("@q", deletion.ChangeSeq)).ConfigureAwait(false);
            }
            foreach (var purged in records.Where(task => task["purged"] is not null).ToArray())
            {
                records.Remove(purged);
                await RemovePurgedTaskAsync(connection, instanceId, purged["id"]!.GetValue<string>(), purged["entityVersion"]!.GetValue<long>(),
                    ParseProtocolTimestamp(purged["deletedAt"]!.GetValue<string>()), cancellationToken).ConfigureAwait(false);
            }
            await WorkspaceExecuteAsync(connection, """
                DELETE FROM recently_deleted_tasks WHERE task_id IN(SELECT value FROM json_each(@ids))
                  AND task_id NOT IN(SELECT value FROM json_each(@kept))
                  AND NOT EXISTS(SELECT 1 FROM personal_cloud_tombstones WHERE instance_id=@i AND entity_id=task_id)
                """, cancellationToken, ("@i", instanceId), ("@ids", ids), ("@kept", JsonSerializer.Serialize(staysDeleted))).ConfigureAwait(false);
        }
        foreach (var cloudTask in records)
            if (cloudTask["id"]?.GetValue<string>() is { } taskId && providerOwnedTitles.TryGetValue(taskId, out var providerTitle))
                cloudTask["title"] = providerTitle;
        using var payload = JsonDocument.Parse(PersonalCloudK0Codec.Serialize(new { spaces = Array.Empty<object>(), projects = Array.Empty<object>(), tasks = records }));
        await ApplyWorkspacePayloadAsync(connection, instanceId, payload.RootElement, cancellationToken, applyStoredTask: true).ConfigureAwait(false);
        // The cloud never accepted these restores, so the tasks return to Recently deleted with the cloud's date.
        var restores = conflict.Dependents.Prepend(conflict).Where(c => c.Operations.Contains("task.restore")).Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var deleted in records.Where(task => task["deletedAt"] is not null && restores.Contains(task["id"]!.GetValue<string>())))
        {
            var id = deleted["id"]!.GetValue<string>();
            await WorkspaceExecuteAsync(connection, "DELETE FROM recently_deleted_tasks WHERE task_id=@id", cancellationToken, ("@id", id)).ConfigureAwait(false);
            await RecordRecentlyDeletedSubtreeAsync(connection, id, id, ParseProtocolTimestamp(deleted["deletedAt"]!.GetValue<string>()),
                cancellationToken, deleted["projectId"]?.GetValue<string>()).ConfigureAwait(false);
        }
        await DetachPersonalCloudOrphansAsync(connection, instanceId, includeMissing: false, cancellationToken).ConfigureAwait(false);
        if (differing.Count > 0)
            // Built on the newest version known here: one that arrived behind the parked edits is newer than the saved record.
            await AppendWorkspaceMutationAsync(connection, instanceId, conflict.DeviceId, "task.patch", conflict.Id,
                Math.Max(conflict.Cloud!["entityVersion"]!.GetValue<long>(), await NewestKnownTaskVersionAsync(connection, instanceId, conflict.Id, cancellationToken).ConfigureAwait(false)),
                new { fields = differing }, cancellationToken).ConfigureAwait(false);
    }

    private async Task ResolveProjectMoveConflictAsync(SqliteConnection connection, string instanceId, ConflictState conflict, CancellationToken cancellationToken)
    {
        if (conflict.Cloud is null)
            throw new PersonalCloudK0ContractException("pending_intents", "Sync the cloud project record before resolving this move.");
        var deviceId = conflict.DeviceId;
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT canonical_json,1 FROM personal_cloud_task_conflicts WHERE instance_id=@i AND device_id=@d AND entity_id=@e
            UNION ALL
            SELECT canonical_json,0 FROM personal_cloud_outbox WHERE instance_id=@i AND device_id=@d AND acknowledged_at IS NULL
            """;
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@d", deviceId);
        command.Parameters.AddWithValue("@e", conflict.Id);
        var rejected = new List<JsonObject>();
        var held = new List<JsonObject>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                (reader.GetInt64(1) == 1 ? rejected : held).Add(JsonNode.Parse(reader.GetString(0))!.AsObject());
        held.Sort((a, b) => ((long)a["deviceSequence"]!).CompareTo((long)b["deviceSequence"]!));

        var rejectedMoves = rejected.Where(m => (string?)m["operation"] == "project.move").ToArray();
        var laterMoves = held.Where(m => (string?)m["operation"] == "project.move").ToArray();
        var moveEntities = new Dictionary<string, HashSet<(string Kind, string Id)>>(StringComparer.Ordinal);
        foreach (var move in rejectedMoves.Concat(laterMoves))
        {
            var mutationId = (string)move["mutationId"]!;
            var entities = new HashSet<(string Kind, string Id)> { ("projects", (string)move["entityId"]!) };
            var indirect = connection.CreateCommand();
            indirect.CommandText = """
                SELECT kind,entity_id FROM personal_cloud_workspace_indirect_versions
                WHERE instance_id=@i AND mutation_id=@m AND kind IN('projects','tasks','labels')
                """;
            indirect.Parameters.AddWithValue("@i", instanceId);
            indirect.Parameters.AddWithValue("@m", mutationId);
            await using var reader = await indirect.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                entities.Add((reader.GetString(0), reader.GetString(1)));
            moveEntities.Add(mutationId, entities);
        }
        var rejectedEntities = rejectedMoves.SelectMany(m => moveEntities[(string)m["mutationId"]!]).ToHashSet();
        var restore = moveEntities.Values.SelectMany(entities => entities).Distinct().ToArray();
        var movingIds = JsonSerializer.Serialize(moveEntities.Keys);
        var rejectedIds = JsonSerializer.Serialize(rejected.Select(m => (string)m["mutationId"]!));
        var heldIds = JsonSerializer.Serialize(held.Select(m => (string)m["mutationId"]!));
        command = connection.CreateCommand();
        command.CommandText = """
            SELECT next_device_sequence - (
                SELECT COUNT(*) FROM personal_cloud_outbox
                WHERE instance_id=@i AND device_id=@d AND acknowledged_at IS NULL AND device_sequence IS NOT NULL)
            FROM personal_cloud_device_state WHERE instance_id=@i AND device_id=@d
            """;
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@d", deviceId);
        var head = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
        await WorkspaceExecuteAsync(connection, """
            DELETE FROM personal_cloud_workspace_indirect_versions WHERE instance_id=@i
              AND (mutation_id IN(SELECT value FROM json_each(@moves)) OR mutation_id IN(SELECT value FROM json_each(@rejected)));
            DELETE FROM personal_cloud_task_conflicts WHERE instance_id=@i AND device_id=@d AND entity_id=@e;
            DELETE FROM personal_cloud_outbox WHERE mutation_id IN(SELECT value FROM json_each(@held));
            UPDATE personal_cloud_device_state SET next_device_sequence=@q WHERE instance_id=@i AND device_id=@d;
            """, cancellationToken, ("@i", instanceId), ("@d", deviceId), ("@e", conflict.Id), ("@moves", movingIds), ("@held", heldIds),
            ("@q", head), ("@rejected", rejectedIds)).ConfigureAwait(false);
        var records = new Dictionary<string, List<JsonElement>> { ["spaces"] = [], ["projects"] = [], ["labels"] = [], ["tasks"] = [] };
        foreach (var (kind, id) in restore)
        {
            if (await ReadWorkspaceRecordAsync(connection, instanceId, kind, id, cancellationToken).ConfigureAwait(false) is { } record)
                records[kind].Add(record);
            else if (kind == "labels" && !held.Any(m => (string?)m["entityId"] == id && (string?)m["operation"] == "label.put"))
                await WorkspaceExecuteAsync(connection, "DELETE FROM labels WHERE id=@e", cancellationToken, ("@e", id)).ConfigureAwait(false);
        }
        foreach (var task in records["tasks"].Where(t => WText(t, "deletedAt") is null))
            await WorkspaceExecuteAsync(connection, """
                DELETE FROM personal_cloud_tombstones WHERE instance_id=@i AND product='tasks' AND entity_id=@e
                  AND NOT EXISTS (SELECT 1 FROM json_each(@held) WHERE json_extract(value,'$.entityId')=@e AND json_extract(value,'$.operation')='task.delete')
                """, cancellationToken, ("@i", instanceId), ("@e", WText(task, "id")),
                ("@held", rejectedEntities.Contains(("tasks", WText(task, "id")!)) ? "[]" : JsonSerializer.Serialize(held))).ConfigureAwait(false);
        var providerTitles = await ReadProviderOwnedTaskTitlesAsync(connection, records["tasks"].Select(t => WText(t, "id")!), cancellationToken).ConfigureAwait(false);
        for (var i = 0; i < records["tasks"].Count; i++)
        {
            var task = records["tasks"][i];
            if (!providerTitles.TryGetValue(WText(task, "id")!, out var title)) continue;
            var node = JsonNode.Parse(task.GetRawText())!.AsObject();
            node["title"] = title;
            records["tasks"][i] = JsonSerializer.SerializeToElement(node);
        }
        await ApplyWorkspacePayloadAsync(connection, instanceId, JsonSerializer.SerializeToElement(records), cancellationToken,
            applyStoredTask: true, applyStoredMetadata: true).ConfigureAwait(false);
        foreach (var project in records["projects"].Where(p => WText(p, "deletedAt") is null))
            await MoveMicrosoftToDoProjectDestinationsAsync(connection, [WText(project, "id")!], WText(project, "spaceId")!, cancellationToken).ConfigureAwait(false);

        var restoredTasks = records["tasks"].Where(t => WText(t, "deletedAt") is null).Select(t => WText(t, "id")!).ToHashSet(StringComparer.Ordinal);
        foreach (var mutation in held.Where(m => (string?)m["operation"] == "task.patch"))
        {
            var id = (string)mutation["entityId"]!;
            if (!restoredTasks.Contains(id) || rejectedEntities.Contains(("tasks", id))) continue;
            var task = (await SqliteTaskReadQueries.ReadTasksAsync(connection, cancellationToken, id).ConfigureAwait(false)).SingleOrDefault();
            if (task is not null)
            {
                var patched = ApplyTaskPatch(task, JsonSerializer.SerializeToElement(mutation["payload"]!["fields"]));
                await UpsertTaskCoreAsync(connection, patched, cancellationToken, retainReminder: true).ConfigureAwait(false);
                if (patched.ChecklistOrder != task.ChecklistOrder)
                    await WorkspaceExecuteAsync(connection, "UPDATE tasks SET checklist_order=@o WHERE id=@id", cancellationToken,
                        ("@id", id), ("@o", patched.ChecklistOrder is { } order ? order : DBNull.Value)).ConfigureAwait(false);
            }
        }
        var taskIds = held.Where(m => ((string)m["operation"]!).StartsWith("task.", StringComparison.Ordinal))
            .Select(m => (string)m["entityId"]!).Concat(restore.Where(e => e.Kind == "tasks").Select(e => e.Id));
        var normalized = await NormalizeHeldTasksAsync(connection, taskIds, cancellationToken).ConfigureAwait(false);
        var restoredProjectSpaces = records["projects"].Where(p => WText(p, "deletedAt") is null)
            .ToDictionary(p => WText(p, "id")!, p => WText(p, "spaceId")!, StringComparer.Ordinal);
        foreach (var mutation in held)
        {
            var id = (string)mutation["entityId"]!;
            var oldId = (string)mutation["mutationId"]!;
            var operation = (string)mutation["operation"]!;
            var kind = ConflictRecordKind(operation);
            if (operation == "project.move")
            {
                var target = (string)mutation["payload"]!["spaceId"]!;
                var name = (string?)mutation["payload"]!["name"];
                var projects = await ReadProjectsAsync(connection, null, true, cancellationToken).ConfigureAwait(false);
                if (projects.Any(p => p.Id == id && p.SpaceId == target)) continue;
                var plan = await ReadProjectMovePlanAsync(connection, id, target, name, cancellationToken).ConfigureAwait(false);
                var original = moveEntities[oldId];
                if (plan.Projects.Any(p => !original.Contains(("projects", p.Id))) ||
                    plan.Preview.BlockedTasks.Count > 0 || plan.Preview.NameClashes.Count > 0)
                {
                    mutation["deviceSequence"] = head;
                    await WorkspaceExecuteAsync(connection, """
                        INSERT INTO personal_cloud_task_conflicts(mutation_id,instance_id,device_id,entity_id,device_sequence,canonical_json,rejection_code)
                        VALUES(@m,@i,@d,@e,@q,@j,'preview_changed')
                        """, cancellationToken, ("@m", oldId), ("@i", instanceId), ("@d", deviceId), ("@e", id),
                        ("@q", head), ("@j", PersonalCloudK0Codec.Canonicalize(mutation.ToJsonString()))).ConfigureAwait(false);
                    continue;
                }
                await MoveProjectCoreAsync(connection, id, target, name, instanceId, deviceId, cancellationToken,
                    originalVersion: (long?)mutation["baseEntityVersion"]).ConfigureAwait(false);
                continue;
            }
            if (rejectedEntities.Contains((kind, id)))
            {
                await WorkspaceExecuteAsync(connection, "DELETE FROM personal_cloud_workspace_indirect_versions WHERE mutation_id=@m",
                    cancellationToken, ("@m", oldId)).ConfigureAwait(false);
                continue;
            }
            await RegenerateHeldMutationAsync(connection, instanceId, deviceId, mutation,
                kind == "tasks" ? normalized.GetValueOrDefault(id) : null, restoredProjectSpaces, cancellationToken).ConfigureAwait(false);
        }
        await DetachPersonalCloudOrphansAsync(connection, instanceId, includeMissing: false, cancellationToken).ConfigureAwait(false);
    }

    private sealed record HeldTaskNormalization(TaskItem Before, string SpaceId, string? ProjectId, IReadOnlyList<LabelItem> Labels)
    {
        public bool WasLabelDetached(string id) => Before.Labels.Any(label => label.Id == id) && !Labels.Any(label => label.Id == id);
    }

    private async Task<Dictionary<string, HeldTaskNormalization>> NormalizeHeldTasksAsync(SqliteConnection connection, IEnumerable<string> ids, CancellationToken cancellationToken)
    {
        var tasks = (await ReadTasksAsync(connection, cancellationToken).ConfigureAwait(false)).ToDictionary(t => t.Id, StringComparer.Ordinal);
        var projects = (await ReadProjectsAsync(connection, null, true, cancellationToken).ConfigureAwait(false)).ToDictionary(p => p.Id, StringComparer.Ordinal);
        var normalized = new Dictionary<string, HeldTaskNormalization>(StringComparer.Ordinal);
        foreach (var id in ids.Distinct(StringComparer.Ordinal))
        {
            if (!tasks.TryGetValue(id, out var task)) continue;
            var root = task;
            var seen = new HashSet<string>(StringComparer.Ordinal) { id };
            while (root.ParentId is { } parent && tasks.TryGetValue(parent, out var next) && seen.Add(parent))
                root = next;
            var space = root.ProjectId is { } project && projects.TryGetValue(project, out var assigned) ? assigned.SpaceId : root.SpaceId;
            var projectId = task.ProjectId is { } assignment && projects.TryGetValue(assignment, out var taskProject) && taskProject.SpaceId == space
                ? assignment : null;
            var labels = task.Labels.Where(l => l.IsVisibleIn(space)).ToArray();
            if (task.SpaceId == space && task.ProjectId == projectId && labels.Length == task.Labels.Count) continue;
            normalized.Add(id, new(task, space, projectId, labels));
            await WorkspaceExecuteAsync(connection, """
                UPDATE tasks SET space_id=@s,project_id=@p,revision=revision+1
                WHERE id=@e AND (space_id<>@s OR project_id IS NOT @p);
                DELETE FROM task_labels WHERE task_id=@e AND label_id IN(SELECT id FROM labels WHERE space_id<>@s);
                """, cancellationToken, ("@s", space), ("@p", projectId), ("@e", id)).ConfigureAwait(false);
        }
        return normalized;
    }

    private async Task RegenerateHeldMutationAsync(SqliteConnection connection, string instanceId, string deviceId,
        JsonObject mutation, HeldTaskNormalization? normalized, IReadOnlyDictionary<string, string> restoredProjectSpaces,
        CancellationToken cancellationToken)
    {
        var id = (string)mutation["entityId"]!;
        var oldId = (string)mutation["mutationId"]!;
        var operation = (string)mutation["operation"]!;
        var payload = mutation["payload"]!.AsObject();
        if (operation == "task.createRich" && payload["task"] is JsonObject create &&
            (string?)create["projectId"] is { } project && restoredProjectSpaces.TryGetValue(project, out var projectSpace) &&
            normalized is null && (string?)create["spaceId"] != projectSpace)
            create["projectId"] = null;
        if (normalized is { } changes)
        {
            var before = changes.Before;
            if (operation == "task.createRich")
            {
                var task = payload["task"]!.AsObject();
                if (before.SpaceId != changes.SpaceId && (string?)task["spaceId"] == before.SpaceId) task["spaceId"] = changes.SpaceId;
                if (before.ProjectId != changes.ProjectId && (string?)task["projectId"] == before.ProjectId) task["projectId"] = changes.ProjectId;
                var visibleIds = changes.Labels.Select(label => label.Id).ToHashSet(StringComparer.Ordinal);
                var labels = task["labels"]!.AsArray();
                for (var i = labels.Count - 1; i >= 0; i--)
                    if (!visibleIds.Contains((string)labels[i]!["id"]!)) labels.RemoveAt(i);
            }
            else if (operation == "task.setProject" && before.ProjectId != changes.ProjectId &&
                (string?)payload["project"]?["id"] == before.ProjectId)
                payload["project"] = null;
            else if (operation == "task.patch" && before.ProjectId != changes.ProjectId &&
                payload["fields"]!.AsObject().ContainsKey("projectId") && (string?)payload["fields"]!["projectId"] == before.ProjectId)
                payload["fields"]!["projectId"] = changes.ProjectId;
            else if (operation == "task.addLabel" && changes.WasLabelDetached((string)payload["label"]!["id"]!))
                return;
        }
        var entry = await AppendWorkspaceMutationAsync(connection, instanceId, deviceId, operation, id, (long?)mutation["baseEntityVersion"], payload, cancellationToken).ConfigureAwait(false);
        await WorkspaceExecuteAsync(connection, """
            UPDATE personal_cloud_workspace_indirect_versions SET mutation_id=@n WHERE mutation_id=@m;
            UPDATE personal_cloud_provider_attempts SET result_mutation_id=@n WHERE result_mutation_id=@m;
            """, cancellationToken, ("@n", entry.MutationId), ("@m", oldId)).ConfigureAwait(false);
    }
}
