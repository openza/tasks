using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Core.Data;

/// <summary>
/// A Todoist or Microsoft To Do item added here can be refused because another computer already owns that item in
/// Personal Cloud: the item is in that computer's Connected list, but nobody added it there. There is no cloud copy
/// to join yet. So this computer asks the owner to add it, with the same request the web app sends when the person
/// adds a Connected item. The owner adds it in the same Space, and once its copy arrives, the refused copy here joins
/// it like any other copy of the same item: nothing written in either copy is lost, and details that differ are asked.
/// </summary>
public sealed partial class SqliteTaskStore
{
    /// <summary>Queues one request to the owning computer. True when a request was queued.</summary>
    private static async Task<bool> AskOwnerToAddRefusedCopyAsync(SqliteConnection connection, string instanceId, ConflictState conflict,
        CancellationToken cancellationToken)
    {
        // The same refused new task the join handles, and nothing else.
        if (conflict.RejectionCode != "source_identity_conflict" || conflict.Cloud is not null || conflict.Dependents.Count > 0 ||
            conflict.TaskIds.Count != 1 || conflict.IsProjectEdit || conflict.IsProjectMove || conflict.CreatedSource is not { } source ||
            conflict.Operations is not ["task.createRich"])
            return false;
        var kind = JoinText(source["integrationKind"]); var hash = JoinText(source["externalIdHash"]);
        if (kind is null || hash is null) return false;
        var spaceId = await ScalarTextAsync(connection, "SELECT space_id FROM tasks WHERE id=@id", cancellationToken, ("@id", conflict.Id)).ConfigureAwait(false);
        if (spaceId is null || !await CloudSpaceOpenAsync(connection, instanceId, spaceId, cancellationToken).ConfigureAwait(false)) return false;

        // A cloud copy of the item already exists: the join, or the person, settles it.
        if (await ScalarTextAsync(connection, """
            SELECT entity_id FROM personal_cloud_workspace_records
            WHERE instance_id=@i AND kind='tasks' AND entity_id<>@id AND json_extract(canonical_json,'$.deletedAt') IS NULL
              AND json_extract(canonical_json,'$.source.integrationKind')=@kind AND json_extract(canonical_json,'$.source.externalIdHash')=@hash
            LIMIT 1
            """, cancellationToken, ("@i", instanceId), ("@id", conflict.Id), ("@kind", kind), ("@hash", hash)).ConfigureAwait(false) is not null)
            return false;

        // Exactly one other computer has the item, available, not added and not skipped there.
        var catalog = connection.CreateCommand();
        catalog.CommandText = """
            SELECT entity_id,json_extract(canonical_json,'$.bridgeDeviceId') FROM personal_cloud_workspace_records
            WHERE instance_id=@i AND kind='catalog'
              AND json_extract(canonical_json,'$.source.integrationKind')=@kind AND json_extract(canonical_json,'$.source.externalIdHash')=@hash
              AND json_extract(canonical_json,'$.available')=1 AND json_extract(canonical_json,'$.adoptedTaskId') IS NULL
              AND COALESCE(json_extract(canonical_json,'$.isSkipped'),0)=0 AND json_extract(canonical_json,'$.bridgeDeviceId')<>@d
            """;
        catalog.Parameters.AddWithValue("@i", instanceId);
        catalog.Parameters.AddWithValue("@kind", kind);
        catalog.Parameters.AddWithValue("@hash", hash);
        catalog.Parameters.AddWithValue("@d", conflict.DeviceId);
        var owners = new List<(string CatalogId, string Owner)>();
        await using (var reader = await catalog.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                owners.Add((reader.GetString(0), reader.GetString(1)));
        if (owners is not [var (catalogId, owner)]) return false;

        // Asked once. A request on its way, or one the owner has seen (even one it could not do), is not repeated:
        // when the owner can't add it, the card stays for the person.
        if (await ScalarTextAsync(connection, """
            SELECT mutation_id FROM personal_cloud_outbox
            WHERE instance_id=@i AND operation='provider.intent.request' AND json_extract(canonical_json,'$.payload.intent.catalogId')=@c
              AND json_extract(canonical_json,'$.payload.intent.action')='adopt'
            UNION ALL
            SELECT entity_id FROM personal_cloud_workspace_records
            WHERE instance_id=@i AND kind='intents' AND json_extract(canonical_json,'$.catalogId')=@c AND json_extract(canonical_json,'$.action')='adopt'
            LIMIT 1
            """, cancellationToken, ("@i", instanceId), ("@c", catalogId)).ConfigureAwait(false) is not null)
            return false;

        var intent = new { bridgeDeviceId = owner, action = "adopt", catalogId, spaceId, route = (object?)null };
        await AppendWorkspaceMutationAsync(connection, instanceId, conflict.DeviceId, "provider.intent.request", $"intent_{Guid.NewGuid():N}", null,
            new { intent }, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>Whether a request to add this refused copy's item is on its way to the owning computer or waiting there.</summary>
    private static async Task<bool> OwnerAddRequestOpenAsync(SqliteConnection connection, string instanceId, ConflictState conflict,
        CancellationToken cancellationToken)
    {
        if (conflict.RejectionCode != "source_identity_conflict" || conflict.CreatedSource is not { } source ||
            JoinText(source["integrationKind"]) is not { } kind || JoinText(source["externalIdHash"]) is not { } hash)
            return false;
        return await ScalarTextAsync(connection, """
            WITH items AS (
                SELECT entity_id FROM personal_cloud_workspace_records
                WHERE instance_id=@i AND kind='catalog' AND json_extract(canonical_json,'$.adoptedTaskId') IS NULL
                  AND json_extract(canonical_json,'$.source.integrationKind')=@kind AND json_extract(canonical_json,'$.source.externalIdHash')=@hash)
            SELECT o.mutation_id FROM personal_cloud_outbox o
            WHERE o.instance_id=@i AND o.operation='provider.intent.request' AND o.acknowledged_at IS NULL
              AND json_extract(o.canonical_json,'$.payload.intent.action')='adopt'
              AND json_extract(o.canonical_json,'$.payload.intent.catalogId') IN (SELECT entity_id FROM items)
            UNION ALL
            SELECT o.mutation_id FROM personal_cloud_outbox o
            WHERE o.instance_id=@i AND o.operation='provider.intent.request' AND o.acknowledged_at IS NOT NULL
              AND json_extract(o.canonical_json,'$.payload.intent.action')='adopt'
              AND json_extract(o.canonical_json,'$.payload.intent.catalogId') IN (SELECT entity_id FROM items)
              AND NOT EXISTS(SELECT 1 FROM personal_cloud_workspace_records r WHERE r.instance_id=@i AND r.kind='intents' AND r.entity_id=o.entity_id)
            UNION ALL
            SELECT entity_id FROM personal_cloud_workspace_records
            WHERE instance_id=@i AND kind='intents' AND json_extract(canonical_json,'$.action')='adopt'
              AND json_extract(canonical_json,'$.state') IN ('pending_desktop','started','uncertain')
              AND json_extract(canonical_json,'$.catalogId') IN (SELECT entity_id FROM items)
            LIMIT 1
            """, cancellationToken, ("@i", instanceId), ("@kind", kind), ("@hash", hash)).ConfigureAwait(false) is not null;
    }

    private static async Task<bool> CloudSpaceOpenAsync(SqliteConnection connection, string instanceId, string spaceId, CancellationToken cancellationToken) =>
        await ScalarTextAsync(connection, """
            SELECT entity_id FROM personal_cloud_workspace_records
            WHERE instance_id=@i AND kind='spaces' AND entity_id=@s AND json_extract(canonical_json,'$.deletedAt') IS NULL
              AND COALESCE(json_extract(canonical_json,'$.isArchived'),0)=0
            """, cancellationToken, ("@i", instanceId), ("@s", spaceId)).ConfigureAwait(false) is not null;

    private static async Task<string?> ScalarTextAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken,
        params (string Name, object Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }
}
