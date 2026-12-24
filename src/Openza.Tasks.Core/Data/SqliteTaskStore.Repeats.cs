namespace Openza.Tasks.Core.Data;

public enum TaskIdUse
{
    /// <summary>No task has used this ID.</summary>
    Free,
    /// <summary>A task with this ID is open or completed.</summary>
    Active,
    /// <summary>The task is in Recently deleted.</summary>
    RecentlyDeleted,
    /// <summary>The ID was used by a task that is gone, so it cannot be used again.</summary>
    Used,
}

public sealed partial class SqliteTaskStore
{
    /// <summary>Whether a task ID can be used for a new task, including IDs Personal Cloud has seen.</summary>
    public async Task<TaskIdUse> GetTaskIdUseAsync(string id, string? personalCloudInstanceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM tasks WHERE id=@id)";
        command.Parameters.AddWithValue("@id", id);
        if (Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0)
        {
            if (!await TableExistsAsync(connection, "recently_deleted_tasks", cancellationToken).ConfigureAwait(false))
                return TaskIdUse.Active;
            var trash = connection.CreateCommand();
            trash.CommandText = "SELECT EXISTS(SELECT 1 FROM recently_deleted_tasks WHERE task_id=@id)";
            trash.Parameters.AddWithValue("@id", id);
            return Convert.ToInt64(await trash.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0
                ? TaskIdUse.RecentlyDeleted
                : TaskIdUse.Active;
        }
        if (personalCloudInstanceId is not null &&
            await TableExistsAsync(connection, "personal_cloud_entity_versions", cancellationToken).ConfigureAwait(false) &&
            await ReadPersonalCloudEntityVersionAsync(connection, personalCloudInstanceId, id, cancellationToken).ConfigureAwait(false) is not null)
            return TaskIdUse.Used;
        if (await TableExistsAsync(connection, "personal_cloud_tombstones", cancellationToken).ConfigureAwait(false))
        {
            var tombstone = connection.CreateCommand();
            tombstone.CommandText = "SELECT EXISTS(SELECT 1 FROM personal_cloud_tombstones WHERE entity_id=@id)";
            tombstone.Parameters.AddWithValue("@id", id);
            if (Convert.ToInt64(await tombstone.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0)
                return TaskIdUse.Used;
        }
        return TaskIdUse.Free;
    }
}
