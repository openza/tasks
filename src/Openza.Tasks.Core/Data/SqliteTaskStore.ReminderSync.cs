using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Openza.Tasks.Core.Data;

/// <summary>
/// Keeps reminders in step through Personal Cloud. Reminders change in many places (the editor, snooze,
/// dismissing, repeats, a connected app's import), so instead of each of them queuing an upload, a sync
/// compares the task's values with the ones last agreed with the cloud and queues what differs.
/// </summary>
public sealed partial class SqliteTaskStore
{
    public async Task<bool> IsPersonalCloudRemindersHydratedAsync(string instanceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT reminders_hydrated FROM personal_cloud_workspace_capabilities WHERE instance_id=@i";
        command.Parameters.AddWithValue("@i", instanceId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) == 1;
    }

    public async Task MarkPersonalCloudRemindersHydratedAsync(string instanceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await WorkspaceExecuteAsync(connection, "UPDATE personal_cloud_workspace_capabilities SET reminders_hydrated=1 WHERE instance_id=@i",
            cancellationToken, ("@i", instanceId)).ConfigureAwait(false);
    }

    /// <summary>Queues an upload for every task whose reminder differs from the cloud's. Returns how many.</summary>
    public async Task<int> QueuePersonalCloudRemindersAsync(string instanceId, string deviceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        // A task with an upload or a conflict still open waits for that to finish first.
        command.CommandText = """
            SELECT t.id,t.reminder_at,t.reminder_handled_at,v.entity_version
            FROM tasks t
            JOIN personal_cloud_entity_versions v ON v.instance_id=@i AND v.product='tasks' AND v.entity_id=t.id
            LEFT JOIN personal_cloud_reminders s ON s.instance_id=@i AND s.task_id=t.id
            WHERE (t.reminder_at IS NOT s.reminder_at OR t.reminder_handled_at IS NOT s.handled_at)
                AND NOT EXISTS (SELECT 1 FROM recently_deleted_tasks d WHERE d.task_id=t.id)
                AND NOT EXISTS (SELECT 1 FROM personal_cloud_outbox o WHERE o.instance_id=@i AND o.entity_id=t.id AND o.acknowledged_at IS NULL)
                AND NOT EXISTS (SELECT 1 FROM personal_cloud_task_conflicts c WHERE c.instance_id=@i AND c.entity_id=t.id)
            ORDER BY t.id
            """;
        command.Parameters.AddWithValue("@i", instanceId);
        var changed = new List<(string Id, long? At, long? Handled, long Version)>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                changed.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetInt64(1),
                    reader.IsDBNull(2) ? null : reader.GetInt64(2), reader.GetInt64(3)));
        foreach (var task in changed)
        {
            var fields = new Dictionary<string, object?> { ["reminderAt"] = CloudReminder(task.At), ["reminderHandledAt"] = CloudReminder(task.Handled) };
            await AppendWorkspaceMutationAsync(connection, instanceId, deviceId, "task.patch", task.Id, task.Version,
                new Dictionary<string, object?> { ["fields"] = fields }, cancellationToken).ConfigureAwait(false);
            await SaveAgreedReminderAsync(connection, instanceId, task.Id, task.At, task.Handled, cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return changed.Count;
    }

    /// <summary>
    /// Takes a downloaded task's reminder. Each of the two values is replaced only when this computer has
    /// not changed it since the last agreement, so a snooze there and a dismissal here both survive.
    /// </summary>
    internal static async Task ApplyCloudReminderAsync(SqliteConnection connection, string instanceId, string taskId, JsonElement record,
        CancellationToken cancellationToken)
    {
        // Only a reader that asked for reminders receives them; without the keys the local values stay.
        if (!record.TryGetProperty("reminderAt", out _)) return;
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT t.reminder_at,t.reminder_handled_at,s.reminder_at,s.handled_at,
                EXISTS (SELECT 1 FROM personal_cloud_outbox o WHERE o.instance_id=@i AND o.entity_id=t.id AND o.acknowledged_at IS NULL
                    AND json_type(o.canonical_json,'$.payload.fields.reminderAt') IS NOT NULL)
            FROM tasks t LEFT JOIN personal_cloud_reminders s ON s.instance_id=@i AND s.task_id=t.id
            WHERE t.id=@id
            """;
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@id", taskId);
        long? local, localHandled, agreed, agreedHandled;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) || reader.GetInt64(4) == 1) return;
            long? Read(int column) => reader.IsDBNull(column) ? null : reader.GetInt64(column);
            (local, localHandled, agreed, agreedHandled) = (Read(0), Read(1), Read(2), Read(3));
        }
        long? Cloud(string name) => WMoment(record, name)?.ToUnixTimeSeconds();
        var at = Cloud("reminderAt");
        var handled = Cloud("reminderHandledAt");
        // Two statements: saving a past time marks it handled, but a downloaded one that nobody has
        // answered must stay waiting here, so the handled value is written after.
        await WorkspaceExecuteAsync(connection, "UPDATE tasks SET reminder_at=@a WHERE id=@id", cancellationToken,
            ("@id", taskId), ("@a", DbValue(local == agreed ? at : local))).ConfigureAwait(false);
        await WorkspaceExecuteAsync(connection, "UPDATE tasks SET reminder_handled_at=@h WHERE id=@id", cancellationToken,
            ("@id", taskId), ("@h", DbValue(localHandled == agreedHandled ? handled : localHandled))).ConfigureAwait(false);
        await SaveAgreedReminderAsync(connection, instanceId, taskId, at, handled, cancellationToken).ConfigureAwait(false);
    }

    private static Task SaveAgreedReminderAsync(SqliteConnection connection, string instanceId, string taskId, long? at, long? handled,
        CancellationToken cancellationToken) =>
        WorkspaceExecuteAsync(connection, """
            INSERT INTO personal_cloud_reminders(instance_id,task_id,reminder_at,handled_at) VALUES(@i,@id,@a,@h)
            ON CONFLICT(instance_id,task_id) DO UPDATE SET reminder_at=excluded.reminder_at,handled_at=excluded.handled_at
            """, cancellationToken, ("@i", instanceId), ("@id", taskId), ("@a", DbValue(at)), ("@h", DbValue(handled)));

    private static object DbValue(long? value) => value is { } number ? number : DBNull.Value;

    private static string? CloudReminder(long? seconds) =>
        seconds is { } value ? PersonalCloud.PersonalCloudK0Mapper.FormatTimestamp(DateTimeOffset.FromUnixTimeSeconds(value)) : null;
}
