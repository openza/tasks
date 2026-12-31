using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Desktop.ViewModels;

public enum PairingChoiceOutcome { Applied, CountsChanged, NeedsAttention }

public sealed record PairingChoiceResult(PairingChoiceOutcome Outcome, PersonalCloudPairingCounts? Counts = null, string? Message = null);

// The choice a computer that already had tasks makes before its first upload (#251, design step 8).
public sealed partial class MainWindowViewModel
{
    /// <summary>The first sync stopped because the user has to choose what happens to the tasks on this computer.</summary>
    public bool HasWaitingPairingChoice => IsPersonalCloudConnected &&
        _initialSyncProgress is { Phase: PersonalCloudInitialSyncPhase.Blocked, ErrorCode: PersonalCloudSetupService.PairingChoiceRequiredCode };

    public async Task<PersonalCloudPairingComparison?> GetWaitingPairingChoiceAsync()
    {
        if (_personalCloudSetup is not IPersonalCloudPairingChoiceService service) return null;
        try { return await Task.Run(() => service.GetWaitingPairingChoiceAsync()); }
        catch (Exception exception) when (exception is PersonalCloudK0ContractException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException) { return null; }
    }

    public async Task<int> CountEditsSincePairingAsync()
    {
        if (_personalCloudSetup is not IPersonalCloudPairingChoiceService service) return 0;
        try { return await Task.Run(() => service.CountEditsSincePairingAsync()); }
        catch (Exception exception) when (exception is PersonalCloudK0ContractException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException) { return 0; }
    }

    /// <summary>
    /// Saves a copy of this computer's tasks, applies the choice, makes edits from after pairing again on top of
    /// the cloud's tasks, then starts the first upload.
    /// </summary>
    public async Task<PairingChoiceResult> ApplyPairingChoiceAsync(PersonalCloudPairingChoice choice, PersonalCloudPairingCounts shown,
        CancellationToken cancellationToken = default)
    {
        if (_personalCloudSetup is not IPersonalCloudPairingChoiceService service)
            return new(PairingChoiceOutcome.NeedsAttention, Message: "This choice is not available in this build. Nothing was changed.");
        IsConnectingPersonalCloud = true;
        try
        {
            if (_backupService.Value is { } backupService)
            {
                try { await Task.Run(() => backupService.CreatePrePairingChoiceBackupAsync(cancellationToken), cancellationToken); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
                {
                    return new(PairingChoiceOutcome.NeedsAttention, Message:
                        "A copy of the tasks on this computer could not be saved. Nothing was changed. Check that the disk has free space, then try again.");
                }
            }
            PersonalCloudPairingChoiceResult result;
            try { result = await Task.Run(() => service.ApplyPairingChoiceAsync(choice, shown, cancellationToken), cancellationToken); }
            catch (PersonalCloudK0ContractException exception) when (exception.Code == "provider_changes_waiting")
            {
                return new(PairingChoiceOutcome.NeedsAttention, Message:
                    "Some changes on this computer still wait to be sent to Todoist or Microsoft To Do. Sync them first, then choose again. Nothing was changed.");
            }
            if (result.CountsChanged) return new(PairingChoiceOutcome.CountsChanged, result.Counts);

            if (result.Edits.Count > 0)
                await Task.Run(() => _taskService.ApplyEditsMadeBeforePairingChoiceAsync(result.Edits, cancellationToken), cancellationToken);
            await RefreshExternalTaskChangesAsync();
            OnPropertyChanged(nameof(HasWaitingPairingChoice));
            PersonalCloudStatusText = "Initial sync";
            PersonalCloudSummaryText = "Your choice is saved. Your tasks are now syncing.";
            var sync = await SyncPersonalCloudWithProgressAsync(cancellationToken);
            if (!IsPausedBy(sync))
            {
                PersonalCloudStatusText = sync.BlockedCode is null ? "Connected" : "Sync blocked";
                PersonalCloudSummaryText = CloudSyncSummary(sync, "This computer is connected and in sync.");
            }
            return new(PairingChoiceOutcome.Applied);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(PairingChoiceOutcome.NeedsAttention, Message: "Stopped. Choose again to continue.");
        }
        catch (Exception exception) when (exception is PersonalCloudK0ContractException or HttpRequestException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            // The choice itself is one transaction. If it was saved, only the first upload failed, and Sync retries it.
            if (!HasWaitingPairingChoice && await GetWaitingPairingChoiceAsync() is null)
            {
                PersonalCloudStatusText = "Sync interrupted";
                PersonalCloudSummaryText = "Your choice is saved. The first upload stopped; choose Retry Sync to continue.";
                return new(PairingChoiceOutcome.Applied);
            }
            return new(PairingChoiceOutcome.NeedsAttention, Message: "Openza could not apply your choice. Nothing was changed. Try again.");
        }
        finally
        {
            IsConnectingPersonalCloud = false;
            OnPropertyChanged(nameof(HasWaitingPairingChoice));
        }
    }

    /// <summary>Unpairs this computer. Its tasks stay as they are and nothing was uploaded.</summary>
    public async Task<string?> CancelPairingAsync(CancellationToken cancellationToken = default)
    {
        if (_personalCloudSetup is not IPersonalCloudPairingChoiceService service) return "This choice is not available in this build.";
        IsConnectingPersonalCloud = true;
        try
        {
            await Task.Run(() => service.CancelPairingAsync(cancellationToken), cancellationToken);
            SetDisconnected("Pairing was cancelled. The tasks on this computer stay as they are, and nothing was uploaded.");
            await EndSetupChecklistAsync();
            return null;
        }
        catch (Exception exception) when (exception is PersonalCloudK0ContractException or HttpRequestException or IOException or OperationCanceledException)
        {
            return "Openza could not reach your Personal Cloud to unpair this computer. Nothing was uploaded. Check the connection, then cancel again.";
        }
        finally
        {
            IsConnectingPersonalCloud = false;
            OnPropertyChanged(nameof(HasWaitingPairingChoice));
        }
    }
}
