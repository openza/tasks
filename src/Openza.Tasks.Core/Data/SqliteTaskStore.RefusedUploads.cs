using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Core.Data;

public sealed partial class SqliteTaskStore
{
    // A refused catalog item or label is not something the user can edit, so it must not hold back the uploads behind it.
    private async Task<bool> ResolveRefusedUploadAsync(PersonalCloudK1OutboxEntry refused, string code, CancellationToken cancellationToken) =>
        refused.Operation switch
        {
            // The next refresh of the connected app publishes the item again, from what the cloud has by then.
            "provider.catalog.put" when code is "version_conflict" or "entity_exists" or "entity_not_found" or "invalid_transition" or
                "invalid_request" or "parent_not_found" or "source_not_found" or "source_identity_conflict" =>
                await RemoveRefusedMutationAsync(refused, cancellationToken).ConfigureAwait(false),
            "label.put" when code == "version_conflict" => await UseCloudLabelAsync(refused, cancellationToken).ConfigureAwait(false),
            _ => false,
        };

    private Task<bool> RemoveRefusedMutationAsync(PersonalCloudK1OutboxEntry refused, CancellationToken cancellationToken) =>
        DeferRejectedProviderObservedReopenAsync(refused.InstanceId, refused.DeviceId, refused.MutationId, string.Empty, cancellationToken);

    /// <summary>
    /// Two computers can create the same label name before they sync. The cloud keeps the first one, so this computer
    /// moves its tasks and waiting changes to that label. False when the cloud's label is not known here yet.
    /// </summary>
    private async Task<bool> UseCloudLabelAsync(PersonalCloudK1OutboxEntry refused, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken, immediate: true).ConfigureAwait(false);
        using var envelope = JsonDocument.Parse(refused.CanonicalJson);
        if (envelope.RootElement.GetProperty("baseEntityVersion").ValueKind != JsonValueKind.Null) return false;
        var label = envelope.RootElement.GetProperty("payload").GetProperty("label");
        if (await FindCloudLabelAsync(connection, refused.InstanceId, refused.EntityId, WText(label, "name")!, WText(label, "spaceId"),
            cancellationToken).ConfigureAwait(false) is not { } cloud) return false;

        await WorkspaceExecuteAsync(connection, """
            INSERT INTO labels(id,integration_id,name,created_at,space_id) VALUES(@to,'openza_tasks',@name,@now,@space) ON CONFLICT(id) DO NOTHING;
            INSERT OR IGNORE INTO task_labels(task_id,label_id) SELECT task_id,@to FROM task_labels WHERE label_id=@from;
            DELETE FROM task_labels WHERE label_id=@from;
            DELETE FROM labels WHERE id=@from;
            """, cancellationToken, ("@to", cloud.Id), ("@from", refused.EntityId), ("@name", cloud.Name), ("@space", cloud.SpaceId),
            ("@now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())).ConfigureAwait(false);

        var read = connection.CreateCommand();
        read.CommandText = """
            SELECT mutation_id,canonical_json FROM personal_cloud_outbox WHERE instance_id=@i AND device_id=@d AND acknowledged_at IS NULL
              AND mutation_id<>@m AND instr(canonical_json,@from)>0
            """;
        read.Parameters.AddWithValue("@i", refused.InstanceId);
        read.Parameters.AddWithValue("@d", refused.DeviceId);
        read.Parameters.AddWithValue("@m", refused.MutationId);
        read.Parameters.AddWithValue("@from", refused.EntityId);
        var waiting = new List<(string Id, JsonNode Json)>();
        await using (var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                waiting.Add((reader.GetString(0), JsonNode.Parse(reader.GetString(1))!));
        foreach (var (id, json) in waiting)
        {
            ReplaceLabel(json["payload"], refused.EntityId, cloud.Id, cloud.Name);
            var canonical = PersonalCloudK0Codec.Canonicalize(json.ToJsonString());
            await WorkspaceExecuteAsync(connection, "UPDATE personal_cloud_outbox SET canonical_json=@j,canonical_hash=@h WHERE mutation_id=@m",
                cancellationToken, ("@j", canonical), ("@h", PersonalCloudK0Codec.ComputeCanonicalHash(canonical)), ("@m", id)).ConfigureAwait(false);
        }
        var previous = _transactionConnection.Value;
        _transactionConnection.Value = connection;
        try
        {
            if (!await RemoveRefusedMutationAsync(refused, cancellationToken).ConfigureAwait(false)) return false;
        }
        finally { _transactionConnection.Value = previous; }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static async Task<(string Id, string Name, string? SpaceId)?> FindCloudLabelAsync(SqliteConnection connection, string instanceId,
        string labelId, string name, string? spaceId, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        // Labels that were never given a Space have no record of their own and appear only on their tasks.
        command.CommandText = """
            SELECT entity_id,json_extract(canonical_json,'$.name'),json_extract(canonical_json,'$.spaceId') FROM personal_cloud_workspace_records
              WHERE instance_id=@i AND kind='labels' AND entity_id<>@id AND json_extract(canonical_json,'$.deletedAt') IS NULL
            UNION
            SELECT json_extract(l.value,'$.id'),json_extract(l.value,'$.name'),NULL
              FROM personal_cloud_workspace_records r, json_each(r.canonical_json,'$.labels') l
              WHERE r.instance_id=@i AND r.kind='tasks' AND json_extract(r.canonical_json,'$.deletedAt') IS NULL
                AND json_extract(l.value,'$.id')<>@id AND NOT EXISTS(SELECT 1 FROM personal_cloud_workspace_records known
                  WHERE known.instance_id=@i AND known.kind='labels' AND known.entity_id=json_extract(l.value,'$.id'))
            ORDER BY 1
            """;
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@id", labelId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var scope = GetNullableString(reader, 2);
            // A label of another Space would be taken off these tasks again.
            if (string.Equals(reader.GetString(1).Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase) && (scope is null || scope == spaceId))
                return (reader.GetString(0), reader.GetString(1), scope);
        }
        return null;
    }

    private static void ReplaceLabel(JsonNode? node, string from, string to, string name)
    {
        if (node is JsonObject item)
        {
            if ((item["id"] as JsonValue)?.TryGetValue<string>(out var id) == true && id == from && item.ContainsKey("name")) item["name"] = name;
            foreach (var key in item.Select(pair => pair.Key).ToArray())
                if (IsId(item[key])) item[key] = to;
                else ReplaceLabel(item[key], from, to, name);
        }
        else if (node is JsonArray list)
        {
            for (var index = 0; index < list.Count; index++)
                if (IsId(list[index])) list[index] = to;
                else ReplaceLabel(list[index], from, to, name);
            // A task can already carry the cloud's label.
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var index = list.Count - 1; index >= 0; index--)
                if ((list[index] is JsonObject entry ? entry["id"] : list[index]) is JsonValue value && value.TryGetValue<string>(out var id) &&
                    id == to && !seen.Add(id)) list.RemoveAt(index);
        }

        bool IsId(JsonNode? value) => value is JsonValue text && text.TryGetValue<string>(out var current) && current == from;
    }
}
