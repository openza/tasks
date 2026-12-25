using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Core.Data;

/// <summary>A task the cloud offers this computer to take over, because the computer that kept it in step with its app was removed.</summary>
public sealed record PersonalCloudTakeoverCandidate(string TaskId, string IntegrationKind, string ExternalIdHash);

/// <summary>
/// Issue 251, step 4. A computer signed in to Todoist or Microsoft To Do takes over the tasks that a removed
/// computer added from there, so they are kept up to date again. Only tasks whose item this computer
/// sees in its own connected app are asked for, and a task is linked here only after the cloud names
/// this computer as its owner.
/// </summary>
public sealed partial class SqliteTaskStore
{
    internal const string TakeoverObservation = "takeover";

    /// <summary>Queues one takeover request for each candidate that still matches a task here. Returns how many were queued.</summary>
    public async Task<int> QueuePersonalCloudSourceTakeoversAsync(string instanceId, string deviceId,
        IReadOnlyList<PersonalCloudTakeoverCandidate> candidates, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        // A request that was answered, or set aside by an older cloud, is asked again only if the cloud still offers it.
        await WorkspaceExecuteAsync(connection, """
            DELETE FROM personal_cloud_provider_observed_reopens WHERE instance_id=@i AND observation=@o
              AND NOT EXISTS(SELECT 1 FROM personal_cloud_outbox q WHERE q.instance_id=personal_cloud_provider_observed_reopens.instance_id
                AND q.mutation_id=personal_cloud_provider_observed_reopens.observation_id AND q.acknowledged_at IS NULL)
            """, cancellationToken, ("@i", instanceId), ("@o", TakeoverObservation)).ConfigureAwait(false);
        var queued = 0;
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var matches = connection.CreateCommand();
            matches.CommandText = $"""
                SELECT EXISTS(SELECT 1 FROM personal_cloud_provider_sources s JOIN tasks t ON t.id=s.task_id
                  WHERE s.instance_id=@i AND s.task_id=@t AND json_extract(s.source_json,'$.integrationKind')=@k
                    AND json_extract(s.source_json,'$.externalIdHash')=@h AND {LivePersonalCloudSourceCondition})
                AND NOT EXISTS(SELECT 1 FROM personal_cloud_provider_observed_reopens q WHERE q.instance_id=@i AND q.task_id=@t AND q.observation=@o)
                """;
            matches.Parameters.AddWithValue("@i", instanceId); matches.Parameters.AddWithValue("@t", candidate.TaskId);
            matches.Parameters.AddWithValue("@k", candidate.IntegrationKind); matches.Parameters.AddWithValue("@h", candidate.ExternalIdHash);
            matches.Parameters.AddWithValue("@o", TakeoverObservation);
            if (Convert.ToInt64(await matches.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) == 0) continue;
            var id = $"takeover_{Guid.NewGuid():N}";
            await WorkspaceExecuteAsync(connection, """
                INSERT INTO personal_cloud_provider_observed_reopens(instance_id,task_id,observation_id,observed_at,blocked_artifact_version,observation)
                VALUES(@i,@t,@m,@a,NULL,@o)
                """, cancellationToken, ("@i", instanceId), ("@t", candidate.TaskId), ("@m", id),
                ("@a", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ("@o", TakeoverObservation)).ConfigureAwait(false);
            await AppendProviderObservationAsync(connection, instanceId, deviceId, id, candidate.TaskId,
                PersonalCloudK0Protocol.SourceTakeoverOperation, (sequence, version, now) =>
                    PersonalCloudProviderObservationCodec.CreateTakeover(instanceId, deviceId, id, sequence, candidate.TaskId, version,
                        candidate.IntegrationKind, candidate.ExternalIdHash, now), cancellationToken).ConfigureAwait(false);
            if (await ScalarExistsAsync(connection, "SELECT 1 FROM personal_cloud_outbox WHERE mutation_id=@m", cancellationToken, ("@m", id)).ConfigureAwait(false))
                queued++;
            else // The cloud does not have this task yet, so there is nothing to take over.
                await WorkspaceExecuteAsync(connection, "DELETE FROM personal_cloud_provider_observed_reopens WHERE instance_id=@i AND observation_id=@m",
                    cancellationToken, ("@i", instanceId), ("@m", id)).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return queued;
    }

    /// <summary>
    /// Links tasks that the cloud now names this computer as the owner of to their item in Connected, so a refresh keeps
    /// them up to date and the item is not offered again. A task is linked only to exactly one matching item.
    /// Returns how many were linked.
    /// </summary>
    public async Task<int> LinkPersonalCloudTakenOverSourcesAsync(string instanceId, string deviceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var owned = connection.CreateCommand();
        owned.CommandText = $"""
            SELECT s.task_id,json_extract(s.source_json,'$.integrationKind'),json_extract(s.source_json,'$.externalIdHash')
            FROM personal_cloud_provider_sources s JOIN tasks t ON t.id=s.task_id
            JOIN personal_cloud_workspace_records w ON w.instance_id=s.instance_id AND w.kind='tasks' AND w.entity_id=s.task_id
            WHERE s.instance_id=@i AND json_extract(w.canonical_json,'$.sourceOwnerDeviceId')=@d AND t.source_external_id IS NULL
              AND {LivePersonalCloudSourceCondition}
              AND NOT EXISTS(SELECT 1 FROM provider_source_items p WHERE p.adopted_task_id=t.id AND p.adoption_state=@adopted)
            """;
        owned.Parameters.AddWithValue("@i", instanceId); owned.Parameters.AddWithValue("@d", deviceId);
        owned.Parameters.AddWithValue("@adopted", ProviderSourceAdoptionStates.Adopted);
        var tasks = new List<(string TaskId, string Kind, string Hash)>();
        await using (var reader = await owned.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                if (!reader.IsDBNull(1) && !reader.IsDBNull(2)) tasks.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        if (tasks.Count == 0) return 0;

        var items = connection.CreateCommand();
        items.CommandText = "SELECT id,integration_id,external_id,provider_connection_id,provider_task_id,source_url FROM provider_source_items WHERE adoption_state IN (@not_adopted,@ignored)";
        items.Parameters.AddWithValue("@not_adopted", ProviderSourceAdoptionStates.NotAdopted);
        items.Parameters.AddWithValue("@ignored", ProviderSourceAdoptionStates.Ignored);
        var byKey = new Dictionary<string, List<(string Id, string Integration, string External, string Connection, string? ProviderTaskId, string? Url)>>(StringComparer.Ordinal);
        await using (var reader = await items.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var key = CloudSourceKey(reader.GetString(1), reader.GetString(2));
                if (!byKey.TryGetValue(key, out var list)) byKey[key] = list = [];
                list.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5)));
            }
        var linked = 0;
        var now = ToDbDate(DateTimeOffset.UtcNow);
        foreach (var task in tasks)
        {
            if (!byKey.TryGetValue($"{task.Kind}\n{task.Hash}", out var matches) || matches.Count != 1) continue;
            var item = matches[0];
            // Only the link to the app's item is stored. The task's own fields stay as the cloud has them, and nothing is uploaded.
            await WorkspaceExecuteAsync(connection, """
                UPDATE tasks SET source_integration_id=@k,source_connection_id=@c,source_external_id=@x,source_provider_task_id=@p,
                  source_url=COALESCE(source_url,@u) WHERE id=@t AND source_external_id IS NULL
                """, cancellationToken, ("@k", item.Integration), ("@c", item.Connection), ("@x", item.External),
                ("@p", (object?)item.ProviderTaskId ?? DBNull.Value), ("@u", (object?)item.Url ?? DBNull.Value), ("@t", task.TaskId)).ConfigureAwait(false);
            await WorkspaceExecuteAsync(connection, "UPDATE provider_source_items SET adoption_state=@adopted,adopted_task_id=@t,updated_at=@n WHERE id=@id",
                cancellationToken, ("@adopted", ProviderSourceAdoptionStates.Adopted), ("@t", task.TaskId), ("@n", now), ("@id", item.Id)).ConfigureAwait(false);
            linked++;
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return linked;
    }
}
