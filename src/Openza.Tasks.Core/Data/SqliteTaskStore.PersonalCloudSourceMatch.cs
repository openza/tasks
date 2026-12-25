using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Core.Data;

/// <summary>
/// Connected items that are already tasks here because Personal Cloud brought them from another computer.
/// They are matched by the connected app and its hashed item ID, the only source identity the cloud keeps.
/// Adding one again would make a second task, which the cloud refuses as a source conflict.
/// </summary>
public sealed partial class SqliteTaskStore
{
    /// <summary>
    /// IDs of Connected items whose connected-app task already exists here as a task from Personal Cloud.
    /// The item itself is not changed, so this computer does not start refreshing a task that another computer keeps up to date.
    /// </summary>
    public async Task<IReadOnlySet<string>> GetProviderSourceItemIdsAlreadyInPersonalCloudAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var cloudSources = await ReadLivePersonalCloudSourcesAsync(connection, cancellationToken).ConfigureAwait(false);
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (cloudSources.Count == 0) return result;
        var command = connection.CreateCommand();
        command.CommandText = "SELECT id,integration_id,external_id FROM provider_source_items WHERE adoption_state IN (@not_adopted,@ignored)";
        command.Parameters.AddWithValue("@not_adopted", ProviderSourceAdoptionStates.NotAdopted);
        command.Parameters.AddWithValue("@ignored", ProviderSourceAdoptionStates.Ignored);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (cloudSources.Contains(CloudSourceKey(reader.GetString(1), reader.GetString(2))))
                result.Add(reader.GetString(0));
        }
        return result;
    }

    private static async Task<bool> IsProviderSourceAlreadyInPersonalCloudAsync(SqliteConnection connection, ProviderSourceItem source,
        CancellationToken cancellationToken)
    {
        if (source.AdoptionState == ProviderSourceAdoptionStates.Adopted) return false;
        var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT EXISTS(SELECT 1 FROM personal_cloud_provider_sources s JOIN tasks t ON t.id=s.task_id
            WHERE json_extract(s.source_json,'$.integrationKind')=@kind AND json_extract(s.source_json,'$.externalIdHash')=@hash
              AND {LivePersonalCloudSourceCondition})
            """;
        command.Parameters.AddWithValue("@kind", source.IntegrationId);
        command.Parameters.AddWithValue("@hash", PersonalCloudOpaqueId("", $"{source.IntegrationId}:{source.ExternalId}"));
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0;
    }

    private static async Task<HashSet<string>> ReadLivePersonalCloudSourcesAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT json_extract(s.source_json,'$.integrationKind'),json_extract(s.source_json,'$.externalIdHash')
            FROM personal_cloud_provider_sources s JOIN tasks t ON t.id=s.task_id
            WHERE {LivePersonalCloudSourceCondition}
            """;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (reader.IsDBNull(0) || reader.IsDBNull(1)) continue;
            keys.Add($"{reader.GetString(0)}\n{reader.GetString(1)}");
        }
        return keys;
    }

    // A task in Recently deleted, or one whose deletion waits to upload, is not offered as "already here":
    // the user removed it, and Connected keeps today's behaviour for it.
    private const string LivePersonalCloudSourceCondition = """
        NOT EXISTS(SELECT 1 FROM personal_cloud_tombstones d WHERE d.instance_id=s.instance_id AND d.entity_id=s.task_id)
        AND NOT EXISTS(SELECT 1 FROM recently_deleted_tasks r WHERE r.task_id=t.id)
        AND NOT EXISTS(SELECT 1 FROM personal_cloud_outbox o WHERE o.instance_id=s.instance_id
          AND o.entity_id=s.task_id AND o.operation='task.delete' AND o.acknowledged_at IS NULL)
        """;

    private static string CloudSourceKey(string integrationId, string externalId) =>
        $"{integrationId}\n{PersonalCloudOpaqueId("", $"{integrationId}:{externalId}")}";
}
