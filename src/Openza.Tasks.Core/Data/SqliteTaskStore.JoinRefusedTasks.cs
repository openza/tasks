using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Core.Data;

/// <summary>
/// Personal Cloud keeps one task for each connected-app item. When another computer brought the same Todoist or
/// Microsoft To Do item into the cloud first, this computer's own copy is refused as a source conflict. The two copies
/// started from the same item, so the copy here is joined to the cloud copy: what was set only here is sent to the
/// cloud copy as an ordinary edit, and the copy here gives way. A detail set differently in both copies is never
/// chosen here; that conflict stays for the person.
/// </summary>
public sealed partial class SqliteTaskStore
{
    /// <summary>The details a person edits that Personal Cloud accepts in a task.patch of a connected-app task.</summary>
    private static readonly string[] JoinableTaskFields =
    [
        "notes", "workflowStatus", "priority", "plannedOn", "plannedAt", "deadlineOn", "deadlineAt",
        "scheduledStart", "scheduledEnd", "durationMinutes", "recurrenceRule", "projectId",
    ];

    /// <summary>Details that change together: one copy's day is never paired with the other copy's time.</summary>
    private static readonly string[][] JoinedTaskFieldGroups =
    [
        ["plannedOn", "plannedAt"], ["deadlineOn", "deadlineAt"], ["scheduledStart", "scheduledEnd", "durationMinutes"],
        ["notes"], ["workflowStatus"], ["priority"], ["recurrenceRule"], ["projectId"],
    ];

    /// <summary>Details the connected app also holds, with the name the source snapshot gives each.</summary>
    private static readonly Dictionary<string, string> JoinSourceFields = new(StringComparer.Ordinal)
    {
        ["plannedOn"] = "plannedOn", ["plannedAt"] = "plannedAt", ["deadlineOn"] = "deadlineOn", ["deadlineAt"] = "deadlineAt",
        ["priority"] = "priority", ["recurrenceRule"] = "recurrenceRule",
    };

    /// <summary>How the copy here joins the cloud copy, or null when it can't be joined without a person.</summary>
    /// <param name="Fill">Details only this computer set or changed, which the cloud copy gains.</param>
    /// <param name="Differing">Details the two copies hold differently. Only the person chooses between them.</param>
    /// <param name="Token">Changes whenever what the person would be choosing between changes.</param>
    /// <param name="Labels">Labels only the copy here has, as the cloud knows them, which the cloud copy gains.</param>
    /// <param name="CompletedAt">When the copy here was finished, if the cloud copy is still open.</param>
    private sealed record RefusedCopyJoin(string CloudTaskId, long CloudVersion, Dictionary<string, JsonNode?> Fill,
        Dictionary<string, (JsonNode? Here, JsonNode? There)> Differing, string Token)
    {
        public IReadOnlyList<(string Id, string Name)> Labels { get; init; } = [];
        public DateTimeOffset? CompletedAt { get; init; }
        /// <summary>The cloud copy was finished, and the connected app still shows the task open since.</summary>
        public bool Reopen { get; init; }
    }

    /// <summary>Changes that may be parked behind the new task: the copy here is judged as it is now, which includes them.</summary>
    private static readonly HashSet<string> JoinableLaterOperations = new(StringComparer.Ordinal)
    {
        "task.complete", "task.reopen", "task.addLabel", "task.removeLabel", "task.setProject",
    };

