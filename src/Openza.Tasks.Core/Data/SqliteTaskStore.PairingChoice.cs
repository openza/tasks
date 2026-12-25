using System.Text.Json;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Core.Data;

public enum PersonalCloudPairingChoice
{
    /// <summary>The tasks here are replaced by the cloud's. Nothing is uploaded.</summary>
    UseCloud,
    /// <summary>Tasks only here are added to the cloud; matched tasks take the cloud's version and ID.</summary>
    Combine,
}

/// <param name="CountsChanged">The tasks changed since the comparison the user saw. Nothing was applied;
/// <see cref="Counts"/> holds the new comparison, to show before asking again.</param>
/// <param name="Edits">For "Combine both": tasks in both places that were edited here after pairing, as they
/// were at pairing and as they were just before the cloud's version replaced them. The caller applies the
/// changed fields again as ordinary edits.</param>
public sealed record PersonalCloudPairingChoiceResult(
    bool CountsChanged,
    PersonalCloudPairingCounts Counts,
    IReadOnlyList<PersonalCloudPairingEdit> Edits);

public sealed record PersonalCloudPairingEdit(string TaskId, TaskItem AtPairing, TaskItem BeforeChoice);

public sealed partial class SqliteTaskStore
{
    /// <summary>
    /// How many tasks here were added, changed or removed since pairing. Shown before
    /// "Use my Personal Cloud tasks" replaces them; the copy made after Continue keeps them.
    /// </summary>
    public async Task<int> CountPersonalCloudPairingEditsAsync(string instanceId, string deviceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var atPairing = await ReadPairingBaseAsync(connection, instanceId, deviceId, cancellationToken).ConfigureAwait(false);
        var now = (await ReadTasksAsync(connection, cancellationToken).ConfigureAwait(false))
            .Where(task => task.IntegrationId == IntegrationIds.Local).ToDictionary(task => task.Id, StringComparer.Ordinal);
        return now.Values.Count(task => !atPairing.TryGetValue(task.Id, out var before) || !SameUserFacts(before, task)) +
            atPairing.Keys.Count(id => !now.ContainsKey(id));
    }

