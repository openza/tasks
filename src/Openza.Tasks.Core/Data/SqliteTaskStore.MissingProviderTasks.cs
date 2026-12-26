using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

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
    public Task<bool> UnlinkTakenOverTaskAsync(string sourceItemId, string taskId, string? cloudInstanceId,
        CancellationToken cancellationToken) =>
        ExecuteInTransactionAsync(async () =>
        {
            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await RememberUnsentLinkAsync(connection, cloudInstanceId, taskId, cancellationToken).ConfigureAwait(false);
            await DetachProviderSourceItemAsync(sourceItemId, cancellationToken).ConfigureAwait(false);
            await WorkspaceExecuteAsync(connection, "UPDATE provider_source_items SET adoption_state=@ignored,adopted_task_id=NULL WHERE id=@id",
                cancellationToken, ("@ignored", ProviderSourceAdoptionStates.Ignored), ("@id", sourceItemId)).ConfigureAwait(false);
            await ClearPendingProviderWritesForDeletedTaskAsync(connection, taskId, cancellationToken).ConfigureAwait(false);
            await QueueProviderObservationAsync(connection, taskId, ProviderObservations.Unlink, DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
            return true;
        }, cancellationToken, immediate: true);

    /// <summary>
    /// Unlinks a task the user deletes in Openza while the connected app keeps it. Its item is left
    /// skipped, so it is not added again. A task added on another computer may have no item here.
    /// </summary>
    public Task<bool> UnlinkFromConnectedAppAsync(string taskId, string? cloudInstanceId, CancellationToken cancellationToken = default) =>
        ExecuteInTransactionAsync(async () =>
        {
            var items = (await GetProviderSourceItemsAsync(includeAdopted: true, cancellationToken: cancellationToken).ConfigureAwait(false))
                .Where(item => item.AdoptedTaskId == taskId).ToArray();
            foreach (var item in items)
                await UnlinkTakenOverTaskAsync(item.Id, taskId, cloudInstanceId, cancellationToken).ConfigureAwait(false);
            if (items.Length > 0) return true;
            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await RememberUnsentLinkAsync(connection, cloudInstanceId, taskId, cancellationToken).ConfigureAwait(false);
            await WorkspaceExecuteAsync(connection, """
                UPDATE tasks SET source_integration_id=NULL,source_connection_id=NULL,source_external_id=NULL,
                    source_provider_task_id=NULL,source_url=NULL,updated_at=@now,revision=revision+1
                WHERE id=@id
                """, cancellationToken, ("@id", taskId), ("@now", ToDbDate(DateTimeOffset.UtcNow))).ConfigureAwait(false);
            await ClearPendingProviderWritesForDeletedTaskAsync(connection, taskId, cancellationToken).ConfigureAwait(false);
            await QueueProviderObservationAsync(connection, taskId, ProviderObservations.Unlink, DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
            return true;
        }, cancellationToken, immediate: true);

    // A link that the cloud has not sent back yet is noted now, or the unlink would not know what to tell it.
    private async Task RememberUnsentLinkAsync(SqliteConnection connection, string? instanceId, string taskId,
        CancellationToken cancellationToken)
    {
        if (instanceId is null || await GetTaskAsync(taskId, cancellationToken).ConfigureAwait(false) is not { } task ||
            PersonalCloudK0Mapper.CreateSafeSourceDescriptor(task) is not { } source) return;
        await WorkspaceExecuteAsync(connection, """
            INSERT OR IGNORE INTO personal_cloud_provider_sources(instance_id,task_id,source_json)
            SELECT @i,@t,@j WHERE EXISTS(SELECT 1 FROM personal_cloud_outbox
              WHERE instance_id=@i AND entity_id=@t AND acknowledged_at IS NULL)
            """, cancellationToken, ("@i", instanceId), ("@t", taskId), ("@j", PersonalCloudK0Codec.Serialize(source))).ConfigureAwait(false);
    }
}
