using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Core.Data;

/// <summary>
/// What "Replace this computer's tasks" would do. Open and completed tasks: <see cref="Kept"/> are in both places
/// and take the cloud's version, <see cref="Removed"/> go (only here, or deleted in the cloud), <see cref="Added"/>
/// come from the cloud. <see cref="RemovedFromRecentlyDeleted"/> tasks in Recently deleted here that the cloud
/// never had are removed too.
/// </summary>
public sealed record PersonalCloudReplacePreview(int TasksHere, int TasksInCloud, int Kept, int Removed, int Added,
    int RemovedFromRecentlyDeleted = 0);

/// <param name="CountsChanged">The tasks changed since <c>shown</c>. Nothing was replaced; <see cref="Preview"/>
/// holds the new counts, to show before asking again.</param>
public sealed record PersonalCloudReplaceResult(bool CountsChanged, PersonalCloudReplacePreview Preview);

/// <summary>Why this computer's tasks can't be replaced now. Nothing was changed.</summary>
/// <param name="App">For <see cref="ProviderChangesWaiting"/>: the app the changes wait for.</param>
public sealed record PersonalCloudReplaceBlocker(string Code, string? App = null)
{
    /// <summary>The first sync after pairing has not finished, or a choice for this computer's tasks is waiting.</summary>
    public const string FirstSyncNotFinished = "first_sync_not_finished";
    /// <summary>A sync conflict is open.</summary>
    public const string ConflictsOpen = "conflicts_open";
    /// <summary>Changes made here still wait to be uploaded to Personal Cloud.</summary>
    public const string ChangesWaiting = "changes_waiting";
    /// <summary>Changes made here still wait to be sent to Todoist or Microsoft To Do.</summary>
    public const string ProviderChangesWaiting = "provider_changes_waiting";
    /// <summary>The download has no task while this computer has some: never replace everything with nothing.</summary>
    public const string CloudEmpty = "cloud_empty";

    public PersonalCloudK0ContractException ToException() => new(Code, Code switch
    {
        FirstSyncNotFinished => "The first sync with Personal Cloud has not finished. Finish it first, then try again.",
        ConflictsOpen => "A sync conflict is still open. Settle it first, then try again.",
        ChangesWaiting => "Some changes on this computer have not been uploaded yet. Sync first, then try again.",
        CloudEmpty => "Your Personal Cloud has no tasks, so replacing would remove every task on this computer. Nothing was changed.",
        _ => $"Some changes still wait to be sent to {App ?? "Todoist or Microsoft To Do"}. Sync first, then try again.",
    });
}

