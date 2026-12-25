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
    /// <summary>Local-only record, one per catalog item this computer asked its owner to add.</summary>
    internal const string AdoptAskRecordKind = "adoptAsk";
    private static readonly TimeSpan OwnerAddWait = TimeSpan.FromDays(3);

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
        // Only a copy the join can take once the owner's copy arrives; otherwise asking would just make a second task.
        if (await TaskHasChildrenAsync(connection, conflict.Id, cancellationToken).ConfigureAwait(false) ||
            await HasProviderWritesAsync(connection, conflict.Id, cancellationToken).ConfigureAwait(false) ||
            await ScalarTextAsync(connection, "SELECT id FROM tasks WHERE id=@id AND (parent_id IS NOT NULL OR completion_state<>'open')", cancellationToken,
                ("@id", conflict.Id)).ConfigureAwait(false) is not null)
            return false;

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
            SELECT entity_id,json_extract(canonical_json,'$.bridgeDeviceId'),json_extract(canonical_json,'$.labelNames') FROM personal_cloud_workspace_records
            WHERE instance_id=@i AND kind='catalog'
              AND json_extract(canonical_json,'$.source.integrationKind')=@kind AND json_extract(canonical_json,'$.source.externalIdHash')=@hash
              AND json_extract(canonical_json,'$.available')=1 AND json_extract(canonical_json,'$.adoptedTaskId') IS NULL
              AND COALESCE(json_extract(canonical_json,'$.isSkipped'),0)=0 AND json_extract(canonical_json,'$.bridgeDeviceId')<>@d
            """;
        catalog.Parameters.AddWithValue("@i", instanceId);
        catalog.Parameters.AddWithValue("@kind", kind);
        catalog.Parameters.AddWithValue("@hash", hash);
        catalog.Parameters.AddWithValue("@d", conflict.DeviceId);
        var owners = new List<(string CatalogId, string Owner, string? LabelNames)>();
        await using (var reader = await catalog.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                owners.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
        if (owners is not [var (catalogId, owner, labelNames)]) return false;
        // The owner's copy carries the connected app's labels. A label only here would keep the copies apart.
        var itemLabels = (JsonNode.Parse(labelNames ?? "[]") as JsonArray ?? []).Select(name => JoinText(name)?.Trim())
            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hereLabels = connection.CreateCommand();
        hereLabels.CommandText = "SELECT l.name FROM task_labels tl JOIN labels l ON l.id=tl.label_id WHERE tl.task_id=@id";
        hereLabels.Parameters.AddWithValue("@id", conflict.Id);
        await using (var reader = await hereLabels.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                if (!itemLabels.Contains(reader.GetString(0).Trim())) return false;

        // Asked once, ever: a refused or unanswered request is not repeated, and the card comes back for the person.
        if (await ScalarTextAsync(connection, "SELECT entity_id FROM personal_cloud_workspace_records WHERE instance_id=@i AND kind=@k AND entity_id=@c",
                cancellationToken, ("@i", instanceId), ("@k", AdoptAskRecordKind), ("@c", catalogId)).ConfigureAwait(false) is not null)
            return false;
        await WorkspaceExecuteAsync(connection, """
            INSERT INTO personal_cloud_workspace_records(instance_id,kind,entity_id,entity_version,canonical_json) VALUES(@i,@k,@c,0,@j)
            """, cancellationToken, ("@i", instanceId), ("@k", AdoptAskRecordKind), ("@c", catalogId),
            ("@j", PersonalCloudK0Codec.Serialize(new { taskId = conflict.Id, askedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), refused = false }))).ConfigureAwait(false);
        var intent = new { bridgeDeviceId = owner, action = "adopt", catalogId, spaceId, route = (object?)null };
        await AppendWorkspaceMutationAsync(connection, instanceId, conflict.DeviceId, "provider.intent.request", $"intent_{Guid.NewGuid():N}", null,
            new { intent }, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Whether the owner is still expected to add the item for this refused copy: asked less than a few days ago, not
    /// refused, and not answered with anything but an add. Until then the card is not shown, since there is nothing
    /// to choose yet. After that, or when the owner can't add it, the card comes back.
    /// </summary>
    private static async Task<bool> OwnerAddRequestOpenAsync(SqliteConnection connection, string instanceId, ConflictState conflict,
        CancellationToken cancellationToken)
    {
        if (conflict.RejectionCode != "source_identity_conflict") return false;
        var since = DateTimeOffset.UtcNow.Subtract(OwnerAddWait).ToUnixTimeMilliseconds();
        return await ScalarTextAsync(connection, """
            SELECT a.entity_id FROM personal_cloud_workspace_records a
            WHERE a.instance_id=@i AND a.kind=@k AND json_extract(a.canonical_json,'$.taskId')=@id
              AND json_extract(a.canonical_json,'$.refused')=0 AND json_extract(a.canonical_json,'$.askedAt')>=@since
              AND NOT EXISTS(SELECT 1 FROM personal_cloud_workspace_records r
                WHERE r.instance_id=@i AND r.kind='intents' AND json_extract(r.canonical_json,'$.catalogId')=a.entity_id
                  AND json_extract(r.canonical_json,'$.action')='adopt'
                  AND json_extract(r.canonical_json,'$.state') NOT IN ('pending_desktop','started','uncertain','confirmed'))
            LIMIT 1
            """, cancellationToken, ("@i", instanceId), ("@k", AdoptAskRecordKind), ("@id", conflict.Id), ("@since", since)).ConfigureAwait(false) is not null;
    }

    /// <summary>The cloud refused the request: the owner won't add it, so the person decides.</summary>
    private static Task MarkOwnerAddRequestRefusedAsync(SqliteConnection connection, string instanceId, string catalogId, CancellationToken cancellationToken) =>
        WorkspaceExecuteAsync(connection, """
            UPDATE personal_cloud_workspace_records SET canonical_json=json_set(canonical_json,'$.refused',json('true'))
            WHERE instance_id=@i AND kind=@k AND entity_id=@c
            """, cancellationToken, ("@i", instanceId), ("@k", AdoptAskRecordKind), ("@c", catalogId));

    /// <summary>Whether this cloud task is the copy an owner made because this computer asked for it.</summary>
    private static async Task<bool> AddedAtOurRequestAsync(SqliteConnection connection, string instanceId, string cloudTaskId, CancellationToken cancellationToken) =>
        await ScalarTextAsync(connection, """
            SELECT c.entity_id FROM personal_cloud_workspace_records c JOIN personal_cloud_workspace_records a
              ON a.instance_id=c.instance_id AND a.kind=@k AND a.entity_id=c.entity_id
            WHERE c.instance_id=@i AND c.kind='catalog' AND json_extract(c.canonical_json,'$.adoptedTaskId')=@t
            LIMIT 1
            """, cancellationToken, ("@i", instanceId), ("@k", AdoptAskRecordKind), ("@t", cloudTaskId)).ConfigureAwait(false) is not null;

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
