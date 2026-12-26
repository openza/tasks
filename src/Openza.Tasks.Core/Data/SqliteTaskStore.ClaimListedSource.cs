using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Core.Data;

/// <summary>
/// A newer Personal Cloud lets adding a Todoist or Microsoft To Do item take it over from a computer that only
/// listed it. A task that an older cloud refused for that reason is still parked here with every change made to it
/// since, so those changes are sent again, in order, without asking.
/// </summary>
public sealed partial class SqliteTaskStore
{
    /// <summary>Local-only record, one per task sent again, so a second refusal is left to the person.</summary>
    private const string ClaimResendRecordKind = "claimResend";

    private static async Task<bool> ResendTaskForListedSourceAsync(SqliteConnection connection, string instanceId, ConflictState conflict,
        CancellationToken cancellationToken)
    {
        if (conflict.RejectionCode != "source_identity_conflict" || conflict.Cloud is not null || conflict.Dependents.Count > 0 ||
            conflict.TaskIds.Count != 1 || conflict.IsProjectEdit || conflict.IsProjectMove || conflict.CreatedSource is not { } source ||
            conflict.Operations is not ["task.createRich", ..] ||
            await IsDeletedHereAsync(connection, conflict.Id, cancellationToken).ConfigureAwait(false) ||
            await HasConflictUploadsAsync(connection, instanceId, conflict.TaskIds, cancellationToken).ConfigureAwait(false))
            return false;
        var kind = JoinText(source["integrationKind"]); var hash = JoinText(source["externalIdHash"]);
        if (kind is null || hash is null) return false;

        // Only when another computer merely lists the item. If it added the item, or is adding it, the copies join instead.
        var listed = await ScalarTextAsync(connection, """
            SELECT c.entity_id FROM personal_cloud_workspace_records c
            WHERE c.instance_id=@i AND c.kind='catalog' AND json_extract(c.canonical_json,'$.bridgeDeviceId')<>@d
              AND json_extract(c.canonical_json,'$.source.integrationKind')=@kind AND json_extract(c.canonical_json,'$.source.externalIdHash')=@hash
              AND json_extract(c.canonical_json,'$.adoptedTaskId') IS NULL
              AND NOT EXISTS(SELECT 1 FROM personal_cloud_workspace_records r
                WHERE r.instance_id=@i AND r.kind='intents' AND json_extract(r.canonical_json,'$.catalogId')=c.entity_id
                  AND json_extract(r.canonical_json,'$.state') IN ('started','uncertain'))
              AND NOT EXISTS(SELECT 1 FROM personal_cloud_workspace_records t
                WHERE t.instance_id=@i AND t.kind='tasks' AND json_extract(t.canonical_json,'$.deletedAt') IS NULL
                  AND json_extract(t.canonical_json,'$.source.integrationKind')=@kind AND json_extract(t.canonical_json,'$.source.externalIdHash')=@hash)
              AND NOT EXISTS(SELECT 1 FROM personal_cloud_workspace_records s WHERE s.instance_id=@i AND s.kind=@k AND s.entity_id=@id)
            LIMIT 1
            """, cancellationToken, ("@i", instanceId), ("@d", conflict.DeviceId), ("@kind", kind), ("@hash", hash),
            ("@k", ClaimResendRecordKind), ("@id", conflict.Id)).ConfigureAwait(false);
        if (listed is null) return false;

        var parked = new List<string>();
        var read = connection.CreateCommand();
        read.CommandText = "SELECT canonical_json FROM personal_cloud_task_conflicts WHERE instance_id=@i AND entity_id=@id ORDER BY device_sequence";
        read.Parameters.AddWithValue("@i", instanceId); read.Parameters.AddWithValue("@id", conflict.Id);
        await using (var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) parked.Add(reader.GetString(0));
        // Cleared first: a change queued while the card is open would be parked again.
        await WorkspaceExecuteAsync(connection, "DELETE FROM personal_cloud_task_conflicts WHERE instance_id=@i AND entity_id=@id",
            cancellationToken, ("@i", instanceId), ("@id", conflict.Id)).ConfigureAwait(false);
        foreach (var json in parked)
        {
            var mutation = JsonNode.Parse(json)!;
            var queued = await AppendWorkspaceMutationAsync(connection, instanceId, conflict.DeviceId, mutation["operation"]!.GetValue<string>(),
                conflict.Id, mutation["baseEntityVersion"]?.GetValue<long>(), mutation["payload"]!, cancellationToken).ConfigureAwait(false);
            var previous = mutation["mutationId"]!.GetValue<string>();
            await WorkspaceExecuteAsync(connection, "UPDATE personal_cloud_workspace_indirect_versions SET mutation_id=@n WHERE mutation_id=@m",
                cancellationToken, ("@n", queued.MutationId), ("@m", previous)).ConfigureAwait(false);
            await WorkspaceExecuteAsync(connection, "UPDATE personal_cloud_provider_attempts SET result_mutation_id=@n WHERE result_mutation_id=@m",
                cancellationToken, ("@n", queued.MutationId), ("@m", previous)).ConfigureAwait(false);
        }
        await WorkspaceExecuteAsync(connection, """
            INSERT INTO personal_cloud_workspace_records(instance_id,kind,entity_id,entity_version,canonical_json) VALUES(@i,@k,@id,0,'{}')
            """, cancellationToken, ("@i", instanceId), ("@k", ClaimResendRecordKind), ("@id", conflict.Id)).ConfigureAwait(false);
        return true;
    }
}
