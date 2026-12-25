using Openza.Tasks.Core.Data;

namespace Openza.Tasks.Core.PersonalCloud;

/// <summary>
/// "Replace this computer's tasks" after pairing (docs/design/pairing-existing-tasks.md, step 10): this computer
/// takes the Personal Cloud's tasks, as "Use my Personal Cloud tasks" does at pairing. Refused while anything here
/// waits to be sent; the refusal is a <see cref="PersonalCloudK0ContractException"/> with a
/// <see cref="PersonalCloudReplaceBlocker"/> code.
/// </summary>
public interface IPersonalCloudReplaceTasksService
{
    Task<PersonalCloudReplaceBlocker?> GetReplaceTasksBlockerAsync(CancellationToken cancellationToken = default);
    /// <summary>Downloads the cloud's tasks and counts what would change. Changes nothing.</summary>
    Task<PersonalCloudReplacePreview> PreviewReplaceTasksAsync(CancellationToken cancellationToken = default);
    /// <summary>
    /// Downloads again and, if the counts still match <paramref name="shown"/>, calls <paramref name="saveCopy"/>
    /// and replaces. The copy is made after the download, with no sync running, just before the replacement; if it
    /// throws, nothing is replaced. The caller syncs afterwards.
    /// </summary>
    Task<PersonalCloudReplaceResult> ReplaceTasksAsync(PersonalCloudReplacePreview shown, Func<CancellationToken, Task> saveCopy,
        CancellationToken cancellationToken = default);
}

public sealed partial class PersonalCloudSetupService : IPersonalCloudReplaceTasksService
{
    public async Task<PersonalCloudReplaceBlocker?> GetReplaceTasksBlockerAsync(CancellationToken cancellationToken = default)
    {
        var (current, store) = RequireReplaceTasks();
        return await store.GetPersonalCloudReplaceBlockerAsync(current.InstanceId, current.DeviceId, cancellationToken).ConfigureAwait(false);
    }

    public Task<PersonalCloudReplacePreview> PreviewReplaceTasksAsync(CancellationToken cancellationToken = default) =>
        WithStagedCloudTasksAsync((current, store, transfer, _) =>
            store.PreviewPersonalCloudReplaceAsync(current.InstanceId, current.DeviceId, transfer, cancellationToken), cancellationToken);

    public Task<PersonalCloudReplaceResult> ReplaceTasksAsync(PersonalCloudReplacePreview shown, Func<CancellationToken, Task> saveCopy,
        CancellationToken cancellationToken = default) =>
        WithStagedCloudTasksAsync(async (current, store, transfer, holdEditsAsync) =>
        {
            var now = await store.PreviewPersonalCloudReplaceAsync(current.InstanceId, current.DeviceId, transfer, cancellationToken).ConfigureAwait(false);
            if (now != shown) return new PersonalCloudReplaceResult(true, now);
            // No task edit, from this app or another one on the same tasks, may land between the copy and the
            // replacement, or it would be in neither. A change before this point is in the copy, and one that
            // changes the counts still stops the replacement.
            await holdEditsAsync().ConfigureAwait(false);
            await saveCopy(cancellationToken).ConfigureAwait(false);
            return await store.ReplacePersonalCloudTasksAsync(current.InstanceId, current.DeviceId, transfer, shown, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    private async Task<T> WithStagedCloudTasksAsync<T>(Func<PersonalCloudConnectionProfile, SqliteTaskStore, string, Func<Task>, Task<T>> use,
        CancellationToken cancellationToken)
    {
        var (current, store) = RequireReplaceTasks();
        // No sync runs meanwhile, so nothing is queued or downloaded between the check and the replacement.
        using var syncLease = PersonalCloudSyncLease.Acquire(store.DatabasePath);
        await _syncProgressGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var connectionLease = PersonalCloudConnectionLease.AcquireAuthoring(store.DatabasePath);
            try
            {
                if (await store.GetPersonalCloudReplaceBlockerAsync(current.InstanceId, current.DeviceId, cancellationToken).ConfigureAwait(false) is { } blocker)
                    throw blocker.ToException();
                var client = new PersonalCloudSyncClient(syncHttp!, deviceIdentity!, store, current);
                var transfer = await client.StageWorkspaceBaselineAsync(cancellationToken).ConfigureAwait(false);
                try { return await use(current, store, transfer, HoldEditsAsync).ConfigureAwait(false); }
                finally { await store.DiscardPersonalCloudWorkspaceBootstrapAsync(transfer, CancellationToken.None).ConfigureAwait(false); }
            }
            finally { connectionLease.Dispose(); }

            // Trades the shared lease that task edits also take for the exclusive one, waiting briefly for an edit
            // that is being saved.
            async Task HoldEditsAsync()
            {
                connectionLease.Dispose();
                for (var attempt = 0; ; attempt++)
                {
                    try { connectionLease = PersonalCloudConnectionLease.AcquireReplacement(store.DatabasePath); return; }
                    catch (PersonalCloudK0ContractException error) when (error.Code == "connection_busy" && attempt < 20)
                    {
                        await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
        }
        finally { _syncProgressGate.Release(); }
    }

    private (PersonalCloudConnectionProfile Current, SqliteTaskStore Store) RequireReplaceTasks()
    {
        var current = CurrentConnection ?? throw new PersonalCloudK0ContractException("not_connected", "Personal Cloud is not connected.");
        if (taskStore is null || syncHttp is null || deviceIdentity is null)
            throw new PersonalCloudK0ContractException("sync_unavailable", "Personal Cloud sync is not available in this build.");
        return (current, taskStore);
    }
}
