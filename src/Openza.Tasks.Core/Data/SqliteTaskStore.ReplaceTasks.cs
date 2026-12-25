using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Core.Data;

/// <summary>
/// What "Replace this computer's tasks" would do: <see cref="Removed"/> tasks that are only here go,
/// <see cref="Added"/> tasks that are only in Personal Cloud come, and <see cref="Kept"/> tasks in both
/// places take the cloud's version. Counts cover open and completed tasks, not deleted ones.
/// </summary>
public sealed record PersonalCloudReplacePreview(int TasksHere, int TasksInCloud, int Kept, int Removed, int Added)
{
    internal static PersonalCloudReplacePreview From(PersonalCloudPairingCounts counts) =>
        new(counts.LocalTasks, counts.CloudTasks, counts.SameId, counts.LocalTasks - counts.SameId, counts.CloudTasks - counts.SameId);
}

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
        return EnsureCloudHasTasks(PersonalCloudReplacePreview.From(
            await CompareWithStagedAsync(connection, instanceId, deviceId, transferId, cancellationToken).ConfigureAwait(false)));
    }

    // A first sync has finished, so every task here was uploaded: an empty download is a fault, not a wish.
    private static PersonalCloudReplacePreview EnsureCloudHasTasks(PersonalCloudReplacePreview preview) =>
        preview.TasksInCloud == 0 && preview.TasksHere > 0 ? throw new PersonalCloudReplaceBlocker(PersonalCloudReplaceBlocker.CloudEmpty).ToException() : preview;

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
        var match = await MatchWithStagedAsync(connection, instanceId, deviceId, transferId, cancellationToken).ConfigureAwait(false);
        var preview = EnsureCloudHasTasks(PersonalCloudReplacePreview.From(match.Counts));
        if (preview != shown) return new(true, preview);
        await RemoveTasksNotInCloudAsync(connection, match.SameId, cancellationToken).ConfigureAwait(false);
        await ApplyStagedWorkspaceBootstrapAsync(connection, transferId, instanceId, deviceId, cancellationToken).ConfigureAwait(false);
        await RemoveEmptyFoldersNotInCloudAsync(connection, instanceId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new(false, preview);
    }

    private async Task<PersonalCloudPairingCounts> CompareWithStagedAsync(SqliteConnection connection, string instanceId, string deviceId,
        string transferId, CancellationToken cancellationToken) =>
        (await MatchWithStagedAsync(connection, instanceId, deviceId, transferId, cancellationToken).ConfigureAwait(false)).Counts;

    private async Task<PersonalCloudPairingMatch> MatchWithStagedAsync(SqliteConnection connection, string instanceId, string deviceId,
        string transferId, CancellationToken cancellationToken)
    {
        var pages = await ReadStagedWorkspacePageCountAsync(connection, transferId, instanceId, deviceId, cancellationToken).ConfigureAwait(false);
        var local = (await ReadTasksAsync(connection, cancellationToken).ConfigureAwait(false))
            .Where(task => task.IntegrationId == IntegrationIds.Local).ToList();
        return PersonalCloudPairingComparer.Match(local, ReadStagedWorkspaceSnapshots(connection, transferId, pages, cancellationToken), DateTimeOffset.UtcNow);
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
        foreach (var table in new[] { "pending_completions", "pending_task_date_updates", "pending_task_title_updates", "failed_provider_writes" })
        {
            if (!await SqliteReadValues.TableExistsAsync(connection, table, cancellationToken).ConfigureAwait(false)) continue;
            var command = connection.CreateCommand();
            command.CommandText = $"SELECT p.provider FROM {table} p JOIN tasks t ON t.id=p.task_id WHERE t.integration_id=@local LIMIT 1";
            command.Parameters.AddWithValue("@local", IntegrationIds.Local);
            if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is string provider)
                return new(PersonalCloudReplaceBlocker.ProviderChangesWaiting, IntegrationIds.DisplayName(provider));
        }
        return null;
    }
}
