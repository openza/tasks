using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Core.Data;

public sealed partial class SqliteTaskStore
{
    // A refused catalog item is not something the user can edit, so it must not hold back the uploads behind it.
    private async Task<bool> ResolveRefusedUploadAsync(PersonalCloudK1OutboxEntry refused, string code, CancellationToken cancellationToken) =>
        refused.Operation switch
        {
            // The next refresh of the connected app publishes the item again, from what the cloud has by then.
            "provider.catalog.put" when code is "version_conflict" or "entity_exists" or "entity_not_found" or "invalid_transition" or
                "invalid_request" or "parent_not_found" or "source_not_found" or "source_identity_conflict" =>
                await RemoveRefusedMutationAsync(refused, cancellationToken).ConfigureAwait(false),
            // A skip or unskip asked of another computer that no longer owns the item, or the item was added meanwhile.
            // The cloud's answer then stands; see SyncSkippedConnectedItemsWithOtherComputersAsync.
            "provider.intent.request" when IsSkipRequest(refused.CanonicalJson) && code is "version_conflict" or "entity_not_found" or "invalid_transition" or
                "source_not_found" or "source_identity_conflict" =>
                await RemoveRefusedMutationAsync(refused, cancellationToken).ConfigureAwait(false),
            // An add asked of the owner of an item (see AskOwnerToAddRefusedCopyAsync) that it can no longer add: the
            // refused copy's card comes back for the person, and the request is not repeated.
            "provider.intent.request" when IsAdoptRequest(refused.CanonicalJson, out var catalogId) && code is "version_conflict" or "entity_not_found" or
                "invalid_transition" or "source_not_found" or "source_identity_conflict" or "parent_not_found" or "entity_exists" or "invalid_request" =>
                await DropRefusedAdoptRequestAsync(refused, catalogId, cancellationToken).ConfigureAwait(false),
            _ => false,
        };

    private static bool IsAdoptRequest(string canonicalJson, out string catalogId)
    {
        using var document = JsonDocument.Parse(canonicalJson);
        var intent = document.RootElement.GetProperty("payload").GetProperty("intent");
        catalogId = intent.TryGetProperty("catalogId", out var id) ? id.GetString() ?? "" : "";
        return intent.GetProperty("action").GetString() == "adopt";
    }

    private async Task<bool> DropRefusedAdoptRequestAsync(PersonalCloudK1OutboxEntry refused, string catalogId, CancellationToken cancellationToken)
    {
        if (!await RemoveRefusedMutationAsync(refused, cancellationToken).ConfigureAwait(false)) return false;
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await MarkOwnerAddRequestRefusedAsync(connection, refused.InstanceId, catalogId, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static bool IsSkipRequest(string canonicalJson)
    {
        using var document = JsonDocument.Parse(canonicalJson);
        return document.RootElement.GetProperty("payload").GetProperty("intent").GetProperty("action").GetString() is "skip" or "restore";
    }

    private Task<bool> RemoveRefusedMutationAsync(PersonalCloudK1OutboxEntry refused, CancellationToken cancellationToken) =>
        DeferRejectedProviderObservedReopenAsync(refused.InstanceId, refused.DeviceId, refused.MutationId, string.Empty, cancellationToken);

    private static async Task<(string Id, string Name, string? SpaceId)?> FindCloudLabelAsync(SqliteConnection connection, string instanceId,
        string labelId, string name, string? spaceId, CancellationToken cancellationToken, bool anySpace = false)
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
            if (string.Equals(reader.GetString(1).Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase) && (anySpace || scope is null || scope == spaceId))
                return (reader.GetString(0), reader.GetString(1), scope);
        }
        return null;
    }

    // Only the places that name a label. A title or note may hold the same text.
    private static void ReplaceLabel(JsonNode payload, string from, string to, string name)
    {
        if (IsId(payload["labelId"])) payload["labelId"] = to;
        ReplaceItem(payload["label"]);
        ReplaceList(payload["labelIds"] as JsonArray);
        ReplaceList((payload["task"] as JsonObject)?["labels"] as JsonArray);

        void ReplaceItem(JsonNode? node)
        {
            if (node is not JsonObject item || !IsId(item["id"])) return;
            item["id"] = to;
            if (item.ContainsKey("name")) item["name"] = name;
        }

        void ReplaceList(JsonArray? list)
        {
            if (list is null) return;
            for (var index = 0; index < list.Count; index++)
                if (IsId(list[index])) list[index] = to;
                else ReplaceItem(list[index]);
            // A task can already carry the cloud's label.
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var index = list.Count - 1; index >= 0; index--)
                if ((list[index] is JsonObject entry ? entry["id"] : list[index]) is JsonValue value && value.TryGetValue<string>(out var id) &&
                    id == to && !seen.Add(id)) list.RemoveAt(index);
        }

        bool IsId(JsonNode? value) => value is JsonValue text && text.TryGetValue<string>(out var current) && current == from;
    }
}
