using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Core.Sync;

namespace Openza.Tasks.Core.Data;

public sealed partial class SqliteTaskStore
{
    private static async Task RecordProviderStateConfirmationAsync(SqliteConnection connection, string? instanceId,
        string taskId, string confirmationId, long? requestedChangeSeq, DateTimeOffset confirmedAt,
        CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO provider_completion_confirmations(confirmation_id,instance_id,task_id,requested_change_seq,confirmed_at)
            VALUES(@m,@i,@t,@q,@a)
            ON CONFLICT(confirmation_id) DO UPDATE SET confirmed_at=MAX(confirmed_at,excluded.confirmed_at)
            """;
        command.Parameters.AddWithValue("@m", confirmationId);
        command.Parameters.AddWithValue("@i", ToDbValue(instanceId));
        command.Parameters.AddWithValue("@t", taskId);
        command.Parameters.AddWithValue("@q", requestedChangeSeq is { } sequence ? sequence : DBNull.Value);
        command.Parameters.AddWithValue("@a", confirmedAt.ToUnixTimeMilliseconds());
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    // The user discarded a completion that was never sent, so the app's open state is the true one.
    // The ID ties this to that one completion: completing the task again does not match it.
    internal async Task AcceptProviderStateForDiscardedCompletionAsync(FailedProviderWrite write, CancellationToken cancellationToken)
    {
        var task = await GetTaskAsync(write.TaskId, cancellationToken).ConfigureAwait(false);
        if (task is not { IsCompleted: true, CompletedAt: { } completedAt } ||
            (write.CompletedAt is { } intended && (completedAt - intended).Duration() > TimeSpan.FromSeconds(5))) return;
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await RecordProviderStateConfirmationAsync(connection, null, write.TaskId,
            $"discarded:{write.TaskId}:{completedAt.ToUnixTimeSeconds()}", null, DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<DateTimeOffset?> GetProviderStateConfirmedAtAsync(SqliteConnection connection, string taskId,
        CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT CAST(f.confirmed_at AS TEXT)
            FROM provider_completion_confirmations f
            WHERE f.confirmation_id='observed:'||@t
            UNION ALL
            SELECT CAST(f.confirmed_at AS TEXT)
            FROM provider_completion_confirmations f
            WHERE f.task_id=@t AND f.instance_id IS NULL AND f.confirmation_id<>'observed:'||@t
              AND (f.confirmation_id NOT GLOB 'discarded:*' OR EXISTS(SELECT 1 FROM tasks discarded WHERE discarded.id=f.task_id
                AND (discarded.completion_state<>'completed' OR f.confirmation_id='discarded:'||discarded.id||':'||CAST(
                  CASE WHEN discarded.completed_at>100000000000 THEN discarded.completed_at/1000 ELSE discarded.completed_at END AS INTEGER))))
              AND NOT EXISTS(SELECT 1 FROM personal_cloud_outbox latest
                WHERE latest.entity_id=f.task_id AND latest.operation IN ('task.complete','task.reopen')
                  AND latest.local_sequence=(SELECT MAX(o.local_sequence) FROM personal_cloud_outbox o
                    WHERE o.entity_id=f.task_id AND o.operation IN ('task.complete','task.reopen')))
            UNION ALL
            SELECT CAST(f.confirmed_at AS TEXT)
            FROM provider_completion_confirmations f
            JOIN personal_cloud_provider_commands c ON c.instance_id=f.instance_id AND c.task_id=f.task_id
            JOIN personal_cloud_outbox result ON result.mutation_id=f.confirmation_id
              AND result.instance_id=f.instance_id AND result.entity_id=f.task_id
              AND result.operation='externalCommand.confirm' AND result.acknowledged_at IS NOT NULL
              AND CAST(json_extract(result.canonical_json,'$.payload.requestedChangeSeq') AS INTEGER)=c.requested_seq
            WHERE f.task_id=@t AND c.command='complete' AND c.state='confirmed'
              AND f.requested_change_seq=c.requested_seq
              AND NOT EXISTS(SELECT 1 FROM personal_cloud_outbox intent
                WHERE intent.instance_id=c.instance_id AND intent.entity_id=c.task_id
                  AND intent.operation IN ('task.complete','task.reopen')
                  AND intent.local_sequence=(SELECT MAX(o.local_sequence) FROM personal_cloud_outbox o
                    WHERE o.instance_id=c.instance_id AND o.entity_id=c.task_id
                      AND o.operation IN ('task.complete','task.reopen'))
                  AND (intent.acknowledged_at IS NULL
                    OR (intent.server_change_seq IS NOT NULL AND intent.server_change_seq>c.requested_seq)
                    OR (intent.server_change_seq IS NULL AND intent.local_sequence>=result.local_sequence)))
            UNION ALL
            SELECT json_extract(result.canonical_json,'$.payload.resolvedAt')
            FROM personal_cloud_provider_commands c
            JOIN personal_cloud_outbox result ON result.instance_id=c.instance_id AND result.entity_id=c.task_id
              AND result.operation='externalCommand.confirm'
              AND result.acknowledged_at IS NOT NULL
              AND CAST(json_extract(result.canonical_json,'$.payload.requestedChangeSeq') AS INTEGER)=c.requested_seq
            WHERE c.task_id=@t AND c.command='complete' AND c.state='confirmed'
              AND NOT EXISTS(SELECT 1 FROM personal_cloud_outbox intent
                WHERE intent.instance_id=c.instance_id AND intent.entity_id=c.task_id
                  AND intent.operation IN ('task.complete','task.reopen')
                  AND intent.local_sequence=(SELECT MAX(o.local_sequence) FROM personal_cloud_outbox o
                    WHERE o.instance_id=c.instance_id AND o.entity_id=c.task_id
                      AND o.operation IN ('task.complete','task.reopen'))
                  AND (intent.acknowledged_at IS NULL
                    OR (intent.server_change_seq IS NOT NULL AND intent.server_change_seq>c.requested_seq)
                    OR (intent.server_change_seq IS NULL AND intent.local_sequence>=result.local_sequence)))
            """;
        command.Parameters.AddWithValue("@t", taskId);
        var confirmations = new List<DateTimeOffset>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (reader.IsDBNull(0)) continue;
            var value = reader.GetString(0);
            if (long.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var milliseconds))
                confirmations.Add(DateTimeOffset.FromUnixTimeMilliseconds(milliseconds));
            else if (DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
                         System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var parsed))
                confirmations.Add(parsed);
        }
        return confirmations.Count == 0 ? null : confirmations.Max();
    }

    private static async Task<bool> IsProviderCompletionIntentInFlightAsync(SqliteConnection connection, string taskId,
        CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS(SELECT 1 FROM pending_completions WHERE task_id=@t)
                OR EXISTS(SELECT 1 FROM failed_provider_writes WHERE task_id=@t
                    AND type='completion' AND retry_count>=@max_retry)
                OR EXISTS(SELECT 1 FROM personal_cloud_outbox o WHERE o.entity_id=@t
                    AND o.operation IN ('task.complete','task.reopen') AND o.acknowledged_at IS NULL
                    AND NOT (o.operation='task.complete' AND EXISTS(
                      SELECT 1 FROM personal_cloud_initial_sync seed
                      WHERE seed.instance_id=o.instance_id AND seed.device_id=o.device_id
                        AND (o.device_sequence<=seed.seed_end_sequence OR o.deferred_label_seed=1))))
                OR EXISTS(SELECT 1 FROM personal_cloud_provider_commands c
                    JOIN personal_cloud_provider_sources s ON s.instance_id=c.instance_id AND s.task_id=c.task_id
                    WHERE c.task_id=@t AND c.command='complete' AND c.state='pending_desktop'
                      AND NOT EXISTS(SELECT 1 FROM personal_cloud_provider_attempts a
                        WHERE a.instance_id=c.instance_id AND a.task_id=c.task_id
                          AND a.requested_seq=c.requested_seq AND a.state='cancelled')
                      AND NOT EXISTS(SELECT 1 FROM personal_cloud_outbox o
                        JOIN personal_cloud_initial_sync seed ON seed.instance_id=o.instance_id AND seed.device_id=o.device_id
                        WHERE o.instance_id=c.instance_id AND o.entity_id=c.task_id AND o.operation='task.complete'
                          AND (o.device_sequence<=seed.seed_end_sequence OR o.deferred_label_seed=1)
                          AND COALESCE(o.server_change_seq,(SELECT applied.change_seq FROM personal_cloud_applied_changes applied
                            WHERE applied.instance_id=o.instance_id AND applied.product='tasks'
                              AND applied.mutation_id=o.mutation_id AND applied.entity_id=o.entity_id))=c.requested_seq)
                OR EXISTS(
                    SELECT 1 FROM personal_cloud_provider_attempts a
                    JOIN personal_cloud_provider_commands c ON c.instance_id=a.instance_id AND c.task_id=a.task_id
                      AND c.requested_seq=a.requested_seq
                    WHERE a.task_id=@t AND c.command='complete' AND c.state='pending_desktop'
                      AND a.state IN ('claiming','reserved','starting','dispatching','uncertain','outcome'))
                OR EXISTS(SELECT 1 FROM personal_cloud_provider_commands c
                    JOIN personal_cloud_provider_sources s ON s.instance_id=c.instance_id AND s.task_id=c.task_id
                    WHERE c.task_id=@t AND c.command='reopen' AND c.state='pending_desktop'
                      AND NOT EXISTS(SELECT 1 FROM personal_cloud_provider_attempts a
                        WHERE a.instance_id=c.instance_id AND a.task_id=c.task_id
                          AND a.requested_seq=c.requested_seq AND a.state='cancelled'))
                OR EXISTS(
                    SELECT 1 FROM personal_cloud_provider_attempts a
                    JOIN personal_cloud_provider_commands c ON c.instance_id=a.instance_id AND c.task_id=a.task_id
                      AND c.requested_seq=a.requested_seq
                    WHERE a.task_id=@t AND c.command='reopen' AND c.state='pending_desktop'
                      AND a.state IN ('claiming','reserved','starting','dispatching','uncertain','outcome'))
                OR EXISTS(
                    SELECT 1 FROM personal_cloud_outbox o
                    JOIN personal_cloud_provider_sources s ON s.instance_id=o.instance_id AND s.task_id=o.entity_id
                    WHERE o.entity_id=@t AND o.operation IN ('task.complete','task.reopen') AND o.acknowledged_at IS NOT NULL
                      AND NOT (o.operation='task.complete' AND EXISTS(
                        SELECT 1 FROM personal_cloud_initial_sync seed
                        JOIN personal_cloud_provider_commands seeded ON seeded.instance_id=o.instance_id
                          AND seeded.task_id=o.entity_id AND seeded.command='complete'
                          AND seeded.requested_seq=COALESCE(o.server_change_seq,(SELECT applied.change_seq FROM personal_cloud_applied_changes applied
                            WHERE applied.instance_id=o.instance_id AND applied.product='tasks'
                              AND applied.mutation_id=o.mutation_id AND applied.entity_id=o.entity_id))
                        WHERE seed.instance_id=o.instance_id AND seed.device_id=o.device_id
                          AND (o.device_sequence<=seed.seed_end_sequence OR o.deferred_label_seed=1)))
                      AND o.local_sequence=(SELECT MAX(latest.local_sequence) FROM personal_cloud_outbox latest
                        WHERE latest.instance_id=o.instance_id AND latest.entity_id=o.entity_id
                          AND latest.operation IN ('task.complete','task.reopen') AND latest.acknowledged_at IS NOT NULL)
                      AND NOT EXISTS(SELECT 1 FROM personal_cloud_provider_commands c
                        WHERE c.instance_id=o.instance_id AND c.task_id=o.entity_id
                          AND c.state IN ('confirmed','rejected','cancelled')
                          AND (
                            (
                              ((o.operation='task.complete' AND c.command='complete')
                                OR (o.operation='task.reopen' AND c.command='reopen'))
                              AND (c.requested_seq=COALESCE(o.server_change_seq,(SELECT applied.change_seq FROM personal_cloud_applied_changes applied
                                    WHERE applied.instance_id=o.instance_id AND applied.product='tasks'
                                      AND applied.mutation_id=o.mutation_id AND applied.entity_id=o.entity_id))
                                OR (COALESCE(o.server_change_seq,(SELECT applied.change_seq FROM personal_cloud_applied_changes applied
                                      WHERE applied.instance_id=o.instance_id AND applied.product='tasks'
                                        AND applied.mutation_id=o.mutation_id AND applied.entity_id=o.entity_id)) IS NULL
                                  AND EXISTS(SELECT 1 FROM personal_cloud_outbox result
                                    WHERE result.instance_id=o.instance_id AND result.entity_id=o.entity_id
                                      AND result.operation IN ('externalCommand.confirm','externalCommand.reject','externalCommand.cancel')
                                      AND result.acknowledged_at IS NOT NULL
                                      AND CAST(json_extract(result.canonical_json,'$.payload.requestedChangeSeq') AS INTEGER)=c.requested_seq
                                      AND result.local_sequence>o.local_sequence))
                            )
                            OR c.requested_seq>COALESCE(o.server_change_seq,(SELECT applied.change_seq FROM personal_cloud_applied_changes applied
                                  WHERE applied.instance_id=o.instance_id AND applied.product='tasks'
                                    AND applied.mutation_id=o.mutation_id AND applied.entity_id=o.entity_id)
                            )
                          ))
                )))
            """;
        command.Parameters.AddWithValue("@t", taskId);
        command.Parameters.AddWithValue("@max_retry", TaskSyncEngine.MaxProviderWriteAttempts);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0;
    }

    private static class ProviderObservations
    {
        public const string Reopen = "reopen";
        public const string Completed = "completed";
        public const string Unlink = "unlink";
    }

    private static Task RecordObservedCompletionConfirmationAsync(SqliteConnection connection, string taskId,
        DateTimeOffset observedAt, CancellationToken cancellationToken) =>
        RecordProviderStateConfirmationAsync(connection, null, taskId, "observed:" + taskId, null, observedAt, cancellationToken);

    private static Task ForgetObservedCompletionConfirmationAsync(SqliteConnection connection, string taskId, CancellationToken cancellationToken) =>
        WorkspaceExecuteAsync(connection, "DELETE FROM provider_completion_confirmations WHERE confirmation_id='observed:'||@t",
            cancellationToken, ("@t", taskId));

    private static async Task QueueProviderObservationAsync(SqliteConnection connection, string taskId, string observation,
        DateTimeOffset observedAt, CancellationToken cancellationToken)
    {
        // The newest completion state seen in the app replaces an older one that was not sent yet.
        if (observation != ProviderObservations.Unlink)
            await DeleteUnsentCompletionObservationsAsync(connection, taskId, cancellationToken).ConfigureAwait(false);
        var read = connection.CreateCommand();
        read.CommandText = "SELECT instance_id FROM personal_cloud_provider_sources WHERE task_id=@t";
        read.Parameters.AddWithValue("@t", taskId);
        var instances = new List<string>();
        await using (var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) instances.Add(reader.GetString(0));
        foreach (var instanceId in instances)
        {
            var observationId = $"mutation_{Guid.NewGuid():N}";
            var insert = connection.CreateCommand();
            insert.CommandText = "INSERT OR IGNORE INTO personal_cloud_provider_observed_reopens(instance_id,task_id,observation_id,observed_at,observation) VALUES(@i,@t,@m,@a,@o)";
            insert.Parameters.AddWithValue("@o", observation);
            insert.Parameters.AddWithValue("@i", instanceId);
            insert.Parameters.AddWithValue("@t", taskId);
            insert.Parameters.AddWithValue("@m", observationId);
            insert.Parameters.AddWithValue("@a", observedAt.ToUnixTimeMilliseconds());
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task SupersedeUnmaterializedProviderObservedReopensAsync(SqliteConnection connection,
        string taskId, CancellationToken cancellationToken)
    {
        await ForgetObservedCompletionConfirmationAsync(connection, taskId, cancellationToken).ConfigureAwait(false);
        await DeleteUnsentCompletionObservationsAsync(connection, taskId, cancellationToken).ConfigureAwait(false);
        await StopIgnoringProviderCompletionAsync(connection, taskId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// A reopen that was dismissed or refused never reached the connected app, which therefore still calls the task
    /// completed. That answer no longer counts until the app shows the task open or somebody completes it again.
    /// </summary>
    private static Task IgnoreProviderCompletionAsync(SqliteConnection connection, string instanceId, string taskId, long requestedSequence,
        CancellationToken cancellationToken) =>
        WorkspaceExecuteAsync(connection, """
            UPDATE tasks SET completion_state='open',completed_at=NULL,updated_at=@now,revision=revision+1
            WHERE id=@t AND completion_state='completed'
              AND EXISTS(SELECT 1 FROM personal_cloud_workspace_records r WHERE r.instance_id=@i AND r.kind='tasks' AND r.entity_id=@t
                AND json_extract(r.canonical_json,'$.completionState')='open')
              AND NOT EXISTS(SELECT 1 FROM personal_cloud_outbox o WHERE o.instance_id=@i AND o.entity_id=@t
                AND o.operation='task.complete' AND o.acknowledged_at IS NULL)
              AND NOT EXISTS(SELECT 1 FROM provider_ignored_completions p WHERE p.instance_id=@i AND p.task_id=@t AND p.requested_seq>=@q);
            INSERT INTO provider_ignored_completions(instance_id,task_id,requested_seq,active)
            SELECT @i,id,@q,1 FROM tasks WHERE id=@t AND completion_state='open'
            ON CONFLICT(instance_id,task_id) DO UPDATE SET requested_seq=excluded.requested_seq,active=1
            WHERE excluded.requested_seq>provider_ignored_completions.requested_seq;
            DELETE FROM personal_cloud_provider_observed_reopens
            WHERE task_id=@t AND observation='completed'
              AND EXISTS(SELECT 1 FROM provider_ignored_completions p WHERE p.task_id=@t AND p.active=1)
              AND NOT EXISTS(SELECT 1 FROM personal_cloud_outbox o WHERE o.mutation_id=personal_cloud_provider_observed_reopens.observation_id);
            """, cancellationToken, ("@i", instanceId), ("@t", taskId), ("@q", requestedSequence),
            ("@now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

    private static Task StopIgnoringProviderCompletionAsync(SqliteConnection connection, string taskId, CancellationToken cancellationToken) =>
        WorkspaceExecuteAsync(connection, "UPDATE provider_ignored_completions SET active=0 WHERE task_id=@t AND active=1",
            cancellationToken, ("@t", taskId));

    private static async Task<bool> IsProviderCompletionIgnoredAsync(SqliteConnection connection, string taskId, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM provider_ignored_completions WHERE task_id=@t AND active=1)";
        command.Parameters.AddWithValue("@t", taskId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0;
    }

    private static Task DeleteUnsentCompletionObservationsAsync(SqliteConnection connection, string taskId, CancellationToken cancellationToken) =>
        WorkspaceExecuteAsync(connection, """
            DELETE FROM personal_cloud_provider_observed_reopens
            WHERE task_id=@t AND observation IN('reopen','completed') AND NOT EXISTS(
              SELECT 1 FROM personal_cloud_outbox o WHERE o.mutation_id=personal_cloud_provider_observed_reopens.observation_id)
            """, cancellationToken, ("@t", taskId));

    /// <summary>Tells the cloud that the connected app completed these tasks. Repairs tasks left open there earlier.</summary>
    public async Task PrepareProviderObservedCompletionsAsync(string instanceId, string deviceId, string artifactVersion,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await WorkspaceExecuteAsync(connection, """
            INSERT INTO personal_cloud_provider_observed_reopens(instance_id,task_id,observation_id,observed_at,observation)
            SELECT s.instance_id,t.id,'mutation_'||lower(hex(randomblob(16))),MAX(i.last_seen_at),'completed'
            FROM tasks t
            JOIN provider_source_items i ON i.adopted_task_id=t.id AND i.adoption_state='adopted' AND i.completion_state='completed'
            JOIN personal_cloud_provider_sources s ON s.instance_id=@i AND s.task_id=t.id
            JOIN personal_cloud_workspace_records r ON r.instance_id=s.instance_id AND r.kind='tasks' AND r.entity_id=t.id
              AND json_extract(r.canonical_json,'$.completionState')='open' AND json_extract(r.canonical_json,'$.deletedAt') IS NULL
            JOIN personal_cloud_entity_versions v ON v.instance_id=s.instance_id AND v.product='tasks' AND v.entity_id=t.id
              AND v.entity_version<=r.entity_version
            WHERE t.completion_state='completed' AND NOT EXISTS(SELECT 1 FROM personal_cloud_provider_observed_reopens q
              WHERE q.instance_id=s.instance_id AND q.task_id=t.id AND q.observation='completed')
              AND NOT EXISTS(SELECT 1 FROM provider_ignored_completions p WHERE p.task_id=t.id AND p.active=1)
            GROUP BY t.id
            """, cancellationToken, ("@i", instanceId)).ConfigureAwait(false);
        var read = connection.CreateCommand();
        read.CommandText = """
            SELECT q.task_id,q.observation_id,q.observed_at,t.completion_state,t.completed_at
            FROM personal_cloud_provider_observed_reopens q LEFT JOIN tasks t ON t.id=q.task_id
            WHERE q.instance_id=@i AND q.observation='completed' AND (q.blocked_artifact_version IS NULL OR q.blocked_artifact_version<>@v)
              AND NOT EXISTS(SELECT 1 FROM personal_cloud_outbox o WHERE o.mutation_id=q.observation_id)
            ORDER BY q.observed_at,q.observation_id
            """;
        read.Parameters.AddWithValue("@i", instanceId); read.Parameters.AddWithValue("@v", artifactVersion);
        var entries = new List<(string TaskId, string Id, DateTimeOffset ObservedAt, DateTimeOffset? CompletedAt)>();
        await using (var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                entries.Add((reader.GetString(0), reader.GetString(1), SqliteReadValues.ReadDate(reader, 2)!.Value,
                    !reader.IsDBNull(3) && reader.GetString(3) == "completed" ? SqliteReadValues.ReadDate(reader, 4) : null));
        foreach (var entry in entries)
        {
            if (entry.CompletedAt is not { } completedAt ||
                await IsProviderCompletionIgnoredAsync(connection, entry.TaskId, cancellationToken).ConfigureAwait(false) ||
                await IsProviderCompletionIntentInFlightAsync(connection, entry.TaskId, cancellationToken).ConfigureAwait(false))
            {
                await WorkspaceExecuteAsync(connection, "DELETE FROM personal_cloud_provider_observed_reopens WHERE instance_id=@i AND observation_id=@m",
                    cancellationToken, ("@i", instanceId), ("@m", entry.Id)).ConfigureAwait(false);
                continue;
            }
            await AppendProviderObservationAsync(connection, instanceId, deviceId, entry.Id, entry.TaskId,
                PersonalCloudK0Protocol.ProviderObservedCompletionOperation, (sequence, version, now) =>
                    PersonalCloudProviderObservationCodec.CreateCompletion(instanceId, deviceId, entry.Id, sequence, entry.TaskId, version,
                        PersonalCloudK0Mapper.FormatTimestamp(completedAt < entry.ObservedAt ? completedAt : entry.ObservedAt),
                        PersonalCloudK0Mapper.FormatTimestamp(entry.ObservedAt), now), cancellationToken).ConfigureAwait(false);
            // A later reopen in the connected app needs proof that the app had completed the task.
            await RecordObservedCompletionConfirmationAsync(connection, entry.TaskId, entry.ObservedAt, cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    internal async Task<bool> HasDeferredSourceUnlinksAsync(string instanceId, string deviceId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ScalarExistsAsync(connection, """
            SELECT 1 FROM personal_cloud_outbox WHERE instance_id=@i AND device_id=@d AND acknowledged_at IS NULL AND device_sequence IS NULL AND operation='source.unlink'
            """, cancellationToken, ("@i", instanceId), ("@d", deviceId)).ConfigureAwait(false);
    }

    // An unlink that the cloud refused for now, in place of the cloud version that refused it for good. Each sync tries it once more.
    internal const string UnlinkWaitsForRequest = "waiting:request", UnlinkWaitsForPermission = "waiting:permission";
    private const string UnlinkWaits = "observation='unlink' AND blocked_artifact_version IN('" + UnlinkWaitsForRequest + "','" + UnlinkWaitsForPermission + "')";

    // Any refused unlink that is still in the queue is there because a deletion waits behind it.
    private const string UnlinkIsHeld = "observation='unlink' AND blocked_artifact_version IS NOT NULL AND EXISTS(SELECT 1 FROM personal_cloud_outbox held" +
        " WHERE held.mutation_id=personal_cloud_provider_observed_reopens.observation_id AND held.acknowledged_at IS NULL)";

    private static async Task<HashSet<string>> ReadWaitingSourceUnlinksAsync(SqliteConnection connection, string instanceId, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = $"SELECT observation_id FROM personal_cloud_provider_observed_reopens WHERE instance_id=@i AND {UnlinkIsHeld}";
        command.Parameters.AddWithValue("@i", instanceId);
        var result = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) result.Add(reader.GetString(0));
        return result;
    }

    /// <summary>A deletion is held behind an unlink that the cloud refused.</summary>
    internal async Task<bool> HasWaitingSourceUnlinksAsync(string instanceId, string deviceId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ScalarExistsAsync(connection, $"""
            SELECT 1 FROM personal_cloud_outbox WHERE instance_id=@i AND device_id=@d AND acknowledged_at IS NULL AND device_sequence IS NULL
              AND mutation_id IN(SELECT observation_id FROM personal_cloud_provider_observed_reopens WHERE instance_id=@i AND {UnlinkIsHeld})
            """, cancellationToken, ("@i", instanceId), ("@d", deviceId)).ConfigureAwait(false);
    }

    /// <summary>
    /// Tells the cloud that the user kept these tasks after the connected app lost them. A sync names the cloud version,
    /// so what that version refused stays out. Without a version, every waiting unlink is queued ahead of the change that follows.
    /// </summary>
    public async Task PrepareSourceUnlinksAsync(string instanceId, string deviceId, string? artifactVersion,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        // The cloud already dropped the link, or the app has the item again.
        await WorkspaceExecuteAsync(connection, """
            DELETE FROM personal_cloud_provider_observed_reopens WHERE instance_id=@i AND observation='unlink'
              AND NOT EXISTS(SELECT 1 FROM personal_cloud_outbox o WHERE o.mutation_id=personal_cloud_provider_observed_reopens.observation_id)
              AND (NOT EXISTS(SELECT 1 FROM personal_cloud_provider_sources s
                  WHERE s.instance_id=@i AND s.task_id=personal_cloud_provider_observed_reopens.task_id)
                OR EXISTS(SELECT 1 FROM provider_source_items i
                  WHERE i.adopted_task_id=personal_cloud_provider_observed_reopens.task_id AND i.adoption_state='adopted'))
            """, cancellationToken, ("@i", instanceId)).ConfigureAwait(false);
        if (artifactVersion is not null)
            await WorkspaceExecuteAsync(connection, "UPDATE personal_cloud_provider_observed_reopens SET blocked_artifact_version=NULL WHERE instance_id=@i AND observation='unlink' AND blocked_artifact_version<>@v",
                cancellationToken, ("@i", instanceId), ("@v", artifactVersion)).ConfigureAwait(false);
        var read = connection.CreateCommand();
        read.CommandText = """
            SELECT q.task_id,q.observation_id,q.observed_at,s.source_json
            FROM personal_cloud_provider_observed_reopens q
            JOIN personal_cloud_provider_sources s ON s.instance_id=q.instance_id AND s.task_id=q.task_id
            WHERE q.instance_id=@i AND q.observation='unlink' AND (@v IS NULL OR q.blocked_artifact_version IS NULL OR q.blocked_artifact_version<>@v)
              AND NOT EXISTS(SELECT 1 FROM personal_cloud_outbox o WHERE o.mutation_id=q.observation_id)
            ORDER BY q.observed_at,q.observation_id
            """;
        read.Parameters.AddWithValue("@i", instanceId); read.Parameters.AddWithValue("@v", (object?)artifactVersion ?? DBNull.Value);
        var entries = new List<(string TaskId, string Id, DateTimeOffset ObservedAt, K0SafeSourceDescriptor Source)>();
        await using (var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                entries.Add((reader.GetString(0), reader.GetString(1), SqliteReadValues.ReadDate(reader, 2)!.Value,
                    PersonalCloudK0Codec.Deserialize<K0SafeSourceDescriptor>(reader.GetString(3))));
        foreach (var entry in entries)
        {
            await AppendProviderObservationAsync(connection, instanceId, deviceId, entry.Id, entry.TaskId,
                PersonalCloudK0Protocol.SourceUnlinkOperation, (sequence, version, now) =>
                    PersonalCloudProviderObservationCodec.CreateUnlink(instanceId, deviceId, entry.Id, sequence, entry.TaskId, version,
                        entry.Source, PersonalCloudK0Mapper.FormatTimestamp(entry.ObservedAt), now), cancellationToken).ConfigureAwait(false);
            // It is tried once more ahead of the deletion, even if this cloud version refused it before.
            await WorkspaceExecuteAsync(connection, $"UPDATE personal_cloud_provider_observed_reopens SET blocked_artifact_version=NULL WHERE instance_id=@i AND observation_id=@m AND NOT({UnlinkWaits})",
                cancellationToken, ("@i", instanceId), ("@m", entry.Id)).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task AppendProviderObservationAsync(SqliteConnection connection, string instanceId, string deviceId,
        string mutationId, string taskId, string operation, Func<long, long, string, string> create, CancellationToken cancellationToken)
    {
        // A task the cloud does not have yet arrives there with its current state.
        if (await ReadPersonalCloudEntityVersionAsync(connection, instanceId, taskId, cancellationToken).ConfigureAwait(false) is not { } version) return;
        await WorkspaceExecuteAsync(connection, "INSERT OR IGNORE INTO personal_cloud_device_state(instance_id,device_id,next_device_sequence) VALUES(@i,@d,1)",
            cancellationToken, ("@i", instanceId), ("@d", deviceId)).ConfigureAwait(false);
        var next = connection.CreateCommand();
        next.CommandText = """
            SELECT MAX(d.next_device_sequence,COALESCE((SELECT MAX(o.device_sequence)+1 FROM personal_cloud_outbox o
              WHERE o.instance_id=d.instance_id AND o.device_id=d.device_id),1))
            FROM personal_cloud_device_state d WHERE d.instance_id=@i AND d.device_id=@d
            """;
        next.Parameters.AddWithValue("@i", instanceId); next.Parameters.AddWithValue("@d", deviceId);
        var sequence = Convert.ToInt64(await next.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
        var now = DateTimeOffset.UtcNow;
        var json = create(sequence, version, PersonalCloudK0Mapper.FormatTimestamp(now));
        await WorkspaceExecuteAsync(connection, """
            INSERT INTO personal_cloud_outbox(mutation_id,product,instance_id,device_id,device_sequence,operation,entity_id,canonical_json,canonical_hash,created_at)
            VALUES(@m,'tasks',@i,@d,@q,@o,@e,@j,@h,@a)
            """, cancellationToken, ("@m", mutationId), ("@i", instanceId), ("@d", deviceId), ("@q", sequence), ("@o", operation), ("@e", taskId),
            ("@j", json), ("@h", PersonalCloudK0Codec.ComputeCanonicalHash(json)), ("@a", now.ToUnixTimeMilliseconds())).ConfigureAwait(false);
        await WorkspaceExecuteAsync(connection, "UPDATE personal_cloud_device_state SET next_device_sequence=@q WHERE instance_id=@i AND device_id=@d",
            cancellationToken, ("@q", sequence + 1), ("@i", instanceId), ("@d", deviceId)).ConfigureAwait(false);
    }

    public async Task PrepareProviderObservedReopensAsync(string instanceId, string deviceId, string artifactVersion,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var ensureDevice = connection.CreateCommand();
        ensureDevice.CommandText = "INSERT OR IGNORE INTO personal_cloud_device_state(instance_id,device_id,next_device_sequence) VALUES(@i,@d,1)";
        ensureDevice.Parameters.AddWithValue("@i", instanceId); ensureDevice.Parameters.AddWithValue("@d", deviceId);
        await ensureDevice.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        var read = connection.CreateCommand();
        read.CommandText = "SELECT q.task_id,q.observation_id,q.observed_at FROM personal_cloud_provider_observed_reopens q WHERE q.instance_id=@i AND q.observation='reopen' AND (q.blocked_artifact_version IS NULL OR q.blocked_artifact_version<>@v) AND NOT EXISTS(SELECT 1 FROM personal_cloud_outbox o WHERE o.mutation_id=q.observation_id) ORDER BY q.observed_at,q.observation_id";
        read.Parameters.AddWithValue("@i", instanceId); read.Parameters.AddWithValue("@v", artifactVersion);
        var entries = new List<(string TaskId, string Id, long ObservedAt)>();
        await using (var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) entries.Add((reader.GetString(0), reader.GetString(1), reader.GetInt64(2)));
        var sequenceCommand = connection.CreateCommand();
        sequenceCommand.CommandText = """
            SELECT MAX(d.next_device_sequence,COALESCE((SELECT MAX(o.device_sequence)+1 FROM personal_cloud_outbox o
              WHERE o.instance_id=d.instance_id AND o.device_id=d.device_id),1))
            FROM personal_cloud_device_state d WHERE d.instance_id=@i AND d.device_id=@d
            """;
        sequenceCommand.Parameters.AddWithValue("@i", instanceId); sequenceCommand.Parameters.AddWithValue("@d", deviceId);
        var sequence = Convert.ToInt64(await sequenceCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
        foreach (var entry in entries)
        {
            var state = connection.CreateCommand();
            state.CommandText = "SELECT completion_state FROM tasks WHERE id=@t";
            state.Parameters.AddWithValue("@t", entry.TaskId);
            var localState = (string?)await state.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            var confirmedAt = await GetProviderStateConfirmedAtAsync(connection, entry.TaskId, cancellationToken).ConfigureAwait(false);
            var inFlight = await IsProviderCompletionIntentInFlightAsync(connection, entry.TaskId, cancellationToken).ConfigureAwait(false);
            if (localState != "open" || inFlight || confirmedAt is null || confirmedAt.Value.ToUnixTimeMilliseconds() >= entry.ObservedAt)
            {
                var superseded = connection.CreateCommand();
                superseded.CommandText = "DELETE FROM personal_cloud_provider_observed_reopens WHERE instance_id=@i AND observation_id=@m";
                superseded.Parameters.AddWithValue("@i", instanceId); superseded.Parameters.AddWithValue("@m", entry.Id);
                await superseded.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }
            var entityVersion = await ReadPersonalCloudEntityVersionAsync(connection, instanceId, entry.TaskId, cancellationToken).ConfigureAwait(false);
            if (entityVersion is null) continue;
            var createdAt = DateTimeOffset.UtcNow;
            var observedAt = DateTimeOffset.FromUnixTimeMilliseconds(entry.ObservedAt).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
            var mutation = PersonalCloudProviderObservedReopenCodec.CreateMutation(instanceId, deviceId, entry.Id, sequence,
                entry.TaskId, entityVersion.Value, observedAt,
                createdAt.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture));
            var json = PersonalCloudK0Codec.Serialize(mutation);
            var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO personal_cloud_outbox(mutation_id,product,instance_id,device_id,device_sequence,operation,entity_id,canonical_json,canonical_hash,created_at) VALUES(@m,'tasks',@i,@d,@q,@o,@e,@j,@h,@a)";
            insert.Parameters.AddWithValue("@m", entry.Id); insert.Parameters.AddWithValue("@i", instanceId); insert.Parameters.AddWithValue("@d", deviceId);
            insert.Parameters.AddWithValue("@q", sequence); insert.Parameters.AddWithValue("@o", PersonalCloudK0Protocol.ProviderObservedReopenOperation);
            insert.Parameters.AddWithValue("@e", entry.TaskId); insert.Parameters.AddWithValue("@j", json);
            insert.Parameters.AddWithValue("@h", PersonalCloudK0Codec.ComputeCanonicalHash(json)); insert.Parameters.AddWithValue("@a", createdAt.ToUnixTimeMilliseconds());
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            sequence++;
        }
        var updateSequence = connection.CreateCommand();
        updateSequence.CommandText = "UPDATE personal_cloud_device_state SET next_device_sequence=@q WHERE instance_id=@i AND device_id=@d";
        updateSequence.Parameters.AddWithValue("@q", sequence); updateSequence.Parameters.AddWithValue("@i", instanceId); updateSequence.Parameters.AddWithValue("@d", deviceId);
        await updateSequence.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> DeferRejectedProviderObservedReopenAsync(string instanceId, string deviceId, string mutationId,
        string artifactVersion, CancellationToken cancellationToken = default, bool taskIsGone = false)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var read = connection.CreateCommand();
        read.CommandText = "SELECT local_sequence,device_sequence,entity_id,canonical_json FROM personal_cloud_outbox WHERE instance_id=@i AND device_id=@d AND mutation_id=@m AND operation IN ('task.providerObservedReopen','task.providerObservedCompletion','source.unlink','source.takeover','provider.catalog.put','provider.intent.request','label.put','task.addLabel','task.removeLabel') AND device_sequence IS NOT NULL AND acknowledged_at IS NULL";
        read.Parameters.AddWithValue("@i", instanceId); read.Parameters.AddWithValue("@d", deviceId); read.Parameters.AddWithValue("@m", mutationId);
        (long Local, long Sequence, string TaskId, string Json)? rejected = null;
        await using (var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) rejected = (reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3));
        if (rejected is null) return false;
        using var rejectedEnvelope = System.Text.Json.JsonDocument.Parse(rejected.Value.Json);
        var skippedEntityVersion = rejectedEnvelope.RootElement.TryGetProperty("baseEntityVersion", out var skippedVersionElement) &&
                                   skippedVersionElement.ValueKind == System.Text.Json.JsonValueKind.Number
            ? skippedVersionElement.GetInt64()
            : (long?)null;
        long? confirmedEntityVersion = null;
        if (skippedEntityVersion is not null)
        {
            var version = connection.CreateCommand();
            version.CommandText = "SELECT entity_version FROM personal_cloud_entity_versions WHERE instance_id=@i AND product='tasks' AND entity_id=@e";
            version.Parameters.AddWithValue("@i", instanceId);
            version.Parameters.AddWithValue("@e", rejected.Value.TaskId);
            var storedVersion = await version.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            confirmedEntityVersion = storedVersion is null or DBNull ? null : Convert.ToInt64(storedVersion);
        }
        var tailRead = connection.CreateCommand();
        tailRead.CommandText = "SELECT local_sequence,mutation_id,device_sequence,operation,entity_id,canonical_json,created_at,deferred_label_seed FROM personal_cloud_outbox WHERE instance_id=@i AND device_id=@d AND acknowledged_at IS NULL AND device_sequence>=@q ORDER BY device_sequence";
        tailRead.Parameters.AddWithValue("@i", instanceId); tailRead.Parameters.AddWithValue("@d", deviceId); tailRead.Parameters.AddWithValue("@q", rejected.Value.Sequence);
        var tail = new List<(long Local,string Id,long Sequence,string Operation,string Entity,string Json,long Created,long LabelSeed)>();
        await using (var reader = await tailRead.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) tail.Add((reader.GetInt64(0),reader.GetString(1),reader.GetInt64(2),reader.GetString(3),reader.GetString(4),reader.GetString(5),reader.GetInt64(6),reader.GetInt64(7)));
        var blocked = connection.CreateCommand();
        blocked.CommandText = "UPDATE personal_cloud_provider_observed_reopens SET blocked_artifact_version=@v WHERE instance_id=@i AND observation_id=@m";
        blocked.Parameters.AddWithValue("@v", artifactVersion); blocked.Parameters.AddWithValue("@i", instanceId); blocked.Parameters.AddWithValue("@m", mutationId);
        await blocked.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        // The cloud can't restore a task that was linked when it was deleted, so a deletion behind this unlink keeps it in the queue.
        if (!taskIsGone && await ScalarExistsAsync(connection, """
                SELECT 1 FROM personal_cloud_outbox u JOIN personal_cloud_outbox d ON d.instance_id=u.instance_id AND d.device_id=u.device_id
                  AND d.entity_id=u.entity_id AND d.operation='task.delete' AND d.acknowledged_at IS NULL AND d.local_sequence>u.local_sequence
                WHERE u.mutation_id=@m AND u.operation='source.unlink'
                """, cancellationToken, ("@m", mutationId)).ConfigureAwait(false))
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        var seed = connection.CreateCommand();
        seed.CommandText = "UPDATE personal_cloud_initial_sync SET seed_end_sequence=seed_end_sequence-1 WHERE instance_id=@i AND device_id=@d AND seed_end_sequence>=@q";
        seed.Parameters.AddWithValue("@i", instanceId); seed.Parameters.AddWithValue("@d", deviceId); seed.Parameters.AddWithValue("@q", rejected.Value.Sequence);
        await seed.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        var delete = connection.CreateCommand();
        delete.CommandText = "DELETE FROM personal_cloud_outbox WHERE instance_id=@i AND device_id=@d AND acknowledged_at IS NULL AND device_sequence>=@q";
        delete.Parameters.AddWithValue("@i", instanceId); delete.Parameters.AddWithValue("@d", deviceId); delete.Parameters.AddWithValue("@q", rejected.Value.Sequence);
        await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        var next = rejected.Value.Sequence;
        foreach (var row in tail.Where(r => r.Id != mutationId))
        {
            var jsonNode = JsonNode.Parse(row.Json)!.AsObject();
            var newId = $"mutation_{Guid.NewGuid():N}";
            jsonNode["mutationId"] = newId; jsonNode["deviceSequence"] = next;
            if (skippedEntityVersion is { } skipped &&
                (confirmedEntityVersion is null || confirmedEntityVersion <= skipped) &&
                row.Entity == rejected.Value.TaskId &&
                jsonNode["baseEntityVersion"] is JsonValue queuedBase &&
                queuedBase.TryGetValue<long>(out var queuedVersion) && queuedVersion > skipped)
                jsonNode["baseEntityVersion"] = queuedVersion - 1;
            var json = PersonalCloudK0Codec.Canonicalize(jsonNode.ToJsonString());
            var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO personal_cloud_outbox(local_sequence,mutation_id,product,instance_id,device_id,device_sequence,operation,entity_id,canonical_json,canonical_hash,created_at,deferred_label_seed) VALUES(@l,@m,'tasks',@i,@d,@q,@o,@e,@j,@h,@a,@seed)";
            insert.Parameters.AddWithValue("@l", row.Local); insert.Parameters.AddWithValue("@m", newId); insert.Parameters.AddWithValue("@i", instanceId); insert.Parameters.AddWithValue("@d", deviceId);
            insert.Parameters.AddWithValue("@q", next); insert.Parameters.AddWithValue("@o", row.Operation); insert.Parameters.AddWithValue("@e", row.Entity);
            insert.Parameters.AddWithValue("@j", json); insert.Parameters.AddWithValue("@h", PersonalCloudK0Codec.ComputeCanonicalHash(json)); insert.Parameters.AddWithValue("@a", row.Created);
            insert.Parameters.AddWithValue("@seed", row.LabelSeed);
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            var indirect = connection.CreateCommand(); indirect.CommandText = "UPDATE personal_cloud_workspace_indirect_versions SET mutation_id=@n WHERE mutation_id=@m";
            indirect.Parameters.AddWithValue("@n", newId); indirect.Parameters.AddWithValue("@m", row.Id); await indirect.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            var attempt = connection.CreateCommand(); attempt.CommandText = "UPDATE personal_cloud_provider_attempts SET result_mutation_id=@n WHERE result_mutation_id=@m";
            attempt.Parameters.AddWithValue("@n", newId); attempt.Parameters.AddWithValue("@m", row.Id); await attempt.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            var queue = connection.CreateCommand(); queue.CommandText = "UPDATE personal_cloud_provider_observed_reopens SET observation_id=@n WHERE instance_id=@i AND observation_id=@m";
            queue.Parameters.AddWithValue("@n", newId); queue.Parameters.AddWithValue("@i", instanceId); queue.Parameters.AddWithValue("@m", row.Id); await queue.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            var cancellation = connection.CreateCommand(); cancellation.CommandText = "UPDATE personal_cloud_provider_command_cancellations SET mutation_id=@n WHERE instance_id=@i AND mutation_id=@m";
            cancellation.Parameters.AddWithValue("@n", newId); cancellation.Parameters.AddWithValue("@i", instanceId); cancellation.Parameters.AddWithValue("@m", row.Id); await cancellation.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            next++;
        }
        var updateSequence = connection.CreateCommand(); updateSequence.CommandText = "UPDATE personal_cloud_device_state SET next_device_sequence=@q WHERE instance_id=@i AND device_id=@d";
        updateSequence.Parameters.AddWithValue("@q", next); updateSequence.Parameters.AddWithValue("@i", instanceId); updateSequence.Parameters.AddWithValue("@d", deviceId);
        await updateSequence.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }
}
