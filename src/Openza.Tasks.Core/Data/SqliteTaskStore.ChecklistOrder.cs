namespace Openza.Tasks.Core.Data;

public sealed partial class SqliteTaskStore
{
    /// <summary>
    /// Writes new checklist orders in one transaction. Returns false and changes nothing when any item is gone
    /// or no longer at its expected revision.
    /// </summary>
    public async Task<bool> TrySetChecklistOrdersAsync(IReadOnlyList<ChecklistOrderChange> changes, CancellationToken cancellationToken = default)
    {
        if (changes.Count == 0) return true;
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken, immediate: true).ConfigureAwait(false);
        var now = ToDbValue((DateTimeOffset?)DateTimeOffset.UtcNow);
        foreach (var change in changes)
        {
            if (change.Order is < -ChecklistOrdering.MaxSafe or > ChecklistOrdering.MaxSafe)
                throw new ArgumentOutOfRangeException(nameof(changes), "A checklist order is out of range.");
            var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE tasks SET checklist_order=@order, updated_at=@now, revision=revision+1
                WHERE id=@id AND revision=@revision
                """;
            command.Parameters.AddWithValue("@id", change.TaskId);
            command.Parameters.AddWithValue("@order", change.Order);
            command.Parameters.AddWithValue("@revision", change.ExpectedRevision);
            command.Parameters.AddWithValue("@now", now);
            if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
                return false;
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>Whether Personal Cloud has a version of this task, so that an edit can be sent as a patch.</summary>
    public async Task<bool> HasPersonalCloudEntityVersionAsync(string instanceId, string taskId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ReadPersonalCloudEntityVersionAsync(connection, instanceId, taskId, cancellationToken).ConfigureAwait(false) is not null;
    }
}
