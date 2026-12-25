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

        string targetSpace = spaceId;
        if (!await CloudRecordUsableAsync(connection, refused.InstanceId, "spaces", spaceId, null, cancellationToken).ConfigureAwait(false))
        {
            if (await OpenCloudSpaceAsync(connection, refused.InstanceId, spaceId, cancellationToken).ConfigureAwait(false) is not { } open) return false;
            targetSpace = open;
        }
        else if (projectId is null ||
            await CloudRecordUsableAsync(connection, refused.InstanceId, "projects", projectId, spaceId, cancellationToken).ConfigureAwait(false))
            return false;

        // The new task: in the Space it can go to, without the removed project, and without labels of the old Space.
        task["spaceId"] = targetSpace;
        task["projectId"] = null;
        if (targetSpace != spaceId && task["labels"] is JsonArray labels)
            foreach (var label in labels.ToArray())
                if (await LabelSpaceAsync(connection, Text(label?["id"]) ?? "", cancellationToken).ConfigureAwait(false) is { } scope && scope != targetSpace)
                    labels.Remove(label);
        await ReplaceQueuedMutationAsync(connection, refused.MutationId, envelope, cancellationToken).ConfigureAwait(false);

        // Later edits that would put it back in the removed project.
        var later = connection.CreateCommand();
        later.CommandText = """
            SELECT mutation_id,canonical_json FROM personal_cloud_outbox
            WHERE instance_id=@i AND device_id=@d AND entity_id=@e AND acknowledged_at IS NULL AND mutation_id<>@m
              AND operation IN('task.patch','task.setProject')
            """;
        later.Parameters.AddWithValue("@i", refused.InstanceId);
        later.Parameters.AddWithValue("@d", refused.DeviceId);
        later.Parameters.AddWithValue("@e", refused.EntityId);
        later.Parameters.AddWithValue("@m", refused.MutationId);
        var rows = new List<(string Id, JsonObject Json)>();
        await using (var reader = await later.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                rows.Add((reader.GetString(0), JsonNode.Parse(reader.GetString(1))!.AsObject()));
        foreach (var (id, json) in rows)
        {
            var fields = (string?)json["operation"] == "task.patch" ? json["payload"]?["fields"] as JsonObject : null;
            var project = (string?)json["operation"] == "task.setProject" ? Text(json["payload"]?["project"]?["id"]) : Text(fields?["projectId"]);
            if (project is null || project != projectId && targetSpace == spaceId) continue;
            if (fields is not null) fields["projectId"] = null;
            else json["payload"]!["project"] = null;
            await ReplaceQueuedMutationAsync(connection, id, json, cancellationToken).ConfigureAwait(false);
        }

        await WorkspaceExecuteAsync(connection, "UPDATE tasks SET space_id=@s, project_id=NULL, revision=revision+1 WHERE id=@id", cancellationToken,
            ("@s", targetSpace), ("@id", refused.EntityId)).ConfigureAwait(false);
        if (targetSpace != spaceId)
            await RemoveOutOfScopeTaskLabelsAsync(connection, refused.EntityId, targetSpace, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;

        static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    }

    /// <summary>Whether Personal Cloud has this Space or project, not removed and not archived (a project in the given Space).</summary>
    private static async Task<bool> CloudRecordUsableAsync(SqliteConnection connection, string instanceId, string kind, string id, string? spaceId,
        CancellationToken cancellationToken)
    {
        if (await ReadWorkspaceRecordAsync(connection, instanceId, kind, id, cancellationToken).ConfigureAwait(false) is not { } record ||
            record.GetProperty("deletedAt").ValueKind != JsonValueKind.Null)
            return false;
        return kind == "spaces"
            ? !(record.TryGetProperty("isArchived", out var archived) && archived.ValueKind == JsonValueKind.True)
            : record.GetProperty("status").GetString() != "archived" && record.GetProperty("spaceId").GetString() == spaceId;
    }

    /// <summary>The default Space when Personal Cloud still has it open, otherwise its first open Space.</summary>
    private static async Task<string?> OpenCloudSpaceAsync(SqliteConnection connection, string instanceId, string removedSpaceId, CancellationToken cancellationToken)
    {
        if (removedSpaceId != SpaceIds.Default &&
            await CloudRecordUsableAsync(connection, instanceId, "spaces", SpaceIds.Default, null, cancellationToken).ConfigureAwait(false))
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
