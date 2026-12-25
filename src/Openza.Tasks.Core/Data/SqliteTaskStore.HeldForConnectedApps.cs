using System.Text.Json;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Core.Data;

/// <summary>
/// A computer paired without access to connected apps can't add a task linked to Todoist or another connected app
/// to Personal Cloud. Such a task, and later changes to it, wait on this computer so that everything else still syncs.
/// They are kept with parked changes under their own code, are not shown as conflicts, and are let go once the
/// computer has that access.
/// </summary>
public sealed partial class SqliteTaskStore
{
    internal const string HeldForConnectedApps = "waiting:connected_apps";

    /// <summary>What Personal Cloud keeps for computers with access to connected apps (mutationCapability in its Worker).</summary>
    internal static bool NeedsConnectedAppsAccess(PersonalCloudK1OutboxEntry entry)
    {
        if (entry.Operation is not ("task.createRich" or "task.create" or "task.createHistoricalCompletion")) return false;
        using var document = JsonDocument.Parse(entry.CanonicalJson);
        return document.RootElement.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object &&
            payload.TryGetProperty("source", out var source) && source.ValueKind != JsonValueKind.Null;
    }

    /// <summary>Moves the first unsent change, and the changes that depend on it, out of the upload queue.</summary>
    internal async Task<bool> HoldForConnectedAppsAsync(PersonalCloudK1OutboxEntry entry, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await WorkspaceEnabledAsync(connection, entry.InstanceId, cancellationToken).ConfigureAwait(false)) return false;
        await ParkTaskConflictAsync(connection, entry.InstanceId, entry.DeviceId, entry.EntityId, entry.DeviceSequence, cancellationToken,
            expectedMutationId: entry.MutationId, rejectionCode: HeldForConnectedApps).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>The connected app of each task that stays on this computer until it has access to connected apps.</summary>
    public async Task<IReadOnlyList<string>> GetHeldForConnectedAppsAsync(string instanceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (!await TableExistsAsync(connection, "personal_cloud_task_conflicts", cancellationToken).ConfigureAwait(false)) return [];
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COALESCE(t.source_integration_id,'') FROM tasks t
            WHERE t.id IN(SELECT c.entity_id FROM personal_cloud_task_conflicts c WHERE c.instance_id=@i AND c.rejection_code=@code)
            ORDER BY t.id
            """;
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@code", HeldForConnectedApps);
        var apps = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) apps.Add(reader.GetString(0));
        return apps;
    }

    /// <summary>The Sync page's line about tasks held on this computer, or null when there are none.</summary>
    public static string? DescribeHeldForConnectedApps(IReadOnlyList<string> apps)
    {
        if (apps.Count == 0) return null;
        var app = apps.Distinct(StringComparer.Ordinal).Count() == 1 && apps[0].Length > 0 ? IntegrationIds.DisplayName(apps[0]) : null;
        var what = apps.Count == 1
            ? app is null ? "1 task from a connected app stays" : $"1 {app} task stays"
            : app is null ? $"{apps.Count} tasks from connected apps stay" : $"{apps.Count} {app} tasks stay";
        return $"{what} on this computer. Only a computer with access to connected apps can add {(apps.Count == 1 ? "it" : "them")} to Personal Cloud.";
    }

    /// <summary>
    /// This computer now has access to connected apps: drops what was held, so the tasks are staged again from what
    /// they are now, the same way as any task that was never sent.
    /// </summary>
    internal async Task<int> ReleaseHeldForConnectedAppsAsync(string instanceId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (!await TableExistsAsync(connection, "personal_cloud_task_conflicts", cancellationToken).ConfigureAwait(false)) return 0;
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var ids = (await ReadTaskConflictsAsync(connection, instanceId, cancellationToken).ConfigureAwait(false))
            .Where(IsHeldForConnectedApps).SelectMany(conflict => conflict.TaskIds).Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0) return 0;
        var json = JsonSerializer.Serialize(ids);
        await WorkspaceExecuteAsync(connection, """
            DELETE FROM personal_cloud_workspace_indirect_versions WHERE mutation_id IN(SELECT mutation_id FROM personal_cloud_task_conflicts
              WHERE instance_id=@i AND entity_id IN(SELECT value FROM json_each(@ids)));
            DELETE FROM personal_cloud_task_conflicts WHERE instance_id=@i AND entity_id IN(SELECT value FROM json_each(@ids));
            """, cancellationToken, ("@i", instanceId), ("@ids", json)).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ids.Length;
    }

    private static bool IsHeldForConnectedApps(ConflictState conflict) =>
        conflict.RejectionCode == HeldForConnectedApps || conflict.Dependents.Any(dependent => dependent.RejectionCode == HeldForConnectedApps);
}
