namespace Openza.Tasks.Core.Data;

public sealed partial class SqliteTaskStore
{
    public async Task<long> GetPendingPersonalCloudOutboxCountAsync(string instanceId, string deviceId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM personal_cloud_outbox WHERE instance_id=@i AND device_id=@d AND product='tasks' AND acknowledged_at IS NULL";
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@d", deviceId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    }

    /// <summary>A mark for the newest change still waiting to be sent, or 0 when nothing waits. It only grows: the number
    /// sent to the cloud (device_sequence) can be handed out again after a refused change is set aside.</summary>
    public async Task<long> GetNewestPendingPersonalCloudSequenceAsync(string instanceId, string deviceId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT COALESCE(MAX(local_sequence),0) FROM personal_cloud_outbox WHERE instance_id=@i AND device_id=@d AND product='tasks' AND acknowledged_at IS NULL";
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@d", deviceId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    }
}