// "Replace this computer's tasks" after pairing, from Settings or the CLI (#251, design step 10). It does what
// "Use my Personal Cloud tasks" does at pairing, and is allowed only when nothing here waits to be sent, so no
// change can be lost and the cloud never sees a change twice.
public sealed partial class SqliteTaskStore
{
    public async Task<PersonalCloudReplaceBlocker?> GetPersonalCloudReplaceBlockerAsync(string instanceId, string deviceId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ReadReplaceBlockerAsync(connection, instanceId, deviceId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Compares this computer's tasks with a complete staged download, without changing anything.</summary>
    public async Task<PersonalCloudReplacePreview> PreviewPersonalCloudReplaceAsync(string instanceId, string deviceId, string transferId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return (await CompareWithStagedAsync(connection, instanceId, deviceId, transferId, cancellationToken).ConfigureAwait(false)).Preview;
    }

    /// <summary>
    /// Replaces this computer's tasks with a complete staged download, in one transaction, after checking again
    /// that nothing waits to be sent and that the counts are the ones the user saw. The caller saves a restore
    /// point first and discards the staged download afterwards.
    /// </summary>
    public async Task<PersonalCloudReplaceResult> ReplacePersonalCloudTasksAsync(string instanceId, string deviceId, string transferId,
        PersonalCloudReplacePreview shown, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken, immediate: true).ConfigureAwait(false);
        if (await ReadReplaceBlockerAsync(connection, instanceId, deviceId, cancellationToken).ConfigureAwait(false) is { } blocker)
            throw blocker.ToException();
        var (preview, cloudKnown) = await CompareWithStagedAsync(connection, instanceId, deviceId, transferId, cancellationToken).ConfigureAwait(false);
        if (preview != shown) return new(true, preview);
        // A task the cloud knows, live or deleted, is left to the download, which keeps its rows that exist only
        // here (time entries, reminders, links). Only tasks the cloud never had are removed first.
        await RemoveTasksNotInCloudAsync(connection, cloudKnown, cancellationToken).ConfigureAwait(false);
        await ApplyStagedWorkspaceBootstrapAsync(connection, transferId, instanceId, deviceId, cancellationToken).ConfigureAwait(false);
        await RemoveEmptyFoldersNotInCloudAsync(connection, instanceId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new(false, preview);
    }

    private static async Task<(PersonalCloudReplacePreview Preview, IReadOnlySet<string> CloudKnown)> CompareWithStagedAsync(SqliteConnection connection,
        string instanceId, string deviceId, string transferId, CancellationToken cancellationToken)
    {
        var pages = await ReadStagedWorkspacePageCountAsync(connection, transferId, instanceId, deviceId, cancellationToken).ConfigureAwait(false);
        var cloudLive = new HashSet<string>(StringComparer.Ordinal);
        var cloudKnown = new HashSet<string>(StringComparer.Ordinal);
        // What the download brings back: live tasks, and deleted ones whose tombstone can still be restored.
        var incoming = new HashSet<string>(StringComparer.Ordinal);
        var records = new HashSet<string>(StringComparer.Ordinal);
        var restorable = new HashSet<string>(StringComparer.Ordinal);
        foreach (var snapshot in ReadStagedWorkspaceSnapshots(connection, transferId, pages, cancellationToken))
        {
            foreach (var task in snapshot.GetProperty("tasks").EnumerateArray())
            {
                if (task.TryGetProperty("id", out var id) && id.GetString() is { } taskId)
                {
                    cloudKnown.Add(taskId);
                    records.Add(taskId);
                    if (!task.TryGetProperty("deletedAt", out var deleted) || deleted.ValueKind == System.Text.Json.JsonValueKind.Null) { cloudLive.Add(taskId); incoming.Add(taskId); }
                }
            }
            foreach (var tombstone in snapshot.GetProperty("tombstones").EnumerateArray())
                if (tombstone.TryGetProperty("entityKind", out var kind) && kind.GetString() == "task" &&
                    tombstone.TryGetProperty("entityId", out var entity) && entity.GetString() is { } entityId)
                {
                    cloudKnown.Add(entityId);
                    if (tombstone.TryGetProperty("restorable", out var canRestore) && canRestore.ValueKind == System.Text.Json.JsonValueKind.True)
                        restorable.Add(entityId);
                }
        }
        incoming.UnionWith(records.Where(restorable.Contains));
        // Applying the download removes every task this computer got from the cloud that it doesn't bring back.
        var replica = new HashSet<string>(StringComparer.Ordinal);
        var replicaRead = connection.CreateCommand();
        replicaRead.CommandText = "SELECT entity_id FROM personal_cloud_replica_entities WHERE instance_id=@i AND product='tasks'";
        replicaRead.Parameters.AddWithValue("@i", instanceId);
        await using (var reader = await replicaRead.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                replica.Add(reader.GetString(0));
        bool Remains(string id) => incoming.Contains(id) || (cloudKnown.Contains(id) && !replica.Contains(id));
        cloudLive.ExceptWith(TombstonedIds(connection, transferId, pages, cancellationToken));
        var live = new HashSet<string>(StringComparer.Ordinal);
        var trashed = new HashSet<string>(StringComparer.Ordinal);
        var read = connection.CreateCommand();
        read.CommandText = "SELECT t.id, EXISTS(SELECT 1 FROM recently_deleted_tasks d WHERE d.task_id=t.id) FROM tasks t WHERE t.integration_id=@local";
        read.Parameters.AddWithValue("@local", IntegrationIds.Local);
        await using (var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                (reader.GetBoolean(1) ? trashed : live).Add(reader.GetString(0));
        var kept = live.Count(cloudLive.Contains);
        var preview = new PersonalCloudReplacePreview(live.Count, cloudLive.Count, kept, live.Count - kept, cloudLive.Count(id => !live.Contains(id)),
            trashed.Count(id => !Remains(id)));
        // A first sync has finished, so every task here was uploaded: an empty download is a fault, not a wish,
        // also when only tasks in Recently deleted would go.
        if (preview.TasksInCloud == 0 && preview.Removed + preview.RemovedFromRecentlyDeleted > 0) throw new PersonalCloudReplaceBlocker(PersonalCloudReplaceBlocker.CloudEmpty).ToException();
        return (preview, cloudKnown);
    }

    private static HashSet<string> TombstonedIds(SqliteConnection connection, string transferId, int pages, CancellationToken cancellationToken)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var snapshot in ReadStagedWorkspaceSnapshots(connection, transferId, pages, cancellationToken))
            foreach (var tombstone in snapshot.GetProperty("tombstones").EnumerateArray())
                if (tombstone.TryGetProperty("entityKind", out var kind) && kind.GetString() == "task" &&
                    tombstone.TryGetProperty("entityId", out var entity) && entity.GetString() is { } entityId)
                    ids.Add(entityId);
        return ids;
    }

    private async Task<PersonalCloudReplaceBlocker?> ReadReplaceBlockerAsync(SqliteConnection connection, string instanceId, string deviceId,
        CancellationToken cancellationToken)
    {
        var state = connection.CreateCommand();
        state.CommandText = """
            SELECT EXISTS(SELECT 1 FROM personal_cloud_workspace_capabilities WHERE instance_id=@i AND hydrated=1),
                   EXISTS(SELECT 1 FROM personal_cloud_initial_sync WHERE instance_id=@i AND device_id=@d AND phase<>'Complete'),
                   EXISTS(SELECT 1 FROM personal_cloud_pairing_comparison WHERE instance_id=@i AND device_id=@d AND state<>'complete'),
                   EXISTS(SELECT 1 FROM personal_cloud_task_conflicts WHERE instance_id=@i)
            """;
        state.Parameters.AddWithValue("@i", instanceId);
        state.Parameters.AddWithValue("@d", deviceId);
        await using (var reader = await state.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (!reader.GetBoolean(0) || reader.GetBoolean(1) || reader.GetBoolean(2)) return new(PersonalCloudReplaceBlocker.FirstSyncNotFinished);
            if (reader.GetBoolean(3)) return new(PersonalCloudReplaceBlocker.ConflictsOpen);
        }
        try { await EnsureNoPendingPersonalCloudIntentsAsync(connection, instanceId, cancellationToken).ConfigureAwait(false); }
        catch (PersonalCloudK0ContractException error) when (error.Code == "pending_intents") { return new(PersonalCloudReplaceBlocker.ChangesWaiting); }
        // Completions held until the cloud is updated, reopens or unlinks seen in Todoist or Microsoft To Do, and
        // cancelled Connected commands not yet queued wait to be sent too.
        foreach (var (table, filter) in new[]
        {
            ("personal_cloud_deferred_historical_completions", ""),
            ("personal_cloud_provider_observed_reopens", ""),
            ("personal_cloud_provider_command_cancellations", " AND mutation_id IS NULL"),
        })
        {
            if (!await SqliteReadValues.TableExistsAsync(connection, table, cancellationToken).ConfigureAwait(false)) continue;
            var waiting = connection.CreateCommand();
            waiting.CommandText = $"SELECT EXISTS(SELECT 1 FROM {table} WHERE instance_id=@i{filter})";
            waiting.Parameters.AddWithValue("@i", instanceId);
            if (Convert.ToInt64(await waiting.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0)
                return new(PersonalCloudReplaceBlocker.ChangesWaiting);
        }
        foreach (var table in new[] { "pending_completions", "pending_task_date_updates", "pending_task_title_updates", "failed_provider_writes" })
        {
            if (!await SqliteReadValues.TableExistsAsync(connection, table, cancellationToken).ConfigureAwait(false)) continue;
            var command = connection.CreateCommand();
            // Writes still waiting count on any task, mirrored ones included: restore refuses a copy that holds one,
            // and the copy saved before replacing must stay restorable. A failed write counts on Openza tasks only.
            command.CommandText = table == "failed_provider_writes"
                ? $"SELECT p.provider FROM {table} p JOIN tasks t ON t.id=p.task_id WHERE t.integration_id=@local LIMIT 1"
                : $"SELECT p.provider FROM {table} p LIMIT 1";
            command.Parameters.AddWithValue("@local", IntegrationIds.Local);
            if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is string provider)
                return new(PersonalCloudReplaceBlocker.ProviderChangesWaiting, IntegrationIds.DisplayName(provider));
        }
        return null;
    }
}
