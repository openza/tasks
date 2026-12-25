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

    /// <summary>
    /// A computer with access to connected apps brought the same connected-app task into Personal Cloud while this
    /// computer held its own copy. A held copy that says the same as the cloud copy gives way to it, so the task shows
    /// once. A held copy that differs (changed while held) is kept, so nothing typed here is lost; both then show.
    /// Returns the number of held copies removed.
    /// </summary>
    internal async Task<int> ResolveHeldCopiesAlreadyInPersonalCloudAsync(string instanceId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (!await TableExistsAsync(connection, "personal_cloud_task_conflicts", cancellationToken).ConfigureAwait(false) ||
            !await TableExistsAsync(connection, "personal_cloud_provider_sources", cancellationToken).ConfigureAwait(false)) return 0;
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var heldIds = (await ReadTaskConflictsAsync(connection, instanceId, cancellationToken).ConfigureAwait(false))
            .Where(conflict => conflict.RejectionCode == HeldForConnectedApps && conflict.TaskIds.Count == 1)
            .Select(conflict => conflict.Id).Distinct(StringComparer.Ordinal).ToArray();
        var removed = 0;
        foreach (var taskId in heldIds)
        {
            var held = (await SqliteTaskReadQueries.ReadTasksAsync(connection, cancellationToken, taskId).ConfigureAwait(false)).FirstOrDefault();
            if (held is not { SourceIntegrationId: { Length: > 0 } app, SourceExternalId: { Length: > 0 } external }) continue;
            var match = connection.CreateCommand();
            match.CommandText = """
                SELECT s.task_id FROM personal_cloud_provider_sources s JOIN tasks t ON t.id=s.task_id
                WHERE s.instance_id=@i AND s.task_id<>@id
                  AND json_extract(s.source_json,'$.integrationKind')=@kind AND json_extract(s.source_json,'$.externalIdHash')=@hash
                  AND NOT EXISTS(SELECT 1 FROM personal_cloud_tombstones d WHERE d.instance_id=s.instance_id AND d.entity_id=s.task_id)
                  AND NOT EXISTS(SELECT 1 FROM recently_deleted_tasks r WHERE r.task_id=t.id)
                  AND NOT EXISTS(SELECT 1 FROM tasks c WHERE c.parent_id=@id)
                LIMIT 1
                """;
            match.Parameters.AddWithValue("@i", instanceId);
            match.Parameters.AddWithValue("@id", taskId);
            match.Parameters.AddWithValue("@kind", app);
            match.Parameters.AddWithValue("@hash", PersonalCloudOpaqueId("", $"{app}:{external}"));
            if (await match.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not string cloudId) continue;
            var cloud = (await SqliteTaskReadQueries.ReadTasksAsync(connection, cancellationToken, cloudId).ConfigureAwait(false)).FirstOrDefault();
            if (cloud is null || !SaysTheSame(held, cloud)) continue;

            // Never sent, so there is nothing to delete in the cloud. The Connected item goes back to not added:
            // the task now comes from the computer that keeps it up to date.
            await WorkspaceExecuteAsync(connection, """
                DELETE FROM personal_cloud_workspace_indirect_versions WHERE mutation_id IN(SELECT mutation_id FROM personal_cloud_task_conflicts
                  WHERE instance_id=@i AND entity_id=@id);
                DELETE FROM personal_cloud_task_conflicts WHERE instance_id=@i AND entity_id=@id;
                UPDATE sync_item_links SET local_task_id=NULL,updated_at=@now WHERE local_task_id=@id;
                UPDATE provider_source_items SET adopted_task_id=NULL,adoption_state=@not_adopted,missing_since=NULL,updated_at=@now
                  WHERE adopted_task_id=@id;
                """, cancellationToken, ("@i", instanceId), ("@id", taskId), ("@now", ToDbDate(DateTimeOffset.UtcNow)),
                ("@not_adopted", ProviderSourceAdoptionStates.NotAdopted)).ConfigureAwait(false);
            await ClearPendingProviderWritesForDeletedTaskAsync(connection, taskId, cancellationToken).ConfigureAwait(false);
            await WorkspaceExecuteAsync(connection, "DELETE FROM tasks WHERE id=@id", cancellationToken, ("@id", taskId)).ConfigureAwait(false);
            removed++;
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return removed;
    }

    /// <summary>Whether the held copy holds nothing the cloud copy lacks: the fields a person edits are the same.</summary>
    private static bool SaysTheSame(TaskItem held, TaskItem cloud) =>
        held.Title == cloud.Title && (held.Notes ?? "") == (cloud.Notes ?? "") && held.Priority == cloud.Priority &&
        held.Status == cloud.Status && held.ProjectId == cloud.ProjectId && held.SpaceId == cloud.SpaceId &&
        held.PlannedOn == cloud.PlannedOn && held.PlannedAt == cloud.PlannedAt &&
        held.DeadlineOn == cloud.DeadlineOn && held.DeadlineAt == cloud.DeadlineAt && held.ReminderAt == cloud.ReminderAt &&
        held.ScheduledStart == cloud.ScheduledStart && held.DurationMinutes == cloud.DurationMinutes &&
        held.RecurrenceRule == cloud.RecurrenceRule && held.CompletionState == cloud.CompletionState &&
        held.Labels.Select(label => label.Name).Order(StringComparer.Ordinal)
            .SequenceEqual(cloud.Labels.Select(label => label.Name).Order(StringComparer.Ordinal), StringComparer.Ordinal);

    private static bool IsHeldForConnectedApps(ConflictState conflict) =>
        conflict.RejectionCode == HeldForConnectedApps || conflict.Dependents.Any(dependent => dependent.RejectionCode == HeldForConnectedApps);
}
