using System.Text.Json;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Core.Data;

// Skipped Connected items follow the user to every computer.
//
// Only the computer that owns an item in Personal Cloud publishes its catalog record, and that record
// carries isSkipped. Every other computer that sees the same Todoist or Microsoft To Do item:
//   - takes over a skip or unskip that happened elsewhere, and
//   - asks the owner, with the same skip/restore request the web app sends, to skip or unskip an item
//     that was skipped or unskipped here.
// A local-only record (kind 'skipSync', one per catalog record) holds the state both sides last agreed on,
// so that a difference can be told apart: the cloud changed, or this computer did. On first contact,
// skipped wins, so a skip made here before pairing is not lost.
public sealed partial class SqliteTaskStore
{
    internal const string SkipSyncRecordKind = "skipSync";

    public async Task<int> SyncSkippedConnectedItemsWithOtherComputersAsync(string instanceId, string deviceId, CancellationToken cancellationToken = default)
    {
        var catalog = await GetPersonalCloudWorkspaceRecordsAsync(instanceId, "catalog", cancellationToken).ConfigureAwait(false);
        var intents = await GetPersonalCloudWorkspaceRecordsAsync(instanceId, "intents", cancellationToken).ConfigureAwait(false);
        var openIntentTargets = intents
            .Where(i => PersonalCloudWorkspaceCodec.Text(i, "state") is "pending_desktop" or "started" or "uncertain")
            .Select(i => PersonalCloudWorkspaceCodec.Text(i, "catalogId")).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var knownIntentIds = intents.Select(i => PersonalCloudWorkspaceCodec.Text(i, "id")).OfType<string>().ToHashSet(StringComparer.Ordinal);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var locals = await ReadSkippableSourceItemsAsync(connection, cancellationToken).ConfigureAwait(false);
        var changes = 0;
        foreach (var record in catalog)
        {
            if (PersonalCloudWorkspaceCodec.Text(record, "bridgeDeviceId") is not { } owner || owner == deviceId) continue;
            if (!record.TryGetProperty("available", out var available) || available.ValueKind != JsonValueKind.True) continue;
            if (PersonalCloudWorkspaceCodec.Text(record, "adoptedTaskId") is not null) continue;
            var source = record.GetProperty("source");
            var key = SkipSyncKey(PersonalCloudWorkspaceCodec.Text(source, "integrationKind"), PersonalCloudWorkspaceCodec.Text(source, "externalIdHash"));
            if (!locals.TryGetValue(key, out var matches) || matches.Count != 1) continue;
            var catalogId = PersonalCloudWorkspaceCodec.Text(record, "id")!;
            // A request is on its way, or the owner is still working on one: wait for its result.
            if (openIntentTargets.Contains(catalogId) ||
                await HasUnsettledSkipRequestAsync(connection, instanceId, catalogId, knownIntentIds, cancellationToken).ConfigureAwait(false)) continue;

            var (itemId, localSkipped) = matches[0];
            var cloudSkipped = record.TryGetProperty("isSkipped", out var skipped) && skipped.ValueKind == JsonValueKind.True;
            var agreed = await ReadSkipSyncAgreementAsync(connection, instanceId, catalogId, cancellationToken).ConfigureAwait(false);
            if (cloudSkipped == localSkipped)
            {
                if (agreed != cloudSkipped) await WriteSkipSyncAgreementAsync(connection, instanceId, catalogId, cloudSkipped, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var cloudChanged = agreed is null ? cloudSkipped : agreed == localSkipped;
            if (cloudChanged)
            {
                await WorkspaceExecuteAsync(connection, """
                    UPDATE provider_source_items SET adoption_state=@s,updated_at=@u
                    WHERE id=@id AND adoption_state IN(@not_adopted,@ignored)
                    """, cancellationToken, ("@s", cloudSkipped ? ProviderSourceAdoptionStates.Ignored : ProviderSourceAdoptionStates.NotAdopted),
                    ("@u", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ("@id", itemId),
                    ("@not_adopted", ProviderSourceAdoptionStates.NotAdopted), ("@ignored", ProviderSourceAdoptionStates.Ignored)).ConfigureAwait(false);
                await WriteSkipSyncAgreementAsync(connection, instanceId, catalogId, cloudSkipped, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var intent = new { bridgeDeviceId = owner, action = localSkipped ? "skip" : "restore", catalogId, spaceId = (string?)null, route = (object?)null };
                await AppendWorkspaceMutationAsync(connection, instanceId, deviceId, "provider.intent.request", $"intent_{Guid.NewGuid():N}", null, new { intent }, cancellationToken).ConfigureAwait(false);
                // If the owner refuses, the next pass sees the cloud's answer as the newer one and takes it.
                await WriteSkipSyncAgreementAsync(connection, instanceId, catalogId, localSkipped, cancellationToken).ConfigureAwait(false);
            }
            changes++;
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return changes;
    }

    private static string SkipSyncKey(string? integrationKind, string? externalIdHash) => $"{integrationKind}\n{externalIdHash}";

    private static async Task<Dictionary<string, List<(string Id, bool Skipped)>>> ReadSkippableSourceItemsAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = "SELECT id,integration_id,external_id,adoption_state FROM provider_source_items WHERE adoption_state IN(@not_adopted,@ignored)";
        command.Parameters.AddWithValue("@not_adopted", ProviderSourceAdoptionStates.NotAdopted);
        command.Parameters.AddWithValue("@ignored", ProviderSourceAdoptionStates.Ignored);
        var items = new Dictionary<string, List<(string, bool)>>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var integration = reader.GetString(1);
            var key = SkipSyncKey(integration, PersonalCloudOpaqueId("", $"{integration}:{reader.GetString(2)}"));
            if (!items.TryGetValue(key, out var list)) items[key] = list = [];
            list.Add((reader.GetString(0), reader.GetString(3) == ProviderSourceAdoptionStates.Ignored));
        }
        return items;
    }

    // Not yet uploaded, or uploaded but its request has not come back from the cloud yet.
    private static async Task<bool> HasUnsettledSkipRequestAsync(SqliteConnection connection, string instanceId, string catalogId,
        IReadOnlySet<string> knownIntentIds, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT entity_id,acknowledged_at IS NULL FROM personal_cloud_outbox
            WHERE instance_id=@i AND operation='provider.intent.request' AND json_extract(canonical_json,'$.payload.intent.catalogId')=@c
            """;
        command.Parameters.AddWithValue("@i", instanceId); command.Parameters.AddWithValue("@c", catalogId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            if (reader.GetBoolean(1) || !knownIntentIds.Contains(reader.GetString(0))) return true;
        return false;
    }

    private static async Task<bool?> ReadSkipSyncAgreementAsync(SqliteConnection connection, string instanceId, string catalogId, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = "SELECT json_extract(canonical_json,'$.isSkipped') FROM personal_cloud_workspace_records WHERE instance_id=@i AND kind=@k AND entity_id=@c";
        command.Parameters.AddWithValue("@i", instanceId); command.Parameters.AddWithValue("@k", SkipSyncRecordKind); command.Parameters.AddWithValue("@c", catalogId);
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is null or DBNull ? null : Convert.ToInt64(value) == 1;
    }

    private static Task WriteSkipSyncAgreementAsync(SqliteConnection connection, string instanceId, string catalogId, bool skipped, CancellationToken cancellationToken) =>
        WorkspaceExecuteAsync(connection, """
            INSERT INTO personal_cloud_workspace_records(instance_id,kind,entity_id,entity_version,canonical_json) VALUES(@i,@k,@c,0,@j)
            ON CONFLICT(instance_id,kind,entity_id) DO UPDATE SET canonical_json=excluded.canonical_json
            """, cancellationToken, ("@i", instanceId), ("@k", SkipSyncRecordKind), ("@c", catalogId), ("@j", skipped ? "{\"isSkipped\":true}" : "{\"isSkipped\":false}"));
}
