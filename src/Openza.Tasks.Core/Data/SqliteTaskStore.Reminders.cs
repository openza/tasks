using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Core.Data;

/// <summary>A reminder that nobody has dealt with yet, on an open task.</summary>
public sealed record PendingReminder(string TaskId, string Title, DateTimeOffset At, string? ProjectName,
    bool Shown = false);

public sealed partial class SqliteTaskStore
{
    /// <summary>
    /// Every reminder still waiting, earliest first: the task is open, not in Recently deleted, and
    /// this reminder time has not been opened or dismissed.
    /// </summary>
    public async Task<IReadOnlyList<PendingReminder>> ListPendingRemindersAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT t.id, t.title, t.reminder_at, p.name, t.reminder_shown_at IS t.reminder_at
            FROM tasks t LEFT JOIN projects p ON p.id = t.project_id
            WHERE t.reminder_at IS NOT NULL AND t.reminder_handled_at IS NOT t.reminder_at
                AND t.completion_state = 'open'
                AND NOT EXISTS (SELECT 1 FROM recently_deleted_tasks d WHERE d.task_id = t.id)
            ORDER BY t.reminder_at, t.id
            """;
        var pending = new List<PendingReminder>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            if (ReadDate(reader, 2) is { } at)
                pending.Add(new PendingReminder(reader.GetString(0), reader.GetString(1), at,
                    reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetInt64(4) == 1));
        return pending;
    }

    /// <summary>
    /// Records that this reminder time was dealt with. Does nothing when the task now has another time,
    /// and leaves the revision alone so an open editor is not disturbed.
    /// </summary>
    public async Task MarkReminderHandledAsync(string taskId, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = "UPDATE tasks SET reminder_handled_at=reminder_at WHERE id=@id AND reminder_at=@at";
        command.Parameters.AddWithValue("@id", taskId);
        command.Parameters.AddWithValue("@at", ToDbReminderInstant(at));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Records that this reminder time gave a notification here. It can still be snoozed.</summary>
    public async Task MarkReminderShownAsync(string taskId, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = "UPDATE tasks SET reminder_shown_at=reminder_at WHERE id=@id AND reminder_at=@at";
        command.Parameters.AddWithValue("@id", taskId);
        command.Parameters.AddWithValue("@at", ToDbReminderInstant(at));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A reminder that passed while its task was finished must not come back if the task is reopened.</summary>
    public async Task SettleRemindersOfFinishedTasksAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE tasks SET reminder_handled_at=reminder_at
            WHERE reminder_at IS NOT NULL AND reminder_at <= @now AND reminder_handled_at IS NOT reminder_at
                AND (completion_state <> 'open' OR EXISTS (SELECT 1 FROM recently_deleted_tasks d WHERE d.task_id = tasks.id))
            """;
        command.Parameters.AddWithValue("@now", now.ToUnixTimeSeconds());
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