    /// <summary>
    /// Finds the cloud copy of a refused new connected-app task and works out what the copy here adds to it.
    /// Returns null when the copies can't be joined without losing something, for example when the copy here has a
    /// label the cloud copy lacks or a Todoist write still waiting to go out.
    /// </summary>
    private static async Task<RefusedCopyJoin?> PlanRefusedCopyJoinAsync(SqliteConnection connection, string instanceId, ConflictState conflict,
        CancellationToken cancellationToken)
    {
        if (conflict.RejectionCode != "source_identity_conflict" || conflict.Cloud is not null || conflict.Dependents.Count > 0 ||
            conflict.TaskIds.Count != 1 || conflict.IsProjectEdit || conflict.IsProjectMove ||
            conflict.CreatedTask is null || conflict.CreatedSource is not { } source ||
            // Single-task edits are folded into Fields and not listed. A move to another Space or under another
            // task leaves the conflict for the person.
            conflict.Operations.Count == 0 || conflict.Operations[0] != "task.createRich" ||
            conflict.Operations.Skip(1).Any(operation => !JoinableLaterOperations.Contains(operation)))
            return null;
        if (await TaskHasChildrenAsync(connection, conflict.Id, cancellationToken).ConfigureAwait(false) ||
            await HasProviderWritesAsync(connection, conflict.Id, cancellationToken).ConfigureAwait(false))
            return null;
        var kind = JoinText(source["integrationKind"]); var hash = JoinText(source["externalIdHash"]);
        if (kind is null || hash is null) return null;
        var match = connection.CreateCommand();
        match.CommandText = """
            SELECT r.canonical_json FROM personal_cloud_workspace_records r JOIN tasks t ON t.id=r.entity_id
            WHERE r.instance_id=@i AND r.kind='tasks' AND r.entity_id<>@id
              AND json_extract(r.canonical_json,'$.source.integrationKind')=@kind
              AND json_extract(r.canonical_json,'$.source.externalIdHash')=@hash
              AND json_extract(r.canonical_json,'$.deletedAt') IS NULL
              AND NOT EXISTS(SELECT 1 FROM personal_cloud_tombstones d WHERE d.instance_id=r.instance_id AND d.entity_id=r.entity_id)
              AND NOT EXISTS(SELECT 1 FROM recently_deleted_tasks x WHERE x.task_id=r.entity_id)
              AND NOT EXISTS(SELECT 1 FROM personal_cloud_task_conflicts c WHERE c.instance_id=r.instance_id AND c.entity_id=r.entity_id)
            """;
        match.Parameters.AddWithValue("@i", instanceId);
        match.Parameters.AddWithValue("@id", conflict.Id);
        match.Parameters.AddWithValue("@kind", kind);
        match.Parameters.AddWithValue("@hash", hash);
        var matches = new List<string>();
        await using (var reader = await match.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                matches.Add(reader.GetString(0));
        if (matches.Count != 1) return null;
        var cloudId = JoinText(JsonNode.Parse(matches[0])!["id"])!;
        if (await ReadCurrentCloudTaskRecordAsync(connection, instanceId, cloudId, cancellationToken).ConfigureAwait(false) is not { } cloud) return null;
        // Edited since the last full download: when it last changed is not known here.
        var changedSinceDownload = cloud["entityVersion"]!.GetValue<long>() != JsonNode.Parse(matches[0])!["entityVersion"]!.GetValue<long>();
        if (await TaskHasUploadsAsync(connection, instanceId, cloudId, cancellationToken).ConfigureAwait(false)) return null;

        // The copy here as it is now. A refresh from the connected app changes it without queuing anything.
        var local = (await SqliteTaskReadQueries.ReadTasksAsync(connection, cancellationToken, conflict.Id).ConfigureAwait(false)).FirstOrDefault();
        var cloudLocal = (await SqliteTaskReadQueries.ReadTasksAsync(connection, cancellationToken, cloudId).ConfigureAwait(false)).FirstOrDefault();
        if (local is null || cloudLocal is null || local.ParentId is not null || local.SpaceId != JoinText(cloud["spaceId"]) ||
            local.ReminderAt is not null && cloudLocal.ReminderAt is not null && local.ReminderAt != cloudLocal.ReminderAt)
            return null;
        // Finished here by this computer and still open in the cloud: the cloud copy is finished too, unless the cloud copy
        // changed after that (it may have been finished and reopened there). Finished in the cloud and open here is the
        // cloud's answer, unless this computer reopened it, or the connected app still showed the task open after that
        // finish: then the cloud copy is reopened. A copy finished here only by a refresh from the connected app is left
        // for the person: the cloud copy may have been reopened on purpose.
        var cloudOpen = JoinText(cloud["completionState"]) == "open";
        var parked = await ReadParkedOperationsAsync(connection, instanceId, conflict.Id, cancellationToken).ConfigureAwait(false);
        DateTimeOffset? completedAt = null;
        if (local.IsCompleted && cloudOpen)
        {
            var finish = parked.LastOrDefault(operation => operation.Operation is "task.complete" or "task.reopen");
            if (finish.Operation != "task.complete" || JoinText(finish.Payload?["completedAt"]) is not { } at ||
                !DateTimeOffset.TryParse(at, out var finishedAt))
                return null;
            if (changedSinceDownload) return null;
            if (JoinText(cloud["updatedAt"]) is { } updated && DateTimeOffset.TryParse(updated, out var cloudChanged) && cloudChanged > finishedAt)
                return null;
            // A refresh from the connected app may have reopened and finished it again since: then it is not this
            // computer's finish that stands, and the person decides.
            if (local.CompletedAt is not { } rowFinished || Math.Abs((rowFinished - finishedAt).TotalSeconds) >= 1)
                return null;
            completedAt = finishedAt;
        }
        if (!local.IsCompleted && !cloudOpen && conflict.Operations.Contains("task.reopen")) return null;
        var reopen = !local.IsCompleted && !cloudOpen &&
            await AppShowsOpenSinceFinishAsync(connection, instanceId, conflict.Id, cloudId, JoinText(cloud["completedAt"]), cancellationToken).ConfigureAwait(false);
        var labels = await LabelsToAddToCloudCopyAsync(connection, instanceId, parked, local, cloud, cloudId, cancellationToken).ConfigureAwait(false);
        if (labels is null) return null;
        var edited = conflict.Fields.Select(field => field.Key).ToHashSet(StringComparer.Ordinal);
        if (conflict.Operations.Contains("task.setProject")) edited.Add("projectId");
        var mine = TaskRecordFields(local);
        // A copy the owner made only because this computer asked holds nothing of the person's own beyond the connected
        // app's details, so whatever the copy here has that it lacks was set here.
        var askedFor = await AddedAtOurRequestAsync(connection, instanceId, cloudId, cancellationToken).ConfigureAwait(false);

        var (app, appReadAt) = await ReadConnectedAppValuesAsync(connection, conflict.Id, cancellationToken).ConfigureAwait(false);
        var fill = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        var differing = new Dictionary<string, (JsonNode? Here, JsonNode? There)>(StringComparer.Ordinal);
        foreach (var group in JoinedTaskFieldGroups)
        {
            var changed = group.Where(name => !SameValue(name, mine[name], cloud[name])).ToArray();
            if (changed.Length == 0) continue;
            // The cloud copy gains a detail only when it has nothing there and this computer set or changed it after
            // adding. A value the copy here still holds from the connected app may be one the other computer cleared.
            var takeHere = group.All(name => IsUnset(name, cloud[name])) &&
                changed.All(name => askedFor || edited.Contains(name) ||
                    JoinSourceFields.TryGetValue(name, out var sourceName) && !SameValue(name, mine[name], source[sourceName]));
            // A detail the connected app holds needs no choice when one copy shows what the app says now and the other
            // only still holds what the app said before, so nobody typed it.
            if (!takeHere && app is not null && group.All(JoinSourceFields.ContainsKey))
            {
                bool Shows(JsonObject copy) => group.All(name => SameValue(name, copy[name], app[name]));
                bool OldAppValue(JsonObject copy, JsonNode snapshot) =>
                    group.All(name => SameValue(name, copy[name], snapshot[JoinSourceFields[name]]));
                if (Shows(cloud) && !group.Any(edited.Contains) && OldAppValue(mine, source)) continue;
                // Only when this computer read the app after the cloud copy's values were read: a failed refresh
                // leaves older ones here.
                takeHere = Shows(mine) && cloud["source"] is { } theirs && OldAppValue(cloud, theirs) &&
                    JoinText(theirs["refreshedAt"]) is { } refreshed && DateTimeOffset.TryParse(refreshed, out var theirsAt) &&
                    appReadAt >= theirsAt &&
                    // And only a recent read: the other computer sends an unchanged value again just once a week, so an
                    // older read here may be of a value the app has since left.
                    DateTimeOffset.UtcNow - appReadAt <= ConnectedAppReadIsRecent;
            }
            foreach (var name in changed)
                if (takeHere) fill[name] = mine[name]?.DeepClone();
                else differing[name] = (mine[name]?.DeepClone(), cloud[name]?.DeepClone());
        }
        // A project the cloud doesn't have, or has deleted or archived, can't be put on the cloud copy.
        var projectHere = fill.TryGetValue("projectId", out var filled) ? filled : differing.TryGetValue("projectId", out var both) ? both.Here : null;
        if (JoinText(projectHere) is { } projectId && !await ProjectUsableAsync(connection, instanceId, projectId, local.SpaceId, cancellationToken).ConfigureAwait(false))
            return null;
        var token = PersonalCloudK0Codec.ComputeCanonicalHash(PersonalCloudK0Codec.Serialize(new
        {
            cloud = cloud.ToJsonString(), mine = mine.ToJsonString(), reminder = cloudLocal.ReminderAt?.ToUnixTimeMilliseconds(),
            differing = differing.Keys.Order(StringComparer.Ordinal).ToArray(),
            labels = labels.Select(label => label.Id).ToArray(), completedAt = completedAt?.ToUnixTimeMilliseconds(), reopen,
        }));
        return new(cloudId, cloud["entityVersion"]!.GetValue<long>(), fill, differing, token) { Labels = labels, CompletedAt = completedAt, Reopen = reopen };
    }

    private static readonly TimeSpan ConnectedAppReadIsRecent = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Whether this computer read the task as open in the connected app after the cloud copy was finished, so the finish no
    /// longer stands (a repeating task moved to its next date, or it was reopened in the app). A finish that Openza sends to
    /// the app counts from when it arrived there, and not at all while it waits or after it was dismissed or refused.
    /// </summary>
    private static async Task<bool> AppShowsOpenSinceFinishAsync(SqliteConnection connection, string instanceId, string taskId, string cloudId,
        string? completedAt, CancellationToken cancellationToken)
    {
        if (!DateTimeOffset.TryParse(completedAt, out var finishedAt)) return false;
        var sent = connection.CreateCommand();
        sent.CommandText = """
            SELECT c.state,(SELECT json_extract(r.canonical_json,'$.at') FROM personal_cloud_workspace_records r
              WHERE r.instance_id=c.instance_id AND r.kind=@k AND r.entity_id=c.task_id
                AND json_extract(r.canonical_json,'$.requestedSeq')=c.requested_seq AND json_extract(r.canonical_json,'$.state')=c.state)
            FROM personal_cloud_provider_commands c WHERE c.instance_id=@i AND c.task_id=@id AND c.command='complete'
            """;
        sent.Parameters.AddWithValue("@k", CommandTimeRecordKind);
        sent.Parameters.AddWithValue("@i", instanceId);
        sent.Parameters.AddWithValue("@id", cloudId);
        await using (var request = await sent.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            if (await request.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (request.GetString(0) != "confirmed" || request.IsDBNull(1) ||
                    !DateTimeOffset.TryParse(request.GetString(1), out var deliveredAt))
                    return false;
                if (deliveredAt > finishedAt) finishedAt = deliveredAt;
            }
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT last_seen_at FROM provider_source_items
            WHERE adopted_task_id=@id AND missing_since IS NULL AND completion_state='open' LIMIT 1
            """;
        command.Parameters.AddWithValue("@id", taskId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) && ReadDate(reader, 0) > finishedAt;
    }

    /// <summary>What the connected app last told this computer about the task, or null when this computer doesn't see it.</summary>
    private static async Task<(JsonObject? Values, DateTimeOffset? ReadAt)> ReadConnectedAppValuesAsync(SqliteConnection connection, string taskId,
        CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT priority,planned_on,planned_at,deadline_on,deadline_at,recurrence_rule,last_seen_at FROM provider_source_items
            WHERE adopted_task_id=@id AND missing_since IS NULL LIMIT 1
            """;
        command.Parameters.AddWithValue("@id", taskId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return (null, null);
        string? Text(int column) => reader.IsDBNull(column) ? null : reader.GetString(column);
        DateTimeOffset? Moment(int column) => reader.IsDBNull(column) ? null : DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(column));
        return (JsonSerializer.SerializeToNode(new
        {
            priority = reader.GetInt32(0),
            plannedOn = reader.IsDBNull(2) ? Text(1) : null, plannedAt = MomentString(Moment(2)),
            deadlineOn = reader.IsDBNull(4) ? Text(3) : null, deadlineAt = MomentString(Moment(4)),
            recurrenceRule = Text(5),
        })!.AsObject(), ReadDate(reader, 6));
    }

    /// <summary>
    /// The cloud copy as Personal Cloud has it now. Its record is kept from the last full download, and edits sent in the older
    /// one-field form (from any computer) change only the task here and its version. When the version has moved past the record,
    /// what the task here shows is the newer answer, so a join never judges, or overwrites, details from an outdated copy.
    /// </summary>
    private static async Task<JsonObject?> ReadCurrentCloudTaskRecordAsync(SqliteConnection connection, string instanceId, string taskId,
        CancellationToken cancellationToken)
    {
        if (await ReadWorkspaceRecordAsync(connection, instanceId, "tasks", taskId, cancellationToken).ConfigureAwait(false) is not { } stored) return null;
        var record = JsonNode.Parse(stored.GetRawText())!.AsObject();
        var version = await ReadStoredPersonalCloudEntityVersionAsync(connection, instanceId, taskId, cancellationToken).ConfigureAwait(false);
        if (version is not { } current || current <= record["entityVersion"]!.GetValue<long>()) return record;
        var task = (await SqliteTaskReadQueries.ReadTasksAsync(connection, cancellationToken, taskId).ConfigureAwait(false)).FirstOrDefault();
        if (task is null) return null;
        foreach (var (name, value) in TaskRecordFields(task)) record[name] = value?.DeepClone();
        // A connected app's task keeps the app's title in the record; an Openza task's title is the person's.
        if (record["source"] is null) record["title"] = task.Title;
        record["completionState"] = task.IsCompleted ? "completed" : "open";
        record["completedAt"] = MomentString(task.IsCompleted ? task.CompletedAt : null);
        record["labels"] = new JsonArray(task.Labels.Select(label => (JsonNode)new JsonObject { ["id"] = label.Id, ["name"] = label.Name }).ToArray());
        record["entityVersion"] = current;
        return record;
    }

    /// <summary>
    /// Brings the saved record of a cloud task up to date after a change in the older one-field form was applied here. Done only
    /// while nothing of this computer's waits for the task, so the task here is exactly what the cloud has.
    /// </summary>
    private static async Task RefreshCloudTaskRecordAsync(SqliteConnection connection, string instanceId, string taskId, CancellationToken cancellationToken)
    {
        var busy = connection.CreateCommand();
        busy.CommandText = """
            SELECT EXISTS(SELECT 1 FROM personal_cloud_outbox WHERE instance_id=@i AND entity_id=@e AND acknowledged_at IS NULL)
              OR EXISTS(SELECT 1 FROM personal_cloud_task_conflicts WHERE instance_id=@i AND entity_id=@e)
              OR EXISTS(SELECT 1 FROM personal_cloud_deferred_changes WHERE instance_id=@i AND entity_id=@e)
            """;
        busy.Parameters.AddWithValue("@i", instanceId); busy.Parameters.AddWithValue("@e", taskId);
        if (Convert.ToInt64(await busy.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0) return;
        if (await ReadCurrentCloudTaskRecordAsync(connection, instanceId, taskId, cancellationToken).ConfigureAwait(false) is not { } record) return;
        await WorkspaceExecuteAsync(connection, """
            UPDATE personal_cloud_workspace_records SET canonical_json=@j,entity_version=@v
            WHERE instance_id=@i AND kind='tasks' AND entity_id=@e AND entity_version<@v
            """, cancellationToken, ("@j", PersonalCloudK0Codec.Canonicalize(record.ToJsonString())), ("@v", record["entityVersion"]!.GetValue<long>()),
            ("@i", instanceId), ("@e", taskId)).ConfigureAwait(false);
    }

    /// <summary>The details a person edits, in the form a Personal Cloud task record holds them.</summary>
    private static JsonObject TaskRecordFields(TaskItem task) => JsonNode.Parse(PersonalCloudK0Codec.Serialize(new
    {
        projectId = task.ProjectId, workflowStatus = task.WorkflowStatus.ToStorageValue(), priority = task.Priority,
        plannedOn = task.PlannedAt is null ? DayString(task.PlannedOn) : null, plannedAt = MomentString(task.PlannedAt),
        deadlineOn = task.DeadlineAt is null ? DayString(task.DeadlineOn) : null, deadlineAt = MomentString(task.DeadlineAt),
        scheduledStart = MomentString(task.ScheduledStart), scheduledEnd = MomentString(task.ScheduledEnd), durationMinutes = task.DurationMinutes,
        recurrenceRule = task.RecurrenceRule, notes = task.Notes,
    }))!.AsObject();

    /// <summary>Equal, counting both empty as equal and comparing times as instants.</summary>
    private static bool SameValue(string name, JsonNode? here, JsonNode? there)
    {
        if (IsUnset(name, here) && IsUnset(name, there) || JsonNode.DeepEquals(here, there)) return true;
        return JoinText(here) is { } a && JoinText(there) is { } b && DateTimeOffset.TryParse(a, out var x) && DateTimeOffset.TryParse(b, out var y) &&
            a.Contains('T') && b.Contains('T') && x == y;
    }

    private static async Task<bool> ProjectUsableAsync(SqliteConnection connection, string instanceId, string projectId, string? spaceId, CancellationToken cancellationToken)
    {
        var record = await ReadWorkspaceRecordAsync(connection, instanceId, "projects", projectId, cancellationToken).ConfigureAwait(false);
        return record is { } value && value.GetProperty("deletedAt").ValueKind == JsonValueKind.Null &&
            value.GetProperty("status").GetString() != "archived" && value.GetProperty("spaceId").GetString() == spaceId;
    }

    /// <summary>A Todoist or Microsoft To Do write for the task is waiting or failed; joining would lose it.</summary>
    private static async Task<bool> HasProviderWritesAsync(SqliteConnection connection, string taskId, CancellationToken cancellationToken)
    {
        foreach (var table in new[] { "pending_completions", "pending_task_date_updates", "pending_task_title_updates", "failed_provider_writes" })
        {
            if (!await SqliteReadValues.TableExistsAsync(connection, table, cancellationToken).ConfigureAwait(false)) continue;
            var command = connection.CreateCommand();
            command.CommandText = $"SELECT EXISTS(SELECT 1 FROM {table} WHERE task_id=@id)";
            command.Parameters.AddWithValue("@id", taskId);
            if (Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0) return true;
        }
        return false;
    }

    /// <summary>
    /// Joins the refused copy here to the cloud copy, in the caller's transaction. Details the copies hold differently
    /// take this computer's value only when the person chose to keep it.
    /// </summary>
    private async Task JoinRefusedCopyAsync(SqliteConnection connection, string instanceId, ConflictState conflict, RefusedCopyJoin join,
        bool keepDesktop, CancellationToken cancellationToken)
    {
        var localId = conflict.Id; var cloudId = join.CloudTaskId;
        var fill = new Dictionary<string, JsonNode?>(join.Fill, StringComparer.Ordinal);
        if (keepDesktop) foreach (var (name, value) in join.Differing) fill[name] = value.Here?.DeepClone();
        await WorkspaceExecuteAsync(connection, """
            DELETE FROM personal_cloud_workspace_indirect_versions WHERE mutation_id IN(SELECT mutation_id FROM personal_cloud_task_conflicts
              WHERE instance_id=@i AND entity_id=@id);
            DELETE FROM personal_cloud_task_conflicts WHERE instance_id=@i AND entity_id=@id;
            """, cancellationToken, ("@i", instanceId), ("@id", localId)).ConfigureAwait(false);

        // What only this computer keeps moves to the cloud copy here: time logged, checklist notes, links and a reminder.
        // A row the cloud copy already has (the same link on both copies) is kept once.
        foreach (var (table, column) in new[] { ("time_entries", "task_id"), ("task_enhancements", "task_id"), ("task_external_links", "task_id"), ("sync_notices", "entity_id") })
            await WorkspaceExecuteAsync(connection, $"UPDATE OR IGNORE {table} SET {column}=@to WHERE {column}=@from; DELETE FROM {table} WHERE {column}=@from;",
                cancellationToken, ("@from", localId), ("@to", cloudId)).ConfigureAwait(false);
        await WorkspaceExecuteAsync(connection, """
            UPDATE tasks SET reminder_at=(SELECT reminder_at FROM tasks WHERE id=@from), revision=revision+1
              WHERE id=@to AND reminder_at IS NULL AND (SELECT reminder_at FROM tasks WHERE id=@from) IS NOT NULL;
            """, cancellationToken, ("@from", localId), ("@to", cloudId)).ConfigureAwait(false);
        if (await SqliteReadValues.TableExistsAsync(connection, "personal_cloud_pairing_base", cancellationToken).ConfigureAwait(false))
            await WorkspaceExecuteAsync(connection, "DELETE FROM personal_cloud_pairing_base WHERE task_id=@from", cancellationToken, ("@from", localId)).ConfigureAwait(false);

        // The computer that brought the item into the cloud keeps it up to date, as for any item Connected finds already here.
        await WorkspaceExecuteAsync(connection, """
            UPDATE sync_item_links SET local_task_id=NULL,updated_at=@now WHERE local_task_id=@from;
            UPDATE provider_source_items SET adopted_task_id=NULL,adoption_state=@not_adopted,missing_since=NULL,updated_at=@now
              WHERE adopted_task_id=@from;
            DELETE FROM provider_completion_confirmations WHERE task_id=@from;
            DELETE FROM provider_ignored_completions WHERE task_id=@from;
            """, cancellationToken, ("@from", localId), ("@now", ToDbDate(DateTimeOffset.UtcNow)),
            ("@not_adopted", ProviderSourceAdoptionStates.NotAdopted)).ConfigureAwait(false);
        await WorkspaceExecuteAsync(connection, "DELETE FROM task_labels WHERE task_id=@from; DELETE FROM tasks WHERE id=@from;", cancellationToken,
            ("@from", localId)).ConfigureAwait(false);

        var version = join.CloudVersion;
        if (fill.Count > 0) await ApplyJoinFillAsync(connection, instanceId, conflict.DeviceId, cloudId, fill, version++, cancellationToken).ConfigureAwait(false);
        if (join.CompletedAt is { } completedAt)
        {
            var at = DateTimeOffset.FromUnixTimeMilliseconds(completedAt.ToUnixTimeMilliseconds());
            await WorkspaceExecuteAsync(connection, """
                UPDATE tasks SET completion_state='completed', completed_at=@at, updated_at=@now, revision=revision+1
                WHERE id=@id AND completion_state='open'
                """, cancellationToken, ("@at", at.ToUnixTimeMilliseconds()), ("@now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ("@id", cloudId)).ConfigureAwait(false);
            await SupersedeUnmaterializedProviderObservedReopensAsync(connection, cloudId, cancellationToken).ConfigureAwait(false);
            await AppendWorkspaceMutationAsync(connection, instanceId, conflict.DeviceId, PersonalCloudK0Protocol.CompleteTaskOperation, cloudId, version++,
                new { completedAt = PersonalCloudK0Mapper.FormatTimestamp(at) }, cancellationToken).ConfigureAwait(false);
        }
        if (join.Reopen)
        {
            var now = DateTimeOffset.UtcNow;
            await WorkspaceExecuteAsync(connection, """
                UPDATE tasks SET completion_state='open', completed_at=NULL, updated_at=@now, revision=revision+1
                WHERE id=@id AND completion_state='completed'
                """, cancellationToken, ("@now", now.ToUnixTimeMilliseconds()), ("@id", cloudId)).ConfigureAwait(false);
            await SupersedeUnmaterializedProviderObservedReopensAsync(connection, cloudId, cancellationToken).ConfigureAwait(false);
            await AppendWorkspaceMutationAsync(connection, instanceId, conflict.DeviceId, PersonalCloudK0Protocol.ReopenTaskOperation, cloudId, version++,
                new { reopenedAt = PersonalCloudK0Mapper.FormatTimestamp(now) }, cancellationToken).ConfigureAwait(false);
        }
        foreach (var (labelId, labelName) in join.Labels)
            await MutateTaskRelationshipWithPersonalCloudIntentCoreAsync(connection, cloudId, "task.addLabel", labelId, labelName, version++,
                instanceId, conflict.DeviceId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Shows the details on the cloud copy here and queues the edit that gives them to the cloud.</summary>
    private async Task ApplyJoinFillAsync(SqliteConnection connection, string instanceId, string deviceId, string cloudId,
        Dictionary<string, JsonNode?> fill, long version, CancellationToken cancellationToken)
    {
        var cloud = (await ReadCurrentCloudTaskRecordAsync(connection, instanceId, cloudId, cancellationToken).ConfigureAwait(false))!;
        var record = cloud.DeepClone().AsObject();
        foreach (var (name, value) in fill) record[name] = value?.DeepClone();
        using (var payload = JsonDocument.Parse(PersonalCloudK0Codec.Serialize(new { spaces = Array.Empty<object>(), projects = Array.Empty<object>(), tasks = new[] { record } })))
            await ApplyWorkspacePayloadAsync(connection, instanceId, payload.RootElement, cancellationToken, applyStoredTask: true).ConfigureAwait(false);
        // Put back what the cloud has, so the edit below is what changes it; the task here already shows the result.
        await WorkspaceExecuteAsync(connection, "UPDATE personal_cloud_workspace_records SET canonical_json=@j,entity_version=@v WHERE instance_id=@i AND kind='tasks' AND entity_id=@e",
            cancellationToken, ("@j", PersonalCloudK0Codec.Canonicalize(cloud.ToJsonString())), ("@v", cloud["entityVersion"]!.GetValue<long>()),
            ("@i", instanceId), ("@e", cloudId)).ConfigureAwait(false);
        await AppendWorkspaceMutationAsync(connection, instanceId, deviceId, "task.patch", cloudId, version,
            new { fields = fill }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The card's revision: for two copies being joined it also covers the cloud copy, so a choice never applies to details the card didn't show.</summary>
    private static async Task<string> ConflictRevisionAsync(SqliteConnection connection, string instanceId, ConflictState conflict, CancellationToken cancellationToken) =>
        await PlanRefusedCopyJoinAsync(connection, instanceId, conflict, cancellationToken).ConfigureAwait(false) is { } join
            ? PersonalCloudK0Codec.ComputeCanonicalHash(PersonalCloudK0Codec.Serialize(new { conflict = conflict.RevisionToken, join = join.Token })) : conflict.RevisionToken;

    private static bool IsUnset(string name, JsonNode? value) =>
        value is null || value is JsonValue v && (v.TryGetValue<string>(out var text) && (text.Length == 0 || name == "workflowStatus" && text == "none"));

    private static string? JoinText(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static async Task<bool> TaskHasChildrenAsync(SqliteConnection connection, string taskId, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM tasks WHERE parent_id=@id)";
        command.Parameters.AddWithValue("@id", taskId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0;
    }

    private static async Task<bool> TaskHasUploadsAsync(SqliteConnection connection, string instanceId, string taskId, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM personal_cloud_outbox WHERE instance_id=@i AND entity_id=@id AND acknowledged_at IS NULL)";
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@id", taskId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0;
    }

    /// <summary>
    /// The labels this computer added to the copy here after adding the task, which the cloud copy lacks, each as the cloud
    /// knows it. Null when the copies can't be joined without losing a label choice: a label the copy here has from
    /// the start may be one the other computer took off, a label this computer took off may still be on the cloud copy,
    /// or a label can't be matched safely.
    /// </summary>
    private static async Task<IReadOnlyList<(string Id, string Name)>?> LabelsToAddToCloudCopyAsync(SqliteConnection connection, string instanceId,
        IReadOnlyList<(string Operation, JsonNode? Payload)> parked, TaskItem local, JsonObject cloud, string cloudId, CancellationToken cancellationToken)
    {
        var cloudLabels = (cloud["labels"] as JsonArray ?? [])
            .Select(label => (Id: JoinText(label?["id"]), Name: JoinText(label?["name"])?.Trim()))
            .Where(label => label.Id is not null).ToArray();
        var cloudIds = cloudLabels.Select(label => label.Id!).ToHashSet(StringComparer.Ordinal);
        var onCloudCopyHere = connection.CreateCommand();
        onCloudCopyHere.CommandText = "SELECT label_id FROM task_labels WHERE task_id=@id";
        onCloudCopyHere.Parameters.AddWithValue("@id", cloudId);
        await using (var reader = await onCloudCopyHere.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) cloudIds.Add(reader.GetString(0));
        bool OnCloudCopy(LabelItem label) => cloudIds.Contains(label.Id) ||
            cloudLabels.Any(known => known.Name is not null && string.Equals(known.Name, label.Name.Trim(), StringComparison.OrdinalIgnoreCase));

        // A label taken off here, still on the cloud copy (by ID or name) and not back on the copy here.
        foreach (var removed in parked.Where(operation => operation.Operation == "task.removeLabel")
            .Select(operation => JoinText(operation.Payload?["labelId"])).OfType<string>().Distinct(StringComparer.Ordinal))
        {
            if (local.Labels.Any(label => label.Id == removed)) continue;
            var nameCommand = connection.CreateCommand();
            nameCommand.CommandText = "SELECT name FROM labels WHERE id=@id";
            nameCommand.Parameters.AddWithValue("@id", removed);
            var removedName = (await nameCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string)?.Trim();
            if (cloudIds.Contains(removed) || removedName is null ||
                cloudLabels.Any(known => string.Equals(known.Name, removedName, StringComparison.OrdinalIgnoreCase)))
                return null;
        }
        var addedHere = parked.Where(operation => operation.Operation == "task.addLabel")
            .Select(operation => JoinText(operation.Payload?["label"]?["id"])).Where(id => id is not null).ToHashSet(StringComparer.Ordinal);
        var add = new List<(string Id, string Name)>();
        foreach (var label in local.Labels.Where(label => !OnCloudCopy(label)))
        {
            if (!addedHere.Contains(label.Id) || label.SpaceId is { } scope && scope != local.SpaceId) return null;
            var (id, name) = await CloudKnowsLabelAsync(connection, instanceId, label.Id, cancellationToken).ConfigureAwait(false)
                ? (label.Id, label.Name)
                : await FindCloudLabelAsync(connection, instanceId, label.Id, label.Name, local.SpaceId, cancellationToken).ConfigureAwait(false)
                    is { } known ? (known.Id, known.Name) : (label.Id, label.Name);
            // The label must be one this computer has, in this Space, or adding it here could clash with another label.
            var exists = connection.CreateCommand();
            exists.CommandText = "SELECT EXISTS(SELECT 1 FROM labels WHERE id=@id AND (space_id IS NULL OR space_id=@s))";
            exists.Parameters.AddWithValue("@id", id);
            exists.Parameters.AddWithValue("@s", (object?)local.SpaceId ?? DBNull.Value);
            if (Convert.ToInt64(await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) == 0 || cloudIds.Contains(id)) return null;
            if (!add.Any(item => item.Id == id)) add.Add((id, name));
        }
        return add;
    }

    /// <summary>The changes parked behind the new task, in order.</summary>
    private static async Task<IReadOnlyList<(string Operation, JsonNode? Payload)>> ReadParkedOperationsAsync(SqliteConnection connection, string instanceId,
        string taskId, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = "SELECT canonical_json FROM personal_cloud_task_conflicts WHERE instance_id=@i AND entity_id=@e ORDER BY device_sequence,rowid";
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@e", taskId);
        var result = new List<(string, JsonNode?)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var mutation = JsonNode.Parse(reader.GetString(0))!;
            result.Add((mutation["operation"]!.GetValue<string>(), mutation["payload"]?.DeepClone()));
        }
        return result;
    }
}
