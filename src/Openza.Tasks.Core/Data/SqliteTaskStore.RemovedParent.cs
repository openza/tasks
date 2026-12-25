using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Core.Data;

/// <summary>
/// A task added here can be refused because, meanwhile, another computer removed or archived its project or Space.
/// Left first in the queue, it would hold back every upload behind it on each sync. Like a subtask whose parent was
/// removed elsewhere, the task survives with nothing it holds lost: it leaves the removed project, or moves out of the
/// removed Space into the default Space (another open Space when that one is gone too), and is sent again.
/// </summary>
public sealed partial class SqliteTaskStore
{
    /// <summary>
    /// Rewrites a refused new task, and later queued changes to it, to leave a project or Space the cloud no longer has.
    /// Returns false, changing nothing, when the cloud still has both, or when there is no open Space to move to.
    /// </summary>
    private async Task<bool> RehomeNewTaskFromRemovedParentAsync(PersonalCloudK1OutboxEntry refused, CancellationToken cancellationToken)
    {
        if (refused.Operation != "task.createRich") return false;
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await WorkspaceEnabledAsync(connection, refused.InstanceId, cancellationToken).ConfigureAwait(false)) return false;
        var envelope = JsonNode.Parse(refused.CanonicalJson)!.AsObject();
        if (envelope["payload"]?["task"] is not JsonObject task) return false;
        var spaceId = Text(task["spaceId"]); var projectId = Text(task["projectId"]);
        if (spaceId is null) return false;

        // Only a Space or project the cloud has removed or archived counts. One it has never had may still be on its way.
        string targetSpace = spaceId; string? targetProject = projectId;
        if (await CloudRecordRemovedAsync(connection, refused.InstanceId, "spaces", spaceId, cancellationToken).ConfigureAwait(false))
        {
            if (await OpenCloudSpaceAsync(connection, refused.InstanceId, spaceId, cancellationToken).ConfigureAwait(false) is not { } open) return false;
            (targetSpace, targetProject) = (open, null);
        }
        else if (projectId is not null &&
            await CloudRecordRemovedAsync(connection, refused.InstanceId, "projects", projectId, cancellationToken).ConfigureAwait(false))
            targetProject = null;
        else if (projectId is not null && await ReadWorkspaceRecordAsync(connection, refused.InstanceId, "projects", projectId, cancellationToken).ConfigureAwait(false) is { } moved &&
            moved.GetProperty("spaceId").GetString() is { } projectSpace && projectSpace != spaceId &&
            !await CloudRecordRemovedAsync(connection, refused.InstanceId, "spaces", projectSpace, cancellationToken).ConfigureAwait(false) &&
            await ReadWorkspaceRecordAsync(connection, refused.InstanceId, "spaces", projectSpace, cancellationToken).ConfigureAwait(false) is not null)
            targetSpace = projectSpace; // The project moved to another Space elsewhere: the task follows it.
        else return false;

