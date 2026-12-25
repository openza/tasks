using System.Text.Json;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Core.Data;

public sealed partial class SqliteTaskStore
{
    public static void ValidatePersonalCloudMutationReceipt(PersonalCloudK1OutboxEntry mutation, string json)
    {
        var receipt = PersonalCloudK0Codec.ParseMutationReceipt(json);
        if (receipt.MutationId != mutation.MutationId || receipt.EntityId != mutation.EntityId ||
            !IsValidPersonalCloudMutationReceiptEntityVersion(mutation.Operation, mutation.CanonicalJson,
                mutation.InstanceId, receipt.EntityVersion))
            throw new PersonalCloudK0ContractException("invalid_response", "The receipt did not match the submitted intent. Pending edits have been preserved.");
    }
    public async Task BeginPersonalCloudInitialSyncAsync(string instanceId, string deviceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = "INSERT OR IGNORE INTO personal_cloud_initial_sync(instance_id,device_id) VALUES(@i,@d)";
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@d", deviceId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        // A computer that already has tasks compares them with the cloud's before its first upload.
        var comparison = connection.CreateCommand();
        comparison.CommandText = """
            INSERT OR IGNORE INTO personal_cloud_pairing_comparison(instance_id,device_id,state,paired_at)
            SELECT @i,@d,'downloading',@now WHERE EXISTS(SELECT 1 FROM tasks WHERE integration_id=@local)
            """;
        comparison.Parameters.AddWithValue("@i", instanceId);
        comparison.Parameters.AddWithValue("@d", deviceId);
        comparison.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        comparison.Parameters.AddWithValue("@local", IntegrationIds.Local);
        if (await comparison.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0) return;
        foreach (var task in (await ReadTasksAsync(connection, cancellationToken).ConfigureAwait(false)).Where(task => task.IntegrationId == IntegrationIds.Local))
        {
            var snapshot = connection.CreateCommand();
            snapshot.CommandText = "INSERT OR IGNORE INTO personal_cloud_pairing_base(instance_id,device_id,task_id,task_json) VALUES(@i,@d,@t,@j)";
            snapshot.Parameters.AddWithValue("@i", instanceId);
            snapshot.Parameters.AddWithValue("@d", deviceId);
            snapshot.Parameters.AddWithValue("@t", task.Id);
            snapshot.Parameters.AddWithValue("@j", JsonSerializer.Serialize(task));
            await snapshot.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// True while a computer that had tasks has paired but not yet compared them or chosen what to do.
    /// Edits are then saved only here, as without Personal Cloud, and nothing is uploaded.
    /// Synchronous on purpose: every edit asks, and the row is read by its key.
    /// </summary>
    public bool IsPersonalCloudUploadHeldForPairing(string instanceId, string deviceId)
    {
        var current = _transactionConnection.Value;
        using var owned = current is null ? new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 5,
        }.ToString()) : null;
        var connection = current ?? owned!;
        if (owned is not null)
        {
            if (!File.Exists(DatabasePath)) return false;
            owned.Open();
            using var busy = owned.CreateCommand();
            busy.CommandText = "PRAGMA busy_timeout = 5000";
            busy.ExecuteNonQuery();
        }
        var command = connection.CreateCommand();
        command.CommandText = "SELECT NOT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name='personal_cloud_pairing_comparison')";
        if (Convert.ToInt64(command.ExecuteScalar()) != 0) return false;
        // A first sync that is already complete never holds, whatever an unfinished comparison says.
        command.CommandText = """
            SELECT EXISTS(SELECT 1 FROM personal_cloud_pairing_comparison WHERE instance_id=@i AND device_id=@d AND state IN ('downloading','awaiting_choice'))
            AND NOT EXISTS(SELECT 1 FROM personal_cloud_initial_sync WHERE instance_id=@i AND device_id=@d AND phase='Complete')
            """;
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@d", deviceId);
        return Convert.ToInt64(command.ExecuteScalar()) != 0;
    }

