namespace Openza.Tasks.Core.Data;

public sealed record PersonalCloudPersistedFailure(string Area, string Code, long Count);

/// <summary>Local changes the cloud has not confirmed: ready to send, or held until the cloud can take them.</summary>
public sealed record PersonalCloudWaitingChanges(long Ready, long Held)
{
    /// <summary>The part of <see cref="Held"/> that waits until a deleted task's link to a connected app can be removed.</summary>
    public long HeldForTaskLink { get; init; }
    public static PersonalCloudWaitingChanges None { get; } = new(0, 0);
    public long Total => Ready + Held;
}

/// <summary>Completions and reopenings for one app: <paramref name="Waiting"/> are sent by the next connected computer,
/// <paramref name="Blocked"/> are not sent until the user acts.</summary>
public sealed record PersonalCloudProviderRequestCounts(long Waiting, long Blocked);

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
        // Both counts come from one snapshot, so a sync in between can't make them disagree.
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(device_sequence),COUNT(*)-COUNT(device_sequence) FROM personal_cloud_outbox
            WHERE instance_id=@i AND device_id=@d AND product='tasks' AND acknowledged_at IS NULL
            """;
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@d", deviceId);
        PersonalCloudWaitingChanges changes;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            changes = new(reader.GetInt64(0), reader.GetInt64(1));
        }
        return changes.Held == 0 ? changes : changes with
        {
            HeldForTaskLink = await CountHeldForTaskLinkAsync(connection, instanceId, deviceId, cancellationToken).ConfigureAwait(false),
        };
    }

    /// <summary>
    /// Counts requests per app with the same delivery rules as <see cref="GetPersonalCloudProviderRequestStatusAsync"/>.
    /// A result that is saved here and only waits for the cloud is in neither count.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, PersonalCloudProviderRequestCounts>> GetPendingPersonalCloudProviderCommandCountsAsync(
        string instanceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = $"""
            WITH links AS (SELECT task_id FROM personal_cloud_provider_observed_reopens WHERE instance_id=@i AND {UnlinkWaits}),
            bindings AS (
              SELECT s.task_id,json_extract(s.source_json,'$.integrationKind') AS kind,json_extract(s.source_json,'$.externalIdHash') AS item
              FROM personal_cloud_provider_sources s
              WHERE s.instance_id=@i AND NOT EXISTS(SELECT 1 FROM personal_cloud_tombstones t
                  WHERE t.instance_id=s.instance_id AND t.entity_id=s.task_id)
                AND NOT EXISTS(SELECT 1 FROM personal_cloud_outbox o WHERE o.instance_id=s.instance_id
                  AND o.entity_id=s.task_id AND o.operation='task.delete' AND o.acknowledged_at IS NULL)),
            requests AS (
              SELECT b.task_id,b.kind,c.state,
                (SELECT a.state FROM personal_cloud_provider_attempts a WHERE a.instance_id=c.instance_id AND a.task_id=c.task_id
                  AND a.state NOT IN ('settled','cancelled') ORDER BY a.requested_seq LIMIT 1) AS attempt,
                (SELECT COUNT(*) FROM bindings other WHERE other.kind=b.kind AND other.item=b.item)>1 AS ambiguous
              FROM personal_cloud_provider_commands c JOIN bindings b ON b.task_id=c.task_id
              WHERE c.instance_id=@i AND b.kind IS NOT NULL),
            classified AS (
              SELECT kind,CASE WHEN attempt IN ('starting','dispatching','uncertain') THEN 'blocked'
                WHEN attempt='outcome' THEN NULL
                WHEN state NOT IN ('pending_desktop','rejected') THEN NULL
                WHEN ambiguous OR state='rejected' THEN 'blocked' ELSE 'waiting' END AS result
              FROM requests WHERE task_id NOT IN (SELECT task_id FROM links)
              -- Nothing is sent for a task whose link waits to be removed.
              UNION ALL SELECT kind,'blocked' FROM bindings WHERE kind IS NOT NULL AND task_id IN (SELECT task_id FROM links))
            SELECT kind,SUM(result='waiting'),SUM(result='blocked') FROM classified WHERE result IS NOT NULL GROUP BY kind
            """;
        command.Parameters.AddWithValue("@i", instanceId);
        var counts = new Dictionary<string, PersonalCloudProviderRequestCounts>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            counts[reader.GetString(0)] = new(reader.GetInt64(1), reader.GetInt64(2));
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
                WHERE instance_id=@i AND device_id=@d AND rejection_code IS NOT NULL AND rejection_code NOT IN(@held,@long)
              UNION ALL
              SELECT 'provider_command' AS area,error_code AS code FROM personal_cloud_provider_commands
                WHERE instance_id=@i AND state='rejected' AND error_code IS NOT NULL
            ) GROUP BY area,code ORDER BY area,code
            """;
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@d", deviceId);
        command.Parameters.AddWithValue("@held", HeldForConnectedApps);
        command.Parameters.AddWithValue("@long", HeldForLongNote);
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
