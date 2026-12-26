using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Core.Data;

/// <summary>A linked task that the connected app no longer has. It stays linked until the user reviews it.</summary>
public sealed record MissingProviderTask(string SourceItemId, string TaskId, string Title, string Provider)
{
    public string ProviderName => IntegrationIds.DisplayName(Provider);
}

public sealed partial class SqliteTaskStore
{
    public async Task<IReadOnlyList<MissingProviderTask>> GetMissingProviderTasksAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT i.id,t.id,t.title,i.integration_id FROM provider_source_items i JOIN tasks t ON t.id=i.adopted_task_id
            WHERE i.missing_since IS NOT NULL AND i.adoption_state=@adopted
              AND NOT EXISTS(SELECT 1 FROM recently_deleted_tasks r WHERE r.task_id=t.id)
            ORDER BY i.missing_since,t.title,t.id
            """;
        command.Parameters.AddWithValue("@adopted", ProviderSourceAdoptionStates.Adopted);
        var result = new List<MissingProviderTask>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            result.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        return result;
    }

    internal async Task MarkProviderSourceItemMissingAsync(string sourceItemId, DateTimeOffset missingSince, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await WorkspaceExecuteAsync(connection, "UPDATE provider_source_items SET missing_since=COALESCE(missing_since,@at) WHERE id=@id AND adoption_state=@adopted",
            cancellationToken, ("@at", missingSince.ToUnixTimeMilliseconds()), ("@id", sourceItemId), ("@adopted", ProviderSourceAdoptionStates.Adopted)).ConfigureAwait(false);
    }

    /// <summary>Turns a task that the connected app no longer has into an ordinary Openza task.</summary>
    public Task<bool> KeepMissingProviderTaskAsync(string taskId, CancellationToken cancellationToken = default) =>
        ExecuteInTransactionAsync(async () =>
        {
            var items = (await GetMissingProviderTasksAsync(cancellationToken).ConfigureAwait(false)).Where(item => item.TaskId == taskId).ToArray();
            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            foreach (var item in items)
                await DetachProviderSourceItemAsync(item.SourceItemId, cancellationToken).ConfigureAwait(false);
            if (items.Length == 0) return false;
            await ClearPendingProviderWritesForDeletedTaskAsync(connection, taskId, cancellationToken).ConfigureAwait(false);
            await QueueProviderObservationAsync(connection, taskId, ProviderObservations.Unlink, DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
            return true;
        }, cancellationToken, immediate: true);

    /// <summary>
    /// Unlinks a task the user takes over from a connected app that still has it. Its item is left
    /// skipped, so connecting the app again neither links the task again nor adds it twice.
    /// </summary>
    public Task<bool> UnlinkTakenOverTaskAsync(string sourceItemId, string taskId, CancellationToken cancellationToken) =>
        ExecuteInTransactionAsync(async () =>
        {
            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await DetachProviderSourceItemAsync(sourceItemId, cancellationToken).ConfigureAwait(false);
            await WorkspaceExecuteAsync(connection, "UPDATE provider_source_items SET adoption_state=@ignored,adopted_task_id=NULL WHERE id=@id",
                cancellationToken, ("@ignored", ProviderSourceAdoptionStates.Ignored), ("@id", sourceItemId)).ConfigureAwait(false);
            await ClearPendingProviderWritesForDeletedTaskAsync(connection, taskId, cancellationToken).ConfigureAwait(false);
            await QueueProviderObservationAsync(connection, taskId, ProviderObservations.Unlink, DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
            return true;
        }, cancellationToken, immediate: true);
}
