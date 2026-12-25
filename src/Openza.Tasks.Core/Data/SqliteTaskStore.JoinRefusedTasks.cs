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
    private sealed record RefusedCopyJoin(string CloudTaskId, long CloudVersion, Dictionary<string, JsonNode?> Fill,
        Dictionary<string, (JsonNode? Here, JsonNode? There)> Differing, string Token);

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
            // Single-task edits are folded into Fields and not listed; any other change parked behind the new task
            // (completing it, a label, a move, an edit of several tasks at once) leaves the conflict for the person.
            conflict.Operations is not ["task.createRich"])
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
        var cloud = JsonNode.Parse(matches[0])!.AsObject();
        var cloudId = JoinText(cloud["id"])!;
        if (await TaskHasUploadsAsync(connection, instanceId, cloudId, cancellationToken).ConfigureAwait(false)) return null;

        // The copy here as it is now. A refresh from the connected app changes it without queuing anything.
        var local = (await SqliteTaskReadQueries.ReadTasksAsync(connection, cancellationToken, conflict.Id).ConfigureAwait(false)).FirstOrDefault();
        var cloudLocal = (await SqliteTaskReadQueries.ReadTasksAsync(connection, cancellationToken, cloudId).ConfigureAwait(false)).FirstOrDefault();
        if (local is null || cloudLocal is null || local.ParentId is not null || local.IsCompleted ||
            local.SpaceId != JoinText(cloud["spaceId"]) || JoinText(cloud["completionState"]) != "open" ||
            local.ReminderAt is not null && cloudLocal.ReminderAt is not null && local.ReminderAt != cloudLocal.ReminderAt ||
            !await LabelsAlreadyOnCloudCopyAsync(connection, conflict.Id, cloud, cancellationToken).ConfigureAwait(false))
            return null;
        var mine = TaskRecordFields(local);
        // A copy the owner made only because this computer asked holds nothing of the person's own beyond the connected
        // app's details, so whatever the copy here has that it lacks was set here.
        var askedFor = await AddedAtOurRequestAsync(connection, instanceId, cloudId, cancellationToken).ConfigureAwait(false);

        var fill = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        var differing = new Dictionary<string, (JsonNode? Here, JsonNode? There)>(StringComparer.Ordinal);
        foreach (var group in JoinedTaskFieldGroups)
        {
            var changed = group.Where(name => !SameValue(name, mine[name], cloud[name])).ToArray();
            if (changed.Length == 0) continue;
            // The cloud copy gains a detail only when it has nothing there and this computer set or changed it after
            // adding. A value the copy here still holds from the connected app may be one the other computer cleared.
            var takeHere = group.All(name => IsUnset(name, cloud[name])) &&
                changed.All(name => askedFor || conflict.Fields.ContainsKey(name) ||
                    JoinSourceFields.TryGetValue(name, out var sourceName) && !SameValue(name, mine[name], source[sourceName]));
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
            cloud = matches[0], mine = mine.ToJsonString(), reminder = cloudLocal.ReminderAt?.ToUnixTimeMilliseconds(),
        }));
        return new(cloudId, cloud["entityVersion"]!.GetValue<long>(), fill, differing, token);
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

        if (fill.Count == 0) return;
        var cloud = await ReadWorkspaceRecordAsync(connection, instanceId, "tasks", cloudId, cancellationToken).ConfigureAwait(false);
        var record = JsonNode.Parse(cloud!.Value.GetRawText())!.AsObject();
        foreach (var (name, value) in fill) record[name] = value?.DeepClone();
        using (var payload = JsonDocument.Parse(PersonalCloudK0Codec.Serialize(new { spaces = Array.Empty<object>(), projects = Array.Empty<object>(), tasks = new[] { record } })))
            await ApplyWorkspacePayloadAsync(connection, instanceId, payload.RootElement, cancellationToken, applyStoredTask: true).ConfigureAwait(false);
        // Put back what the cloud has, so the edit below is what changes it; the task here already shows the result.
        await WorkspaceExecuteAsync(connection, "UPDATE personal_cloud_workspace_records SET canonical_json=@j WHERE instance_id=@i AND kind='tasks' AND entity_id=@e",
            cancellationToken, ("@j", cloud.Value.GetRawText()), ("@i", instanceId), ("@e", cloudId)).ConfigureAwait(false);
        await AppendWorkspaceMutationAsync(connection, instanceId, conflict.DeviceId, "task.patch", cloudId, join.CloudVersion,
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

    /// <summary>Every label of the copy here, by name, is already on the cloud copy.</summary>
    private static async Task<bool> LabelsAlreadyOnCloudCopyAsync(SqliteConnection connection, string taskId, JsonObject cloud, CancellationToken cancellationToken)
    {
        var cloudNames = (cloud["labels"] as JsonArray ?? []).Select(label => JoinText(label?["name"])?.Trim())
            .Where(name => name is not null).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT l.name FROM task_labels tl JOIN labels l ON l.id=tl.label_id WHERE tl.task_id=@id";
        command.Parameters.AddWithValue("@id", taskId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            if (!cloudNames.Contains(reader.GetString(0).Trim())) return false;
        return true;
    }
}
