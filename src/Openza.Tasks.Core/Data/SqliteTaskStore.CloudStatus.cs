namespace Openza.Tasks.Core.Data;

public sealed record PersonalCloudPersistedFailure(string Area, string Code, long Count);

public sealed partial class SqliteTaskStore
{
    public async Task<long> GetPendingPersonalCloudProviderCommandCountAsync(string instanceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM personal_cloud_provider_commands WHERE instance_id=@i AND state='pending_desktop'";
        command.Parameters.AddWithValue("@i", instanceId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    }

    public async Task<IReadOnlyList<PersonalCloudPersistedFailure>> GetPersonalCloudPersistedFailuresAsync(
        string instanceId, string deviceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT area,code,COUNT(*) FROM (
              SELECT 'outbox' AS area,rejection_code AS code FROM personal_cloud_task_conflicts
                WHERE instance_id=@i AND device_id=@d AND rejection_code IS NOT NULL
              UNION ALL
              SELECT 'provider_command' AS area,error_code AS code FROM personal_cloud_provider_commands
                WHERE instance_id=@i AND state='rejected' AND error_code IS NOT NULL
            ) GROUP BY area,code ORDER BY area,code
            """;
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@d", deviceId);
        var failures = new List<PersonalCloudPersistedFailure>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            failures.Add(new(reader.GetString(0), reader.GetString(1), reader.GetInt64(2)));
        return failures;
    }

    public async Task<(long Sequence, DateTimeOffset? UpdatedAt)> GetPersonalCloudCheckpointStatusAsync(
        string instanceId,
        string deviceId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT last_change_seq,updated_at FROM personal_cloud_checkpoints WHERE instance_id=@i AND device_id=@d AND product='tasks'";
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@d", deviceId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return (0, null);
        return (reader.GetInt64(0), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1)));
    }
}
