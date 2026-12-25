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
    /// Downloads again, saves a copy of this computer's tasks, replaces them with the Personal Cloud's if the counts
    /// are still the ones shown, then syncs.
    /// </summary>
    public async Task<ReplaceTasksResult> ReplaceTasksAsync(PersonalCloudReplacePreview shown, CancellationToken cancellationToken = default)
    {
        if (_personalCloudSetup is not IPersonalCloudReplaceTasksService service)
            return new(ReplaceTasksOutcome.NeedsAttention, Message: "Replacing tasks is not available in this build.");
        // Replacing removes tasks: without a saved copy it does not go ahead.
        if (_backupService.Value is not { } backupService)
            return new(ReplaceTasksOutcome.NeedsAttention, Message: "A copy of the tasks on this computer could not be saved here, so nothing was changed.");
        IsConnectingPersonalCloud = true;
        try
        {
            PersonalCloudReplaceResult result;
            try
            {
                result = await Task.Run(() => service.ReplaceTasksAsync(shown, async token =>
                {
                    try { await backupService.CreatePreReplaceBackupAsync(token); }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
                    {
                        throw new CopyNotSavedException(exception);
                    }
                }, cancellationToken), cancellationToken);
            }
            catch (CopyNotSavedException)
            {
                return new(ReplaceTasksOutcome.NeedsAttention, Message:
                    "A copy of the tasks on this computer could not be saved. Nothing was changed. Check that the disk has free space, then try again.");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new(ReplaceTasksOutcome.NeedsAttention, Message: "Stopped. Nothing was changed.");
            }
            catch (Exception exception) when (ReplaceTasksMessage(exception) is { } message) { return new(ReplaceTasksOutcome.NeedsAttention, Message: message); }
            if (result.CountsChanged) return new(ReplaceTasksOutcome.CountsChanged, result.Preview);

            // From here the tasks are replaced; nothing below may report otherwise.
            PersonalCloudStatusText = "Connected";
            PersonalCloudSummaryText = ReplacedSummary;
            try
            {
                await RefreshExternalTaskChangesAsync();
                var sync = await SyncPersonalCloudWithProgressAsync(cancellationToken);
                if (!IsPausedBy(sync) && sync.BlockedCode is not null)
                {
                    PersonalCloudStatusText = "Sync blocked";
                    PersonalCloudSummaryText = CloudSyncSummary(sync, ReplacedSummary);
                }
            }
            catch (Exception)
            {
                // Only the follow-up sync failed, and the next sync catches up.
                PersonalCloudSummaryText = ReplacedSummary;
            }
            return new(ReplaceTasksOutcome.Replaced, result.Preview);
        }
        finally
        {
            IsConnectingPersonalCloud = false;
        }
    }

    internal const string ReplacedSummary = "The tasks on this computer now match your Personal Cloud. " +
        "To get the earlier tasks back, disconnect Personal Cloud, restore \"Before replacing tasks\" in Restore backups, then pair again and choose \"Combine both\".";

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
        PersonalCloudK0ContractException { Code: "connection_busy" } =>
            "Another change to your tasks is being saved. Nothing was changed. Try again in a moment.",
        // Windows: the credential vault refused this session, so cloud operations are paused.
        InvalidOperationException { Message: Openza.Tasks.Desktop.Services.Continuity.WindowsContinuitySession.CloudAccessNotice } =>
            $"{Openza.Tasks.Desktop.Services.Continuity.WindowsContinuitySession.CloudAccessNotice} Nothing was changed.",
        PersonalCloudK0ContractException { Code: "bootstrap_changed" } =>
            "Your Personal Cloud kept changing while Openza downloaded it. Nothing was changed. Try again in a moment.",
        PersonalCloudK0ContractException { Code: "unauthorized" or "invalid_response" or "sync_incomplete" } error =>
            $"{error.Message} Nothing was changed.",
        HttpRequestException or TaskCanceledException or PersonalCloudK0ContractException =>
            "Openza could not reach your Personal Cloud. Nothing was changed. Check the connection, then try again.",
        Microsoft.Data.Sqlite.SqliteException => "Openza could not replace the tasks on this computer. Nothing was changed. Try again.",
        _ => null,
    };

    private sealed class CopyNotSavedException(Exception inner) : Exception("The restore point could not be saved.", inner);
}
