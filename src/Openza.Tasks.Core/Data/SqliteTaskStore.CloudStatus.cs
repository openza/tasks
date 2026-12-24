namespace Openza.Tasks.Core.Data;

public sealed record PersonalCloudPersistedFailure(string Area, string Code, long Count);

/// <summary>Local changes the cloud has not confirmed: ready to send, or held until the cloud supports them.</summary>
public sealed record PersonalCloudWaitingChanges(long Ready, long Held)
{
    public static PersonalCloudWaitingChanges None { get; } = new(0, 0);
    public long Total => Ready + Held;
}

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

    public async Task<PersonalCloudWaitingChanges> GetPersonalCloudWaitingChangesAsync(
        string instanceId, string deviceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(device_sequence),COUNT(*)-COUNT(device_sequence) FROM personal_cloud_outbox
            WHERE instance_id=@i AND device_id=@d AND product='tasks' AND acknowledged_at IS NULL
            """;
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@d", deviceId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return new(reader.GetInt64(0), reader.GetInt64(1));
    }

    /// <summary>Counts completions and reopenings that wait for a desktop connected to each app.</summary>
    public async Task<IReadOnlyDictionary<string, long>> GetPendingPersonalCloudProviderCommandCountsAsync(
        string instanceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT json_extract(s.source_json,'$.integrationKind') AS kind,COUNT(*)
            FROM personal_cloud_provider_commands c
            JOIN personal_cloud_provider_sources s ON s.instance_id=c.instance_id AND s.task_id=c.task_id
            WHERE c.instance_id=@i AND c.state='pending_desktop'
            GROUP BY kind HAVING kind IS NOT NULL
            """;
        command.Parameters.AddWithValue("@i", instanceId);
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            counts[reader.GetString(0)] = reader.GetInt64(1);
        return counts;
    }

    /// <summary>Apps that tasks in this Personal Cloud are linked to, including apps this computer is not connected to.</summary>
    public async Task<IReadOnlySet<string>> GetPersonalCloudLinkedAppsAsync(string instanceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT DISTINCT json_extract(source_json,'$.integrationKind') AS kind
            FROM personal_cloud_provider_sources WHERE instance_id=@i AND kind IS NOT NULL
            """;
        command.Parameters.AddWithValue("@i", instanceId);
        var apps = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) apps.Add(reader.GetString(0));
        return apps;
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