    /// <summary>
    /// Applies the user's choice for a computer that had tasks, in one transaction, after comparing again.
    /// The caller saves a restore point first. Refused while Todoist or Microsoft To Do changes wait to be
    /// sent, for "Use my Personal Cloud tasks", because they would be lost.
    /// </summary>
    public async Task<PersonalCloudPairingChoiceResult> ApplyPersonalCloudPairingChoiceAsync(string instanceId, string deviceId,
        PersonalCloudPairingChoice choice, PersonalCloudPairingCounts expected, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken, immediate: true).ConfigureAwait(false);
        var read = connection.CreateCommand();
        read.CommandText = "SELECT transfer_id,paired_at FROM personal_cloud_pairing_comparison WHERE instance_id=@i AND device_id=@d AND state='awaiting_choice'";
        read.Parameters.AddWithValue("@i", instanceId);
        read.Parameters.AddWithValue("@d", deviceId);
        string transferId; long pairedAt;
        await using (var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) || reader.IsDBNull(0))
                throw new PersonalCloudK0ContractException("pairing_choice_not_waiting", "There is no choice waiting for this computer's tasks.");
            transferId = reader.GetString(0); pairedAt = reader.GetInt64(1);
        }
        var pages = await ReadStagedWorkspacePageCountAsync(connection, transferId, instanceId, deviceId, cancellationToken).ConfigureAwait(false);
        var local = (await ReadTasksAsync(connection, cancellationToken).ConfigureAwait(false))
            .Where(task => task.IntegrationId == IntegrationIds.Local).ToList();
        var match = PersonalCloudPairingComparer.Match(local, ReadStagedWorkspaceSnapshots(connection, transferId, pages, cancellationToken),
            DateTimeOffset.FromUnixTimeMilliseconds(pairedAt));
        if (match.Counts != expected)
        {
            // Edits since the window opened changed what the choice would do: show the new numbers first.
            await WritePairingCountsAsync(connection, instanceId, deviceId, match.Counts, "awaiting_choice", transferId, "awaiting_choice", cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new(true, match.Counts, []);
        }

        var edits = new List<PersonalCloudPairingEdit>();
        if (choice == PersonalCloudPairingChoice.UseCloud)
        {
            await EnsureNoWaitingProviderChangesAsync(connection, cancellationToken).ConfigureAwait(false);
            await RemoveTasksNotInCloudAsync(connection, match.SameId, cancellationToken).ConfigureAwait(false);
            await ApplyStagedWorkspaceBootstrapAsync(connection, transferId, instanceId, deviceId, cancellationToken).ConfigureAwait(false);
            await RemoveEmptyFoldersNotInCloudAsync(connection, instanceId, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // A Space or project with the same name takes the cloud's ID, so its tasks don't get a second "Home".
            var folders = PersonalCloudPairingComparer.MatchFolders(
                await ReadLocalPairingFoldersAsync(connection, instanceId, "spaces", cancellationToken).ConfigureAwait(false),
                await ReadLocalPairingFoldersAsync(connection, instanceId, "projects", cancellationToken).ConfigureAwait(false),
                ReadStagedWorkspaceSnapshots(connection, transferId, pages, cancellationToken));
            await ChangeFolderIdsAsync(connection, folders, cancellationToken).ConfigureAwait(false);
            // A task matched by its Todoist or Microsoft To Do item takes the cloud task's ID, with every reference.
            await ChangeTaskIdsCoreAsync(connection, match.SameSource, cancellationToken).ConfigureAwait(false);
            var atPairing = await ReadPairingBaseAsync(connection, instanceId, deviceId, cancellationToken).ConfigureAwait(false);
            var beforeChoice = (await ReadTasksAsync(connection, cancellationToken).ConfigureAwait(false)).ToDictionary(task => task.Id, StringComparer.Ordinal);
            foreach (var id in match.SameId.Concat(match.SameSource.Values))
                if (atPairing.TryGetValue(id, out var before) && beforeChoice.TryGetValue(id, out var current) && !SameUserFacts(before, current))
                    edits.Add(new(id, before, current));
            await ApplyStagedWorkspaceBootstrapAsync(connection, transferId, instanceId, deviceId, cancellationToken).ConfigureAwait(false);
        }
        await WorkspaceExecuteAsync(connection, """
            UPDATE personal_cloud_pairing_comparison SET state='complete',transfer_id=NULL WHERE instance_id=@i AND device_id=@d;
            DELETE FROM personal_cloud_pairing_base WHERE instance_id=@i AND device_id=@d;
            """, cancellationToken, ("@i", instanceId), ("@d", deviceId)).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new(false, match.Counts, edits);
    }

    /// <summary>
    /// Spaces, and projects made in Openza, that this cloud has no record of. Projects mirrored from Todoist or
    /// Microsoft To Do are never uploaded, so they are not matched either.
    /// </summary>
    private static async Task<IReadOnlyList<PersonalCloudPairingFolder>> ReadLocalPairingFoldersAsync(SqliteConnection connection, string instanceId,
        string kind, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = kind == "spaces"
            ? "SELECT id,name,NULL,NULL FROM spaces s WHERE NOT EXISTS(SELECT 1 FROM personal_cloud_workspace_records r WHERE r.instance_id=@i AND r.kind='spaces' AND r.entity_id=s.id)"
            : "SELECT id,name,space_id,parent_id FROM projects p WHERE integration_id=@local AND NOT EXISTS(SELECT 1 FROM personal_cloud_workspace_records r WHERE r.instance_id=@i AND r.kind='projects' AND r.entity_id=p.id)";
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@local", IntegrationIds.Local);
        var result = new List<PersonalCloudPairingFolder>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            result.Add(new(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3)));
        return result;
    }

    /// <summary>Every column that holds a Space ID or a project ID.</summary>
    internal static readonly (string Table, string Column)[] SpaceIdColumns =
        [("spaces", "id"), ("projects", "space_id"), ("tasks", "space_id"), ("labels", "space_id"), ("provider_source_items", "suggested_space_id")];
    internal static readonly (string Table, string Column)[] ProjectIdColumns =
        [("projects", "id"), ("projects", "parent_id"), ("tasks", "project_id"), ("recently_deleted_tasks", "project_id"),
         ("personal_cloud_provider_intent_actions", "move_to_project_id")];

    /// <summary>Moves matched Spaces and projects to the cloud's IDs inside the caller's transaction.</summary>
    private static async Task ChangeFolderIdsAsync(SqliteConnection connection, PersonalCloudPairingFolderMatch folders, CancellationToken cancellationToken)
    {
        if (folders.Spaces.Count == 0 && folders.Projects.Count == 0) return;
        var defer = connection.CreateCommand();
        defer.CommandText = "PRAGMA defer_foreign_keys = ON";
        await defer.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        foreach (var (columns, map) in new[] { (SpaceIdColumns, folders.Spaces), (ProjectIdColumns, folders.Projects) })
            foreach (var (oldId, newId) in map)
                foreach (var (table, column) in columns)
                {
                    var update = connection.CreateCommand();
                    update.CommandText = $"UPDATE {table} SET {column}=@new WHERE {column}=@old";
                    update.Parameters.AddWithValue("@new", newId);
                    update.Parameters.AddWithValue("@old", oldId);
                    await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
    }

    /// <summary>Forgets a waiting choice after Cancel: the staged download, the comparison and the snapshot.</summary>
    public async Task ForgetPersonalCloudPairingAsync(string instanceId, string deviceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await WorkspaceExecuteAsync(connection, """
            DELETE FROM personal_cloud_workspace_bootstraps WHERE instance_id=@i AND device_id=@d;
            DELETE FROM personal_cloud_pairing_comparison WHERE instance_id=@i AND device_id=@d;
            DELETE FROM personal_cloud_pairing_base WHERE instance_id=@i AND device_id=@d;
            """, cancellationToken, ("@i", instanceId), ("@d", deviceId)).ConfigureAwait(false);
    }

    private static async Task<Dictionary<string, TaskItem>> ReadPairingBaseAsync(SqliteConnection connection, string instanceId, string deviceId,
        CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = "SELECT task_id,task_json FROM personal_cloud_pairing_base WHERE instance_id=@i AND device_id=@d";
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@d", deviceId);
        var result = new Dictionary<string, TaskItem>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            if (JsonSerializer.Deserialize<TaskItem>(reader.GetString(1)) is { } task)
                result[reader.GetString(0)] = task with { Id = reader.GetString(0) };
        return result;
    }

    /// <summary>The facts a user edits. Refresh times and revisions are not edits.</summary>
    internal static bool SameUserFacts(TaskItem first, TaskItem second) =>
        first.Title == second.Title && first.Notes == second.Notes && first.ProjectId == second.ProjectId &&
        first.SpaceId == second.SpaceId && first.ParentId == second.ParentId && first.Priority == second.Priority &&
        first.WorkflowStatus == second.WorkflowStatus && first.CompletionState == second.CompletionState &&
        first.PlannedOn == second.PlannedOn && first.PlannedAt == second.PlannedAt &&
        first.DeadlineOn == second.DeadlineOn && first.DeadlineAt == second.DeadlineAt &&
        first.RecurrenceRule == second.RecurrenceRule &&
        first.Labels.Select(label => label.Id).Order(StringComparer.Ordinal).SequenceEqual(second.Labels.Select(label => label.Id).Order(StringComparer.Ordinal));

    private static async Task EnsureNoWaitingProviderChangesAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        foreach (var table in new[] { "pending_completions", "pending_task_date_updates", "pending_task_title_updates", "failed_provider_writes" })
        {
            if (!await SqliteReadValues.TableExistsAsync(connection, table, cancellationToken).ConfigureAwait(false)) continue;
            var command = connection.CreateCommand();
            command.CommandText = $"SELECT EXISTS(SELECT 1 FROM {table} p JOIN tasks t ON t.id=p.task_id WHERE t.integration_id=@local)";
            command.Parameters.AddWithValue("@local", IntegrationIds.Local);
            if (Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0)
                throw new PersonalCloudK0ContractException("provider_changes_waiting",
                    "Some changes still wait to be sent to Todoist or Microsoft To Do. Sync that app first, then choose again.");
        }
    }

    /// <summary>
    /// Removes every task of this computer whose ID the cloud does not have, Recently deleted included.
    /// Connected offers their items again, unless the cloud already has them.
    /// </summary>
    private static async Task RemoveTasksNotInCloudAsync(SqliteConnection connection, IReadOnlySet<string> keep, CancellationToken cancellationToken)
    {
        var parameters = ("@keep", (object?)JsonSerializer.Serialize(keep));
        await WorkspaceExecuteAsync(connection, """
            CREATE TEMP TABLE IF NOT EXISTS pairing_removed(id TEXT PRIMARY KEY NOT NULL);
            DELETE FROM temp.pairing_removed;
            INSERT INTO temp.pairing_removed(id) SELECT id FROM tasks
              WHERE integration_id=@local AND id NOT IN (SELECT value FROM json_each(@keep));
            UPDATE provider_source_items SET adopted_task_id=NULL,adoption_state='not_adopted',updated_at=@now
              WHERE adopted_task_id IN (SELECT id FROM temp.pairing_removed);
            UPDATE sync_item_links SET local_task_id=NULL,updated_at=@now WHERE local_task_id IN (SELECT id FROM temp.pairing_removed);
            DELETE FROM sync_notices WHERE entity_id IN (SELECT id FROM temp.pairing_removed);
            UPDATE tasks SET parent_id=NULL WHERE parent_id IN (SELECT id FROM temp.pairing_removed)
              AND id NOT IN (SELECT id FROM temp.pairing_removed);
            DELETE FROM tasks WHERE id IN (SELECT id FROM temp.pairing_removed);
            DROP TABLE temp.pairing_removed;
            """, cancellationToken, parameters, ("@local", IntegrationIds.Local),
            ("@now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())).ConfigureAwait(false);
    }

    /// <summary>Spaces and projects that exist only here and hold no task any more are removed with the tasks.</summary>
    private static async Task RemoveEmptyFoldersNotInCloudAsync(SqliteConnection connection, string instanceId, CancellationToken cancellationToken)
    {
        for (var pass = 0; pass < 32; pass++)
        {
            var removed = connection.CreateCommand();
            removed.CommandText = """
                DELETE FROM projects WHERE integration_id=@local
                  AND id NOT IN (SELECT entity_id FROM personal_cloud_workspace_records WHERE instance_id=@i AND kind='projects')
                  AND NOT EXISTS(SELECT 1 FROM tasks t WHERE t.project_id=projects.id)
                  AND NOT EXISTS(SELECT 1 FROM projects child WHERE child.parent_id=projects.id)
                """;
            removed.Parameters.AddWithValue("@i", instanceId);
            // Projects mirrored from Todoist or Microsoft To Do are never uploaded, so the cloud has no record of them.
            removed.Parameters.AddWithValue("@local", IntegrationIds.Local);
            if (await removed.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0) break;
        }
        var spaces = connection.CreateCommand();
        spaces.CommandText = """
            DELETE FROM spaces WHERE id<>@default AND id NOT IN (SELECT entity_id FROM personal_cloud_workspace_records WHERE instance_id=@i AND kind='spaces')
              AND NOT EXISTS(SELECT 1 FROM tasks t WHERE t.space_id=spaces.id)
              AND NOT EXISTS(SELECT 1 FROM projects p WHERE p.space_id=spaces.id)
              AND NOT EXISTS(SELECT 1 FROM labels l WHERE l.space_id=spaces.id)
              AND NOT EXISTS(SELECT 1 FROM provider_source_items i WHERE i.suggested_space_id=spaces.id)
            """;
        spaces.Parameters.AddWithValue("@i", instanceId);
        spaces.Parameters.AddWithValue("@default", SpaceIds.Default);
        await spaces.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
