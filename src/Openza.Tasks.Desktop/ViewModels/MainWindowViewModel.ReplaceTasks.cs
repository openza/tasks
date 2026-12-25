using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Desktop.ViewModels;

public enum ReplaceTasksOutcome { Ready, Replaced, CountsChanged, NeedsAttention }

/// <param name="Preview">For Ready and CountsChanged: what replacing would do.</param>
/// <param name="Message">For NeedsAttention: why nothing was changed and what to do.</param>
public sealed record ReplaceTasksResult(ReplaceTasksOutcome Outcome, PersonalCloudReplacePreview? Preview = null, string? Message = null);

// "Replace this computer's tasks" from Manage Personal Cloud (#251, design step 10).
public sealed partial class MainWindowViewModel
{
    /// <summary>Downloads the Personal Cloud's tasks and counts what replacing would change. Changes nothing.</summary>
    public async Task<ReplaceTasksResult> CheckReplaceTasksAsync(CancellationToken cancellationToken = default)
    {
        if (_personalCloudSetup is not IPersonalCloudReplaceTasksService service)
            return new(ReplaceTasksOutcome.NeedsAttention, Message: "Replacing tasks is not available in this build.");
        try { return new(ReplaceTasksOutcome.Ready, await Task.Run(() => service.PreviewReplaceTasksAsync(cancellationToken), cancellationToken)); }
        catch (Exception exception) when (ReplaceTasksMessage(exception) is { } message) { return new(ReplaceTasksOutcome.NeedsAttention, Message: message); }
    }

    /// <summary>
    /// Saves a copy of this computer's tasks, replaces them with the Personal Cloud's if the counts are still the
    /// ones shown, then syncs.
    /// </summary>
    public async Task<ReplaceTasksResult> ReplaceTasksAsync(PersonalCloudReplacePreview shown, CancellationToken cancellationToken = default)
    {
        if (_personalCloudSetup is not IPersonalCloudReplaceTasksService service)
            return new(ReplaceTasksOutcome.NeedsAttention, Message: "Replacing tasks is not available in this build.");
        IsConnectingPersonalCloud = true;
        try
        {
            // Replacing removes tasks: without a saved copy it does not go ahead.
            if (_backupService.Value is not { } backupService)
                return new(ReplaceTasksOutcome.NeedsAttention, Message:
                    "A copy of the tasks on this computer could not be saved here, so nothing was changed.");
            {
                try { await Task.Run(() => backupService.CreatePreReplaceBackupAsync(cancellationToken), cancellationToken); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
                {
                    return new(ReplaceTasksOutcome.NeedsAttention, Message:
                        "A copy of the tasks on this computer could not be saved. Nothing was changed. Check that the disk has free space, then try again.");
                }
            }
            PersonalCloudReplaceResult result;
            try { result = await Task.Run(() => service.ReplaceTasksAsync(shown, cancellationToken), cancellationToken); }
            catch (Exception exception) when (ReplaceTasksMessage(exception) is { } message) { return new(ReplaceTasksOutcome.NeedsAttention, Message: message); }
            if (result.CountsChanged) return new(ReplaceTasksOutcome.CountsChanged, result.Preview);

            await RefreshExternalTaskChangesAsync();
            PersonalCloudStatusText = "Connected";
            PersonalCloudSummaryText = "The tasks on this computer now match your Personal Cloud. A copy of the earlier tasks is in Restore backups.";
            try
            {
                var sync = await SyncPersonalCloudWithProgressAsync(cancellationToken);
                if (!IsPausedBy(sync) && sync.BlockedCode is not null)
                {
                    PersonalCloudStatusText = "Sync blocked";
                    PersonalCloudSummaryText = CloudSyncSummary(sync, PersonalCloudSummaryText);
                }
            }
            catch (Exception exception) when (exception is PersonalCloudK0ContractException or HttpRequestException or IOException)
            {
                // The tasks are replaced. Only the follow-up sync failed, and the next sync catches up.
            }
            return new(ReplaceTasksOutcome.Replaced, result.Preview);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(ReplaceTasksOutcome.NeedsAttention, Message: "Stopped. Nothing was changed.");
        }
        finally
        {
            IsConnectingPersonalCloud = false;
        }
    }

    private static string? ReplaceTasksMessage(Exception exception) => exception switch
    {
        PersonalCloudK0ContractException { Code: PersonalCloudReplaceBlocker.FirstSyncNotFinished } =>
            "The first sync with Personal Cloud hasn't finished yet. Let it finish, then try again.",
        PersonalCloudK0ContractException { Code: PersonalCloudReplaceBlocker.ConflictsOpen } =>
            "A sync conflict is still open. Settle it on the Sync page first, then try again.",
        PersonalCloudK0ContractException { Code: PersonalCloudReplaceBlocker.ChangesWaiting } =>
            "Some changes on this computer haven't been uploaded to Personal Cloud yet. Sync first, then try again.",
        PersonalCloudK0ContractException { Code: PersonalCloudReplaceBlocker.ProviderChangesWaiting or PersonalCloudReplaceBlocker.CloudEmpty } error => error.Message,
        PersonalCloudK0ContractException { Code: "upgrade_required" } =>
            "Your Personal Cloud needs an update first. Choose Update in Manage Personal Cloud, then try again.",
        PersonalCloudK0ContractException { Code: "sync_busy" } => "A sync is running. Wait for it to finish, then try again.",
        PersonalCloudK0ContractException or HttpRequestException or IOException or TaskCanceledException =>
            "Openza could not reach your Personal Cloud. Nothing was changed. Check the connection, then try again.",
        Microsoft.Data.Sqlite.SqliteException => "Openza could not replace the tasks on this computer. Nothing was changed. Try again.",
        _ => null,
    };
}
