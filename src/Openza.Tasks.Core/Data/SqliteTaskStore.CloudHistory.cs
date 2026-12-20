using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Core.Services;

namespace Openza.Tasks.Core.Data;

public sealed partial class SqliteTaskStore
{
    internal async Task PrunePersonalCloudHistoryAsync(string instanceId, string deviceId, long acknowledgedCheckpoint,
        CancellationToken cancellationToken)
    {
        if (acknowledgedCheckpoint <= 0) return;
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var checkpoint = Math.Min(acknowledgedCheckpoint,
            await ReadPersonalCloudCheckpointAsync(connection, instanceId, deviceId, cancellationToken).ConfigureAwait(false));
        await WorkspaceExecuteAsync(connection, """
            CREATE TEMP TABLE cloud_history_retired AS
            SELECT o.mutation_id, o.device_id, o.device_sequence, o.deferred_label_seed
            FROM personal_cloud_outbox o
            LEFT JOIN personal_cloud_applied_changes a ON a.instance_id=o.instance_id AND a.product=o.product
                AND a.mutation_id=o.mutation_id AND a.entity_id=o.entity_id
            WHERE o.instance_id=@i AND o.product='tasks'
              AND o.acknowledged_at IS NOT NULL AND COALESCE(o.server_change_seq,a.change_seq) BETWEEN 1 AND @q
              AND NOT EXISTS(SELECT 1 FROM personal_cloud_initial_sync s
                WHERE s.instance_id=o.instance_id AND s.device_id=o.device_id AND s.seed_end_sequence IS NULL)
              AND NOT EXISTS(SELECT 1 FROM personal_cloud_task_conflicts c
                WHERE c.instance_id=o.instance_id AND c.entity_id=o.entity_id)
              AND NOT EXISTS(SELECT 1 FROM personal_cloud_deferred_changes c
                WHERE c.instance_id=o.instance_id AND c.entity_id=o.entity_id)
              AND NOT EXISTS(SELECT 1 FROM personal_cloud_workspace_indirect_versions v
                WHERE v.instance_id=o.instance_id AND v.mutation_id=o.mutation_id AND v.kind<>'label_dependency' AND NOT EXISTS(
                  SELECT 1 FROM personal_cloud_workspace_records r
                  WHERE r.instance_id=v.instance_id AND r.kind=v.kind AND r.entity_id=v.entity_id
                    AND r.entity_version>=v.entity_version))
              AND (o.operation NOT IN ('task.create','task.createRich') OR EXISTS(
                  SELECT 1 FROM personal_cloud_replica_entities r
                  WHERE r.instance_id=o.instance_id AND r.product=o.product AND r.entity_id=o.entity_id)
                OR EXISTS(SELECT 1 FROM personal_cloud_tombstones t
                  WHERE t.instance_id=o.instance_id AND t.product=o.product AND t.entity_id=o.entity_id))
              AND (EXISTS(SELECT 1 FROM personal_cloud_tombstones t
                    WHERE t.instance_id=o.instance_id AND t.product=o.product AND t.entity_id=o.entity_id)
                OR (o.operation NOT IN ('task.complete','task.reopen','externalCommand.confirm','externalCommand.reject','externalCommand.cancel'))
                OR (o.operation IN ('task.complete','task.reopen')
                  AND EXISTS(SELECT 1 FROM personal_cloud_outbox newer
                    WHERE newer.instance_id=o.instance_id AND newer.entity_id=o.entity_id
                      AND newer.operation IN ('task.complete','task.reopen') AND newer.acknowledged_at IS NOT NULL
                      AND newer.local_sequence>o.local_sequence)
                  AND NOT (o.operation='task.complete' AND EXISTS(
                    SELECT 1 FROM personal_cloud_initial_sync s
                    JOIN personal_cloud_provider_commands c ON c.instance_id=s.instance_id AND c.task_id=o.entity_id
                    WHERE s.instance_id=o.instance_id AND s.device_id=o.device_id
                      AND (o.device_sequence<=s.seed_end_sequence OR o.deferred_label_seed=1)
                      AND c.command='complete' AND c.requested_seq=COALESCE(o.server_change_seq,a.change_seq))))
                OR (o.operation IN ('externalCommand.confirm','externalCommand.reject','externalCommand.cancel')
                  AND EXISTS(SELECT 1 FROM personal_cloud_provider_commands c
                    WHERE c.instance_id=o.instance_id AND c.task_id=o.entity_id
                      AND c.requested_seq>json_extract(o.canonical_json,'$.payload.requestedChangeSeq'))));

            UPDATE personal_cloud_initial_sync
            SET retired_seed_count=retired_seed_count+(SELECT COUNT(*) FROM cloud_history_retired r
              WHERE r.device_id=personal_cloud_initial_sync.device_id AND (r.device_sequence<=seed_end_sequence OR r.deferred_label_seed=1))
            WHERE instance_id=@i AND seed_end_sequence IS NOT NULL;
            DELETE FROM personal_cloud_workspace_indirect_versions WHERE instance_id=@i
                AND mutation_id IN (SELECT mutation_id FROM cloud_history_retired);
            DELETE FROM personal_cloud_outbox WHERE mutation_id IN (SELECT mutation_id FROM cloud_history_retired);
            UPDATE personal_cloud_history_maintenance SET vacuum_ready=1 WHERE vacuum_ready=0 AND changes()>0;
            """, cancellationToken, ("@i", instanceId), ("@q", checkpoint)).ConfigureAwait(false);
        await WorkspaceExecuteAsync(connection, """
            DELETE FROM personal_cloud_applied_changes AS a
            WHERE a.instance_id=@i AND a.product='tasks' AND a.change_seq<=@q-@window
              AND NOT EXISTS(SELECT 1 FROM personal_cloud_outbox o
                WHERE o.mutation_id=a.mutation_id AND o.instance_id=a.instance_id AND o.product=a.product
                  AND o.entity_id=a.entity_id AND o.server_change_seq IS NULL);
            UPDATE personal_cloud_history_maintenance SET vacuum_ready=1 WHERE vacuum_ready=0 AND changes()>0;
            """, cancellationToken, ("@i", instanceId), ("@q", checkpoint),
            ("@window", PersonalCloudK3Codec.ChangePageLimit)).ConfigureAwait(false);
        await WorkspaceExecuteAsync(connection, "DROP TABLE cloud_history_retired", cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> CompactPersonalCloudHistoryAsync(BackupService backupService, CancellationToken cancellationToken = default)
    {
        if (IsReadOnly) return false;
        if (!string.Equals(Path.GetFullPath(DatabasePath), Path.GetFullPath(backupService.DatabasePath),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new ArgumentException("The restore point must cover the database being compacted.", nameof(backupService));
        using var syncLease = PersonalCloudSyncLease.Acquire(DatabasePath);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var check = connection.CreateCommand();
        check.CommandText = "SELECT vacuum_ready FROM personal_cloud_history_maintenance WHERE id=1";
        if (Convert.ToInt64(await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 1)
            return false;

        using var databaseLease = backupService.AcquireDatabaseReplacementLease();
        using var connectionLease = PersonalCloudConnectionLease.AcquireReplacement(DatabasePath);
        await backupService.CreateBackupAsync(BackupReasons.PreCompaction, cancellationToken).ConfigureAwait(false);
        await WorkspaceExecuteAsync(connection, "VACUUM", cancellationToken).ConfigureAwait(false);
        await WorkspaceExecuteAsync(connection, "DELETE FROM personal_cloud_history_maintenance WHERE id=1", cancellationToken).ConfigureAwait(false);
        return true;
    }
}