        var later = connection.CreateCommand();
        later.CommandText = """
            SELECT mutation_id,canonical_json FROM personal_cloud_outbox
            WHERE instance_id=@i AND device_id=@d AND entity_id=@e AND acknowledged_at IS NULL AND mutation_id<>@m
            ORDER BY device_sequence
            """;
        later.Parameters.AddWithValue("@i", refused.InstanceId);
        later.Parameters.AddWithValue("@d", refused.DeviceId);
        later.Parameters.AddWithValue("@e", refused.EntityId);
        later.Parameters.AddWithValue("@m", refused.MutationId);
        var rows = new List<(string Id, JsonObject Json)>();
        await using (var reader = await later.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                rows.Add((reader.GetString(0), JsonNode.Parse(reader.GetString(1))!.AsObject()));
        // A later change tied to the old Space (a label, a parent, another move) can't follow the task to a new Space.
        if (targetSpace != spaceId && rows.Any(row => (string?)row.Json["operation"] is not ("task.patch" or "task.setProject" or "task.complete" or "task.reopen") ||
                row.Json["payload"]?["fields"] is JsonObject f && (f.ContainsKey("labelIds") || f.ContainsKey("parentId") ||
                    f.ContainsKey("projectId") && Text(f["projectId"]) is { } fieldProject && fieldProject != projectId) ||
                (string?)row.Json["operation"] == "task.setProject" && Text(row.Json["payload"]?["project"]?["id"]) is { } setProject && setProject != projectId ||
                row.Json["payload"]?["parentId"] is not null))
            return false;

        // The new task: in the Space it can go to, without the removed project, and without labels of the old Space.
        var droppedLabels = new List<string>();
        task["spaceId"] = targetSpace;
        task["projectId"] = targetProject;
        if (targetSpace != spaceId && task["labels"] is JsonArray labels)
            foreach (var label in labels.ToArray())
                if (await LabelSpaceAsync(connection, Text(label?["id"]) ?? "", cancellationToken).ConfigureAwait(false) is { } scope && scope != targetSpace)
                {
                    droppedLabels.Add(Text(label?["name"]) ?? "");
                    labels.Remove(label);
                }
        await ReplaceQueuedMutationAsync(connection, refused.MutationId, envelope, cancellationToken).ConfigureAwait(false);

        // Later edits that would put it back in the removed project.
        foreach (var (id, json) in rows)
        {
            var fields = (string?)json["operation"] == "task.patch" ? json["payload"]?["fields"] as JsonObject : null;
            var project = (string?)json["operation"] == "task.setProject" ? Text(json["payload"]?["project"]?["id"]) : Text(fields?["projectId"]);
            if (project is null || project != projectId || targetProject == projectId) continue;
            if (fields is not null) fields["projectId"] = null;
            else json["payload"]!["project"] = null;
            await ReplaceQueuedMutationAsync(connection, id, json, cancellationToken).ConfigureAwait(false);
        }

        // The task here, unless a later edit here already moved it on.
        await WorkspaceExecuteAsync(connection, """
            UPDATE tasks SET space_id=CASE WHEN space_id=@old THEN @s ELSE space_id END,
                project_id=CASE WHEN project_id=@oldProject THEN @p ELSE project_id END, revision=revision+1
            WHERE id=@id
            """, cancellationToken, ("@s", targetSpace), ("@old", spaceId), ("@oldProject", (object?)projectId ?? DBNull.Value),
            ("@p", (object?)targetProject ?? DBNull.Value), ("@id", refused.EntityId)).ConfigureAwait(false);
        if (targetSpace != spaceId)
            await RemoveOutOfScopeTaskLabelsAsync(connection, refused.EntityId, targetSpace, cancellationToken).ConfigureAwait(false);
        var title = Text(task["title"]) ?? "A task";
        var where = targetSpace == spaceId ? "" : $" It is now in {await SpaceNameAsync(connection, targetSpace, cancellationToken).ConfigureAwait(false)}.";
        var why = targetSpace != spaceId && targetProject == projectId
            ? $"Its project was moved to {await SpaceNameAsync(connection, targetSpace, cancellationToken).ConfigureAwait(false)} on another computer, so “{title}” moved with it."
            : targetSpace != spaceId
            ? $"The Space of “{title}” was removed on another computer before this task was sent.{where}"
            : $"The project of “{title}” was removed on another computer before this task was sent, so it now has no project.";
        if (droppedLabels.Count > 0) why += $" Labels of the old Space were taken off: {string.Join(", ", droppedLabels.Select(name => $"“{name}”"))}.";
        await AddSyncNoticeAsync(connection, "task-parent-removed", refused.EntityId, why, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;

        static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    }

    /// <summary>Whether Personal Cloud has removed or archived this Space or project. One it has no record of is not removed.</summary>
    private static async Task<bool> CloudRecordRemovedAsync(SqliteConnection connection, string instanceId, string kind, string id, CancellationToken cancellationToken)
    {
        if (await ReadWorkspaceRecordAsync(connection, instanceId, kind, id, cancellationToken).ConfigureAwait(false) is not { } record) return false;
        if (record.GetProperty("deletedAt").ValueKind != JsonValueKind.Null) return true;
        return kind == "spaces"
            ? record.TryGetProperty("isArchived", out var archived) && archived.ValueKind == JsonValueKind.True
            : record.TryGetProperty("status", out var status) && status.GetString() == "archived";
    }

    /// <summary>The default Space when Personal Cloud still has it open, otherwise its first open Space.</summary>
    private static async Task<string?> OpenCloudSpaceAsync(SqliteConnection connection, string instanceId, string removedSpaceId, CancellationToken cancellationToken)
    {
        if (removedSpaceId != SpaceIds.Default &&
            await ReadWorkspaceRecordAsync(connection, instanceId, "spaces", SpaceIds.Default, cancellationToken).ConfigureAwait(false) is not null &&
            !await CloudRecordRemovedAsync(connection, instanceId, "spaces", SpaceIds.Default, cancellationToken).ConfigureAwait(false))
            return SpaceIds.Default;
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT entity_id FROM personal_cloud_workspace_records
            WHERE instance_id=@i AND kind='spaces' AND entity_id<>@removed AND json_extract(canonical_json,'$.deletedAt') IS NULL
              AND COALESCE(json_extract(canonical_json,'$.isArchived'),0)=0
            ORDER BY json_extract(canonical_json,'$.sortOrder'),entity_id LIMIT 1
            """;
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@removed", removedSpaceId);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }

    /// <summary>Puts a rewritten change in place of a queued one, under a new ID, at the same place in the queue.</summary>
    private static async Task ReplaceQueuedMutationAsync(SqliteConnection connection, string mutationId, JsonObject envelope, CancellationToken cancellationToken)
    {
        var id = $"mutation_{Guid.NewGuid():N}";
        envelope["mutationId"] = id;
        var json = PersonalCloudK0Codec.Canonicalize(envelope.ToJsonString());
        await WorkspaceExecuteAsync(connection, """
            UPDATE personal_cloud_outbox SET mutation_id=@n, canonical_json=@j, canonical_hash=@h WHERE mutation_id=@m;
            UPDATE personal_cloud_workspace_indirect_versions SET mutation_id=@n WHERE mutation_id=@m;
            UPDATE personal_cloud_provider_attempts SET result_mutation_id=@n WHERE result_mutation_id=@m;
            """, cancellationToken, ("@n", id), ("@j", json), ("@h", PersonalCloudK0Codec.ComputeCanonicalHash(json)), ("@m", mutationId)).ConfigureAwait(false);
    }
}