    public async Task<PersonalCloudPairingComparison?> GetPersonalCloudPairingComparisonAsync(
        string instanceId, string deviceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT state,paired_at,compared_at,local_tasks,cloud_tasks,same_id,same_source,only_here,only_here_recent,
                only_in_cloud,same_title,local_last_changed,cloud_last_changed
            FROM personal_cloud_pairing_comparison WHERE instance_id=@i AND device_id=@d
            """;
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@d", deviceId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
        DateTimeOffset? Moment(int column) => reader.IsDBNull(column) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(column));
        var pairedAt = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1));
        var counts = reader.IsDBNull(3) ? null : new PersonalCloudPairingCounts(reader.GetInt32(3), reader.GetInt32(4), reader.GetInt32(5),
            reader.GetInt32(6), reader.GetInt32(7), reader.GetInt32(8), reader.GetInt32(9), reader.GetInt32(10), Moment(11), Moment(12), pairedAt);
        return new(instanceId, deviceId, reader.GetString(0) switch
        {
            "complete" => PersonalCloudPairingComparisonState.Complete,
            "awaiting_choice" => PersonalCloudPairingComparisonState.AwaitingChoice,
            _ => PersonalCloudPairingComparisonState.Downloading,
        }, pairedAt, Moment(2), counts);
    }

    /// <summary>
    /// Compares this computer's tasks with the cloud's downloaded tasks, inside the transaction that
    /// applies the download and before it changes anything here. Runs once per pairing; after a crash
    /// the transaction is rolled back and the comparison is made again with the next download.
    /// </summary>
    /// <returns>True when the user has to choose first: the download in <paramref name="holdTransferId"/> is then kept
    /// staged, the state is <c>awaiting_choice</c>, and the caller must not apply it.</returns>
    private async Task<bool> RecordPersonalCloudPairingComparisonAsync(SqliteConnection connection, string instanceId, string deviceId,
        IEnumerable<JsonElement> cloudSnapshots, CancellationToken cancellationToken, string? holdTransferId = null)
    {
        var read = connection.CreateCommand();
        read.CommandText = "SELECT paired_at FROM personal_cloud_pairing_comparison WHERE instance_id=@i AND device_id=@d AND state='downloading'";
        read.Parameters.AddWithValue("@i", instanceId);
        read.Parameters.AddWithValue("@d", deviceId);
        if (await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not long pairedAt) return false;
        var local = (await ReadTasksAsync(connection, cancellationToken).ConfigureAwait(false))
            .Where(task => task.IntegrationId == IntegrationIds.Local).ToList();
        var counts = PersonalCloudPairingComparer.Compare(local, cloudSnapshots, DateTimeOffset.FromUnixTimeMilliseconds(pairedAt));
        var hold = counts.NeedsChoice && holdTransferId is not null;
        await WritePairingCountsAsync(connection, instanceId, deviceId, counts, hold ? "awaiting_choice" : "complete", hold ? holdTransferId : null,
            "downloading", cancellationToken).ConfigureAwait(false);
        return hold;
    }

    private static async Task WritePairingCountsAsync(SqliteConnection connection, string instanceId, string deviceId,
        PersonalCloudPairingCounts counts, string state, string? transferId, string fromState, CancellationToken cancellationToken)
    {
        var write = connection.CreateCommand();
        write.CommandText = """
            UPDATE personal_cloud_pairing_comparison SET state=@state,transfer_id=@transfer,compared_at=@now,local_tasks=@local,cloud_tasks=@cloud,
                same_id=@sameId,same_source=@sameSource,only_here=@onlyHere,only_here_recent=@recent,only_in_cloud=@onlyCloud,
                same_title=@sameTitle,local_last_changed=@localLast,cloud_last_changed=@cloudLast
            WHERE instance_id=@i AND device_id=@d AND state=@from
            """;
        write.Parameters.AddWithValue("@state", state);
        write.Parameters.AddWithValue("@transfer", (object?)transferId ?? DBNull.Value);
        write.Parameters.AddWithValue("@from", fromState);
        write.Parameters.AddWithValue("@i", instanceId);
        write.Parameters.AddWithValue("@d", deviceId);
        write.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        write.Parameters.AddWithValue("@local", counts.LocalTasks);
        write.Parameters.AddWithValue("@cloud", counts.CloudTasks);
        write.Parameters.AddWithValue("@sameId", counts.SameId);
        write.Parameters.AddWithValue("@sameSource", counts.SameSource);
        write.Parameters.AddWithValue("@onlyHere", counts.OnlyHere);
        write.Parameters.AddWithValue("@recent", counts.OnlyHereRecent);
        write.Parameters.AddWithValue("@onlyCloud", counts.OnlyInCloud);
        write.Parameters.AddWithValue("@sameTitle", counts.SameTitle);
        write.Parameters.AddWithValue("@localLast", (object?)counts.LocalLastChanged?.ToUnixTimeMilliseconds() ?? DBNull.Value);
        write.Parameters.AddWithValue("@cloudLast", (object?)counts.CloudLastChanged?.ToUnixTimeMilliseconds() ?? DBNull.Value);
        await write.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Ends a comparison that the first sync could not make, for example because an older Personal Cloud
    /// sends no full download, so it goes on as before. Its counts stay unknown.
    /// </summary>
    public async Task FinishPersonalCloudPairingComparisonAsync(string instanceId, string deviceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = "UPDATE personal_cloud_pairing_comparison SET state='complete' WHERE instance_id=@i AND device_id=@d AND state='downloading'";
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@d", deviceId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    // Called inside the seed staging transaction, including the zero-task case. Later edits cannot grow the seed.
    private static async Task SealInitialSyncSeedAsync(SqliteConnection connection, string instanceId, string deviceId, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE personal_cloud_initial_sync
            SET seed_end_sequence=(SELECT COALESCE(MAX(device_sequence),0) FROM personal_cloud_outbox
                WHERE instance_id=@i AND device_id=@d AND product='tasks')
            WHERE instance_id=@i AND device_id=@d AND seed_end_sequence IS NULL
            """;
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@d", deviceId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<PersonalCloudInitialSyncProgress?> GetPersonalCloudInitialSyncProgressAsync(
        string instanceId, string deviceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT s.phase,s.seed_end_sequence,s.error_code,
                s.retired_seed_count + (SELECT COUNT(*) FROM personal_cloud_outbox o WHERE o.instance_id=s.instance_id AND o.device_id=s.device_id
                    AND o.product='tasks' AND (o.device_sequence<=s.seed_end_sequence OR o.deferred_label_seed=1)),
                s.retired_seed_count + (SELECT COUNT(*) FROM personal_cloud_outbox o WHERE o.instance_id=s.instance_id AND o.device_id=s.device_id
                    AND o.product='tasks' AND (o.device_sequence<=s.seed_end_sequence OR o.deferred_label_seed=1) AND o.acknowledged_at IS NOT NULL)
            FROM personal_cloud_initial_sync s WHERE s.instance_id=@i AND s.device_id=@d
            """;
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@d", deviceId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
        var sealedSeed = !reader.IsDBNull(1);
        return new(instanceId, deviceId, Enum.Parse<PersonalCloudInitialSyncPhase>(reader.GetString(0)),
            sealedSeed ? reader.GetInt64(4) : null, sealedSeed ? reader.GetInt64(3) : null,
            reader.IsDBNull(2) ? null : reader.GetString(2));
    }

    public async Task SetPersonalCloudInitialSyncPhaseAsync(string instanceId, string deviceId,
        PersonalCloudInitialSyncPhase phase, string? errorCode = null, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE personal_cloud_initial_sync SET phase=@phase,error_code=@error
            WHERE instance_id=@i AND device_id=@d AND phase<>'Complete'
            """;
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@d", deviceId);
        command.Parameters.AddWithValue("@phase", phase.ToString());
        command.Parameters.AddWithValue("@error", (object?)errorCode ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<long> AdvancePersonalCloudInitialReportSequenceAsync(string instanceId, string deviceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE personal_cloud_initial_sync SET report_sequence=report_sequence+1
            WHERE instance_id=@i AND device_id=@d AND report_sequence<9007199254740991
            RETURNING report_sequence
            """;
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@d", deviceId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    }
}
