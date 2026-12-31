using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Application.Sync;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Desktop.Services.Continuity;

namespace Openza.Tasks.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    public System.Collections.ObjectModel.ObservableCollection<PersonalCloudTaskConflict> PersonalCloudTaskConflicts { get; } = [];
    public bool HasPersonalCloudTaskConflicts => PersonalCloudTaskConflicts.Count > 0;

    public SyncAfterEditTrigger EditSync { get; } = new();

    public async Task<long> GetNewestPendingPersonalCloudChangeAsync() =>
        _store is Openza.Tasks.Core.Data.SqliteTaskStore store && _personalCloudSetup?.CurrentConnection is { } current
            ? await store.GetNewestPendingPersonalCloudSequenceAsync(current.InstanceId, current.DeviceId)
            : 0;
    private static string TaskConflictSummary(int count, bool canSync = true) => $"{count} task(s) have conflicting edits. Choose a version in Settings → Personal Cloud → Sync conflicts." + (canSync ? " Other changes can still sync." : "");
    private string? _personalCloudBlockedCode;
    private string CurrentTaskConflictSummary(int count) =>
        _personalCloudBlockedCode == PersonalCloudSyncResult.ProjectMoveConflictCode
            ? PersonalCloudSyncResult.ProjectMoveConflictMessage + ". " + TaskConflictSummary(count, false) :
        _personalCloudBlockedCode == PersonalCloudSyncResult.LabelSpacesUpgradeCode
            ? PersonalCloudSyncResult.LabelSpacesUpgradeMessage + ". " + TaskConflictSummary(count) :
        _personalCloudBlockedCode == PersonalCloudSyncResult.ProjectMoveUpgradeCode
            ? PersonalCloudSyncResult.ProjectMoveUpgradeMessage + ". " + TaskConflictSummary(count) :
        _personalCloudBlockedCode == PersonalCloudSyncResult.TaskLinkWaitingCode
            ? PersonalCloudSyncResult.TaskLinkWaitingMessage + ". " + TaskConflictSummary(count) :
        _personalCloudBlockedCode == PersonalCloudSyncResult.BulkTaskEditsUpgradeCode
            ? PersonalCloudSyncResult.BulkTaskEditsUpgradeMessage + ". " + TaskConflictSummary(count) :
        _personalCloudBlockedCode is { } code ? $"Personal Cloud sync blocked ({code}). " + TaskConflictSummary(count, false) :
        _initialSyncProgress is { IsComplete: false } progress ? progress.Summary + " " + TaskConflictSummary(count, false) : TaskConflictSummary(count);
    private static string CloudSyncSummary(PersonalCloudSyncResult result, string success)
    {
        var summary = result.BlockedCode == PersonalCloudSetupService.PairingChoiceRequiredCode ?
                "This computer already has tasks. Nothing is uploaded until you choose what happens to them." :
            result.BlockedCode == PersonalCloudSyncResult.LabelSpacesUpgradeCode ? PersonalCloudSyncResult.LabelSpacesUpgradeMessage :
            result.BlockedCode == PersonalCloudSyncResult.ProjectMoveUpgradeCode ? PersonalCloudSyncResult.ProjectMoveUpgradeMessage :
            result.BlockedCode == PersonalCloudSyncResult.BulkTaskEditsUpgradeCode ? PersonalCloudSyncResult.BulkTaskEditsUpgradeMessage :
            result.BlockedCode == PersonalCloudSyncResult.TaskLinkWaitingCode ? PersonalCloudSyncResult.TaskLinkWaitingMessage :
            result.BlockedCode == PersonalCloudSyncResult.ProjectMoveConflictCode ? PersonalCloudSyncResult.ProjectMoveConflictMessage :
            result.BlockedCode is { } code ? $"Personal Cloud sync blocked ({code}). Pending edits are preserved." :
            result.InitialSyncProgress is { IsComplete: false } progress ? progress.Summary : success;
        return result.TaskConflictCount > 0 ? summary + " " + TaskConflictSummary(result.TaskConflictCount, (result.BlockedCode is null || result.CanContinueOtherWork) && result.InitialSyncProgress is not { IsComplete: false }) : summary;
    }
    private bool _isResolvingPersonalCloudTaskConflict;
    public bool CanResolvePersonalCloudTaskConflicts => !_isResolvingPersonalCloudTaskConflict;

    /// <param name="onlyIfChanged">For background reads: with the same conflicts, leave a message about the user's last choice in place.</param>
    public async Task RefreshPersonalCloudTaskConflictsAsync(bool onlyIfChanged = false)
    {
        var conflicts = await Task.Run(() => _taskService.ListPersonalCloudTaskConflictsAsync());
        if (onlyIfChanged && conflicts.Count == PersonalCloudTaskConflicts.Count &&
            conflicts.Zip(PersonalCloudTaskConflicts).All(pair => IsSameConflict(pair.First, pair.Second))) return;
        var hadConflicts = HasPersonalCloudTaskConflicts;
        UpdateInPlace(PersonalCloudTaskConflicts, conflicts, IsSameConflict);
        OnPropertyChanged(nameof(HasPersonalCloudTaskConflicts));
        RebuildSyncProblems();
        OnPropertyChanged(nameof(PersonalCloudStatusText));
        if (conflicts.Count > 0) PersonalCloudSummaryText = CurrentTaskConflictSummary(conflicts.Count);
        else if (hadConflicts && IsPersonalCloudConnected)
            PersonalCloudSummaryText = "This computer is connected. Sync can continue.";
        // A pause keeps its own explanation, with the conflicts after it.
        if (onlyIfChanged && IsPersonalCloudPaused) ShowDispatchPause(_cloudDispatchStatus!);
        await RefreshHeldForConnectedAppsAsync();
    }

    private string? _tasksHeldForConnectedAppsText;
    public bool HasTasksHeldForConnectedApps => _tasksHeldForConnectedAppsText is not null;
    public string TasksHeldForConnectedAppsText => _tasksHeldForConnectedAppsText ?? string.Empty;

    public async Task RefreshHeldForConnectedAppsAsync()
    {
        var text = await Task.Run(() => _taskService.DescribeTasksHeldForConnectedAppsAsync());
        if (text == _tasksHeldForConnectedAppsText) return;
        _tasksHeldForConnectedAppsText = text;
        OnPropertyChanged(nameof(HasTasksHeldForConnectedApps));
        OnPropertyChanged(nameof(TasksHeldForConnectedAppsText));
    }

    /// <summary>Unchanged entries stay in place, so a refresh does not take focus or a click away from a choice.</summary>
    private static void UpdateInPlace<T>(System.Collections.ObjectModel.ObservableCollection<T> shown, IReadOnlyList<T> latest,
        Func<T, T, bool>? same = null)
    {
        same ??= EqualityComparer<T>.Default.Equals;
        for (var index = shown.Count - 1; index >= 0; index--)
            if (!latest.Any(item => same(item, shown[index]))) shown.RemoveAt(index);
        for (var index = 0; index < latest.Count; index++)
            if (index >= shown.Count || !same(latest[index], shown[index])) shown.Insert(index, latest[index]);
        while (shown.Count > latest.Count) shown.RemoveAt(latest.Count);
    }

    /// <summary>Reads every list on the Sync page again, for example after another program changed the data.</summary>
    public async Task RefreshSyncPageAsync()
    {
        await RefreshFailedProviderWritesAsync();
        await RefreshMissingProviderTasksAsync();
        await RefreshSyncChangeNoticesAsync();
        await RefreshShownProviderRequestsAsync();
        await RefreshHeldForConnectedAppsAsync();
    }

    private static bool IsSameConflict(PersonalCloudTaskConflict left, PersonalCloudTaskConflict right) =>
        left with { Fields = right.Fields } == right && left.Fields.SequenceEqual(right.Fields);

    public async Task ResolvePersonalCloudTaskConflictAsync(string taskId, bool keepDesktop, string? revisionToken = null)
    {
        if (_isResolvingPersonalCloudTaskConflict) return;
        _isResolvingPersonalCloudTaskConflict = true;
        OnPropertyChanged(nameof(CanResolvePersonalCloudTaskConflicts));
        try
        {
            revisionToken ??= PersonalCloudTaskConflicts.FirstOrDefault(c => c.TaskId == taskId)?.RevisionToken ?? string.Empty;
            await _syncGate.WaitAsync();
            try
            {
                await _taskService.ResolvePersonalCloudTaskConflictAsync(taskId, keepDesktop, revisionToken);
                await RefreshPersonalCloudTaskConflictsAsync();
            }
            catch (PersonalCloudK0ContractException exception) when (exception.Code == "conflict_changed")
            {
                await RefreshPersonalCloudTaskConflictsAsync();
                PersonalCloudSummaryText = exception.Message;
                return;
            }
            catch (Exception exception) { ShowCloudProblem(exception, "Couldn't save that choice."); return; }
            finally { _syncGate.Release(); }
            await RunTodoistSyncAsync();
        }
        finally
        {
            _isResolvingPersonalCloudTaskConflict = false;
            OnPropertyChanged(nameof(CanResolvePersonalCloudTaskConflicts));
        }
    }
    private PersonalCloudInitialSyncProgress? _initialSyncProgress;
    private bool _isManagingPersonalCloud;
    private bool _isPairingInitialSync;
    public bool IsPairingInitialSync
    {
        get => _isPairingInitialSync;
        private set
        {
            if (!SetProperty(ref _isPairingInitialSync, value)) return;
            OnPropertyChanged(nameof(PersonalCloudPairActionText));
            OnPropertyChanged(nameof(PersonalCloudPairTitle));
        }
    }
    public string PersonalCloudPairActionText => IsConnectingPersonalCloud ? IsPairingInitialSync ? "Syncing…" : "Connecting…" : "Connect this computer";
    public string PersonalCloudPairTitle => IsPairingInitialSync ? "This computer is connected" : "Connect this computer";
    public PersonalCloudInitialSyncProgress? InitialSyncProgress => _initialSyncProgress;
    public string InitialSyncSummary => _cloudDispatchStatus is { IsPaused: true } pause ? DescribePause(pause) : _initialSyncProgress?.Summary ?? string.Empty;
    public bool HasInitialSyncProgress => IsPersonalCloudConnected && _initialSyncProgress is not null;
    public bool HasActiveInitialSyncProgress => HasInitialSyncProgress && _initialSyncProgress is { IsComplete: false };
    private PersonalCloudDispatchStatus? _cloudDispatchStatus;
    public bool IsPersonalCloudPaused => IsPersonalCloudConnected && _cloudDispatchStatus is { IsPaused: true };
    public bool CanRetryInitialSync => HasInitialSyncProgress && !HasWaitingPairingChoice && _initialSyncProgress is { IsComplete: false } && !IsSyncing && !IsConnectingPersonalCloud && _cloudDispatchStatus is not { BlocksReads: true };

    internal static string DescribePause(PersonalCloudDispatchStatus pause, DateTimeOffset? now = null)
    {
        if (!pause.IsDurable) return "Openza couldn't save its sync progress, so Personal Cloud sync is paused. It tries again shortly. Your changes are safe.";
        if (pause.Code == "local_operation_budget_exceeded")
            return "One change is too big for a day's Personal Cloud limit, so sending is paused. Your changes are safe.";
        var when = "shortly";
        if ((pause.CloudResetAt ?? pause.ResumeAt) is { } resume)
        {
            var local = resume.ToLocalTime();
            var days = (local.Date - (now ?? DateTimeOffset.Now).ToLocalTime().Date).Days;
            when = days <= 0 ? $"at {local:t}" : days == 1 ? $"tomorrow at {local:t}" : $"on {local:d MMMM} at {local:t}";
        }
        return pause.Code is "daily_quota_exceeded" or "local_budget_exceeded"
            ? $"Personal Cloud has reached today's limit. It carries on by itself {when}. Your changes are safe."
            : $"Personal Cloud couldn't be reached. Openza tries again {when}. Your changes are safe.";
    }

    private void ShowCloudProblem(Exception exception, string fallback)
    {
        var error = PlainError.From(exception, fallback);
        PersonalCloudSummaryText = error.Text;
        PersonalCloudSummaryDetail = error.Detail;
    }

    private string? _personalCloudSummaryDetail;
    public string? PersonalCloudSummaryDetail { get => _personalCloudSummaryDetail; private set => SetProperty(ref _personalCloudSummaryDetail, value); }

    private void ShowDispatchPause(PersonalCloudDispatchStatus pause)
    {
        _cloudDispatchStatus = pause;
        OnPropertyChanged(nameof(IsPersonalCloudPaused));
        OnPropertyChanged(nameof(CanRetryInitialSync));
        OnPropertyChanged(nameof(InitialSyncSummary));
        PersonalCloudStatusText = pause.BlocksReads ? "Paused" : "Uploads paused";
        PersonalCloudSummaryText = DescribePause(pause) + (pause.CatchupTelemetryUnknown
            ? " Large changes from the web wait until Openza can confirm them." : "") +
            (HasPersonalCloudTaskConflicts ? " " + TaskConflictSummary(PersonalCloudTaskConflicts.Count, false) : "");
        PersonalCloudSummaryDetail = pause.Summary;
    }

    private void ApplyInitialSyncProgress(PersonalCloudInitialSyncProgress progress)
    {
        if (Avalonia.Application.Current is not null && !Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() => ApplyInitialSyncProgress(progress));
            return;
        }
        if (_personalCloudSetup?.CurrentConnection is not { } current || current.InstanceId != progress.InstanceId || current.DeviceId != progress.DeviceId) return;
        if (_initialSyncProgress is { IsComplete: true } completed && completed.InstanceId == progress.InstanceId && completed.DeviceId == progress.DeviceId && !progress.IsComplete) return;
        var completedAgain = _initialSyncProgress is { IsComplete: true } previous && progress.IsComplete &&
            previous.InstanceId == progress.InstanceId && previous.DeviceId == progress.DeviceId;
        _initialSyncProgress = progress;
        OnPropertyChanged(nameof(InitialSyncProgress));
        OnPropertyChanged(nameof(InitialSyncSummary));
        OnPropertyChanged(nameof(HasInitialSyncProgress));
        OnPropertyChanged(nameof(HasActiveInitialSyncProgress));
        OnPropertyChanged(nameof(CanRetryInitialSync));
        OnPropertyChanged(nameof(HasWaitingPairingChoice));
        // Background sync still updates its banner, but must not replace a backup
        // prompt/result or repeat a completed initial upload over a management result.
        if (_isManagingPersonalCloud || completedAgain || IsPersonalCloudPaused) return;
        PersonalCloudSummaryText = progress.Summary;
        PersonalCloudStatusText = progress.Phase switch
        {
            PersonalCloudInitialSyncPhase.Complete => "Connected",
            PersonalCloudInitialSyncPhase.Blocked when progress.ErrorCode == PersonalCloudSetupService.TaskConflictsOpenCode => "Conflicts to settle",
            PersonalCloudInitialSyncPhase.Blocked => "Sync blocked",
            PersonalCloudInitialSyncPhase.Interrupted => "Sync interrupted",
            _ => "First sync",
        };
    }

    private async Task RefreshInitialSyncProgressAsync()
    {
        await RefreshInitialSyncProgressCoreAsync();
        await RefreshCloudBacklogAsync();
    }

    private async Task RefreshInitialSyncProgressCoreAsync()
    {
        await RefreshPersonalCloudTaskConflictsAsync();
        if (SessionCloudNotice is { } notice)
        {
            PersonalCloudStatusText = "Paused";
            PersonalCloudSummaryText = notice;
            return;
        }
        var wasPaused = IsPersonalCloudPaused;
        var pauseCode = _cloudDispatchStatus?.Code;
        _cloudDispatchStatus = _personalCloudSetup is IPersonalCloudDispatchStatusService dispatch
            ? await Task.Run(() => dispatch.GetDispatchStatusAsync()) : null;
        OnPropertyChanged(nameof(IsPersonalCloudPaused));
        OnPropertyChanged(nameof(CanRetryInitialSync));
        OnPropertyChanged(nameof(InitialSyncSummary));
        if (_cloudDispatchStatus is { IsPaused: true } pause)
        {
            if (_personalCloudSetup is IPersonalCloudInitialSyncProgressService pausedProgressService &&
                await Task.Run(() => pausedProgressService.GetInitialSyncProgressAsync()) is { } pausedProgress)
                ApplyInitialSyncProgress(pausedProgress);
            ShowDispatchPause(pause);
            return;
        }
        if (wasPaused && IsPersonalCloudConnected)
        {
            // The pause was the reason; after it ends the next step is an ordinary Sync.
            if (_personalCloudBlockedCode == pauseCode) _personalCloudBlockedCode = null;
            PersonalCloudStatusText = "Connected";
            PersonalCloudSummaryText = "This computer is connected. Sync can continue.";
        }
        if (_personalCloudSetup is IPersonalCloudInitialSyncProgressService service)
        {
            if (await Task.Run(() => service.GetInitialSyncProgressAsync()) is { } progress) ApplyInitialSyncProgress(progress);
            else if (IsPersonalCloudConnected)
                PersonalCloudSummaryText = "This computer is connected. Initial sync progress is unavailable for this connection.";
        }
        if (_cloudDispatchStatus is { CatchupTelemetryUnknown: true })
            PersonalCloudSummaryText = "Current catch-up status could not be saved or confirmed. Backlog uploads are held; downloads and local work remain available within cloud limits. Retry Sync after restoring local storage or connectivity.";
        else if (HasPersonalCloudTaskConflicts) PersonalCloudSummaryText = CurrentTaskConflictSummary(PersonalCloudTaskConflicts.Count);
    }

    private async Task<PersonalCloudSyncResult> SyncPersonalCloudWithProgressAsync(CancellationToken cancellationToken = default,
        PersonalCloudDrainLimit? limit = null)
    {
        try
        {
            var result = limit is null ? await _personalCloudSetup!.SyncAsync(cancellationToken)
                : await _personalCloudSetup!.SyncAsync(limit, cancellationToken);
            await RefreshExternalTaskChangesAsync();
            // A pull can bring tasks that Connected listed before; its counts and notices must not keep offering them.
            if (_hasReadConnectedTasks) await LoadConnectedTasksCoreAsync();
            await RefreshPersonalCloudSyncResultAsync(result);
            return result;
        }
        catch (PersonalCloudK0ContractException exception) when (exception.DispatchStatus is not null)
        {
            await RefreshInitialSyncProgressAsync();
            throw;
        }
        catch (PersonalCloudK0ContractException exception) when (exception.Code == "desktop_update_required")
        {
            PersonalCloudStatusText = "Update Openza Desktop";
            PersonalCloudSummaryText = exception.Message;
            throw;
        }
    }
    /// <summary>The pause message already names the limit, the waiting changes and when uploads resume.</summary>
    private bool IsPausedBy(PersonalCloudSyncResult result) => IsPersonalCloudPaused && result.BlockedCode == _cloudDispatchStatus?.Code;

    private async Task RefreshPersonalCloudSyncResultAsync(PersonalCloudSyncResult? result)
    {
        var writesWereDeferred = _personalCloudBlockedCode is PersonalCloudSyncResult.LabelSpacesUpgradeCode or PersonalCloudSyncResult.ProjectMoveUpgradeCode or PersonalCloudSyncResult.BulkTaskEditsUpgradeCode or PersonalCloudSyncResult.TaskLinkWaitingCode;
        if (result is not null)
        {
            _personalCloudBlockedCode = result.BlockedCode;
            if (result.InitialSyncProgress is { } progress) ApplyInitialSyncProgress(progress);
        }
        await RefreshInitialSyncProgressAsync();
        if (result?.BlockedCode is not null && !IsPausedBy(result))
        {
            PersonalCloudStatusText = "Sync blocked";
            PersonalCloudSummaryText = CloudSyncSummary(result, string.Empty);
        }
        else if (result is not null && PersonalCloudStatusText == "Sync blocked")
        {
            PersonalCloudStatusText = "Connected";
            if (writesWereDeferred && !HasPersonalCloudTaskConflicts && _initialSyncProgress is not { IsComplete: false })
                PersonalCloudSummaryText = "This computer is connected. Sync can continue.";
        }
    }
    public System.Collections.ObjectModel.ObservableCollection<Openza.Tasks.Core.Data.PersonalCloudProviderRequestStatus> ProviderRequests { get; } = [];
    public System.Collections.ObjectModel.ObservableCollection<FailedProviderWrite> FailedProviderWrites { get; } = [];
    public bool HasFailedProviderWrites => FailedProviderWrites.Count > 0;

    public async Task RefreshFailedProviderWritesAsync()
    {
        var items = await Task.Run(() => new ProviderWriteFailureApplicationService(_store).ListAsync());
        UpdateInPlace(FailedProviderWrites, items);
        OnPropertyChanged(nameof(HasFailedProviderWrites));
    }

    public async Task DiscardFailedProviderWriteAsync(string id)
    {
        if (!await _syncGate.WaitAsync(0)) return;
        IsSyncing = true;
        try
        {
            if (!await new ProviderWriteFailureApplicationService(_store).DiscardAsync(id)) return;
            await RefreshFailedProviderWritesAsync();
            StatusMessage = "Change discarded.";
        }
        catch (Exception exception) { ReportProblem(exception, "That didn't work. Try again."); }
        finally { IsSyncing = false; _syncGate.Release(); }
    }

    public System.Collections.ObjectModel.ObservableCollection<Openza.Tasks.Core.Data.MissingProviderTask> MissingProviderTasks { get; } = [];
    public bool HasMissingProviderTasks => MissingProviderTasks.Count > 0;

    public async Task RefreshMissingProviderTasksAsync()
    {
        if (_store is not Openza.Tasks.Core.Data.SqliteTaskStore store) return;
        var items = await Task.Run(() => store.GetMissingProviderTasksAsync());
        UpdateInPlace(MissingProviderTasks, items);
        OnPropertyChanged(nameof(HasMissingProviderTasks));
    }

    public System.Collections.ObjectModel.ObservableCollection<Openza.Tasks.Core.Data.SyncNotice> SyncChangeNotices { get; } = [];
    public bool HasSyncChangeNotices => SyncChangeNotices.Count > 0;

    public async Task RefreshSyncChangeNoticesAsync()
    {
        if (_store is not Openza.Tasks.Core.Data.SqliteTaskStore store) return;
        var items = await Task.Run(() => store.GetSyncNoticesAsync());
        UpdateInPlace(SyncChangeNotices, items);
        OnPropertyChanged(nameof(HasSyncChangeNotices));
    }

    public async Task DismissSyncChangeNoticeAsync(long id)
    {
        if (_store is not Openza.Tasks.Core.Data.SqliteTaskStore store) return;
        try
        {
            await Task.Run(() => store.DismissSyncNoticeAsync(id));
            await RefreshSyncChangeNoticesAsync();
        }
        catch (Exception exception) { ReportProblem(exception, "That didn't work. Try again."); }
    }

    internal static string KeptMissingTaskMessage(KeptMissingTask kept)
    {
        if (kept.Repeat is { } repeat)
        {
            var text = repeat.Describe();
            return $"Task kept in Openza. It still repeats: {char.ToLowerInvariant(text[0])}{text[1..]}.";
        }
        return kept.RepeatNotKept is { } lost
            ? $"Task kept in Openza, but its repeat \u201c{lost}\u201d couldn't be brought over. Set the repeat again in the task."
            : "Task kept in Openza.";
    }

    public async Task ReviewMissingProviderTaskAsync(string taskId, bool delete)
    {
        if (!await _syncGate.WaitAsync(0)) return;
        IsSyncing = true;
        try
        {
            if (delete)
            {
                if (await _taskService.DeleteMissingProviderTaskAsync(taskId)) ShowTaskDeletionUndo(taskId);
            }
            else if (await _taskService.KeepMissingProviderTaskWithRepeatAsync(taskId) is { } kept)
            {
                // A lost repeat stays on screen until read: the user has something to do.
                if (kept.RepeatNotKept is null) StatusMessage = KeptMissingTaskMessage(kept);
                else SetPersistentStatusMessage(KeptMissingTaskMessage(kept));
            }
            // Keeping the task also drops its unsent changes for the app.
            await RefreshSyncPageAsync();
            await RefreshCloudBacklogAsync();
            // In turn with list loads, so that one which read before this change is not what stays on screen.
            await RunBusyAsync(() => RefreshAsyncCore(delete && SelectedTask?.Task.Id == taskId ? null : SelectedTask?.Task.Id,
                preserveEditor: true), showBusy: false);
        }
        catch (Exception exception) { ReportProblem(exception, "That didn't work. Try again."); }
        finally { IsSyncing = false; _syncGate.Release(); }
    }

    public async Task SendFailedProviderWriteAsync(string id)
    {
        if (!await _syncGate.WaitAsync(0)) return;
        IsSyncing = true;
        try
        {
            var (found, refusal) = await new ProviderWriteFailureApplicationService(_store).SendAsync(id);
            if (!found) return;
            if (refusal is not null)
            {
                SetPersistentStatusMessage(refusal);
                await RefreshFailedProviderWritesAsync();
                return;
            }
        }
        catch (Exception exception) { ReportProblem(exception, "That didn't work. Try again."); return; }
        finally { IsSyncing = false; _syncGate.Release(); }
        await RefreshFailedProviderWritesAsync();
        await RunTodoistSyncAsync();
    }

    private async Task UpsertSpaceWithCloudAsync(Openza.Tasks.Core.Models.SpaceItem space)
    {
        if (_store is Openza.Tasks.Core.Data.SqliteTaskStore sqlite && _personalCloudSetup?.CurrentConnection is { } cloud &&
            await sqlite.SupportsPersonalCloudWorkspaceAsync(cloud.InstanceId))
            await sqlite.UpsertSpaceWithPersonalCloudIntentAsync(space, cloud.InstanceId, cloud.DeviceId);
        else await _store.UpsertSpaceAsync(space);
    }

    private async Task UpsertProjectWithCloudAsync(Openza.Tasks.Core.Models.ProjectItem project)
    {
        if (project.IntegrationId == Openza.Tasks.Core.Models.IntegrationIds.Local && _store is Openza.Tasks.Core.Data.SqliteTaskStore sqlite &&
            _personalCloudSetup?.CurrentConnection is { } cloud && await sqlite.SupportsPersonalCloudWorkspaceAsync(cloud.InstanceId))
            await sqlite.UpsertProjectWithPersonalCloudIntentAsync(project, cloud.InstanceId, cloud.DeviceId);
        else await _store.UpsertProjectAsync(project);
    }

    private int _providerRequestsTurn;

    private async Task RefreshProviderRequestStatusAsync()
    {
        // Reads can overlap, and only the newest one is shown.
        var turn = ++_providerRequestsTurn;
        if (_store is not Openza.Tasks.Core.Data.SqliteTaskStore store || _personalCloudSetup?.CurrentConnection is not { } current)
        {
            ProviderRequests.Clear();
            return;
        }
        var statuses = await Task.Run(() => store.GetPersonalCloudProviderRequestStatusAsync(current.InstanceId));
        if (turn != _providerRequestsTurn || _personalCloudSetup.CurrentConnection?.InstanceId != current.InstanceId) return;
        UpdateInPlace(ProviderRequests, statuses);
    }

    /// <summary>For the Sync page, where a read that fails is tried again with the next change.</summary>
    public async Task RefreshShownProviderRequestsAsync()
    {
        try { await RefreshProviderRequestStatusAsync(); }
        catch (Microsoft.Data.Sqlite.SqliteException exception)
        {
            System.Diagnostics.Trace.TraceWarning("Could not read provider requests: {0}", exception.SqliteErrorCode);
        }
    }

    public async Task RetryProviderRequestAsync(string taskId)
    {
        if (_personalCloudSetup is not IPersonalCloudProviderBridgeService bridge || !await _syncGate.WaitAsync(0)) return;
        IsSyncing = true;
        try
        {
            await bridge.RetryProviderCommandAsync(taskId);
            // The next Sync delivers the retry, so a long queue must not use up the day's budget here.
            await SyncPersonalCloudWithProgressAsync(limit: new(FirstPassOnly: true));
            await RefreshProviderRequestStatusAsync();
            StatusMessage = "Press Sync to send it again.";
        }
        catch (PersonalCloudK0ContractException exception) when (exception.DispatchStatus is { })
        {
            ShowDispatchPause(exception.DispatchStatus);
            ReportProblem(exception, "That didn't work. Try again.");
        }
        catch (Exception exception) { ReportProblem(exception, "That didn't work. Try again."); }
        finally { IsSyncing = false; _syncGate.Release(); }
    }

    public async Task DismissProviderRequestAsync(string taskId)
    {
        if (_personalCloudSetup is not IPersonalCloudProviderBridgeService bridge || !await _syncGate.WaitAsync(0)) return;
        IsSyncing = true;
        try
        {
            await bridge.DismissProviderCommandAsync(taskId);
            await RefreshProviderRequestStatusAsync();
            StatusMessage = "Request dismissed. The task stays as it is in Openza.";
        }
        catch (Exception exception) { ReportProblem(exception, "That didn't work. Try again."); }
        finally { IsSyncing = false; _syncGate.Release(); }
    }

    public string PersonalCloudStatusText
    {
        // "Connected" alone would read as up to date while changes exist only on this computer.
        get => _personalCloudStatusText != ConnectedStatusText ? _personalCloudStatusText
            : IsPersonalCloudConnected && HasPersonalCloudTaskConflicts ? "Needs a decision"
            : CloudChangesWaiting > 0 ? "Changes waiting" : _personalCloudStatusText;
        private set => SetProperty(ref _personalCloudStatusText, value);
    }

    public string PersonalCloudSummaryText
    {
        get => _personalCloudSummaryText;
        private set
        {
            PersonalCloudSummaryDetail = null;
            SetProperty(ref _personalCloudSummaryText, value);
        }
    }

    public string PersonalCloudActionText
    {
        get => _personalCloudActionText;
        private set => SetProperty(ref _personalCloudActionText, value);
    }

    public bool IsConnectingPersonalCloud
    {
        get => _isConnectingPersonalCloud;
        private set
        {
            if (SetProperty(ref _isConnectingPersonalCloud, value))
            {
                OnPropertyChanged(nameof(CanConnectPersonalCloud));
                OnPropertyChanged(nameof(CanRetryInitialSync));
                OnPropertyChanged(nameof(PersonalCloudPairActionText));
                NotifyCloudBacklogChanged();
            }
        }
    }

    public bool CanConnectPersonalCloud => _personalCloudSetup?.IsConfigured == true && !IsConnectingPersonalCloud;
    public bool IsPersonalCloudConnected => _personalCloudSetup?.CurrentConnection is not null;

    private void NotifyPersonalCloudConnectionChanged()
    {
        OnPropertyChanged(nameof(IsPersonalCloudConnected));
        OnPropertyChanged(nameof(HasConnectedTaskApp));
        OnPropertyChanged(nameof(HasSetupChecklist));
        NotifyCloudBacklogChanged();
    }

    public async Task<PersonalCloudProvisioningResult?> ConnectPersonalCloudAsync(
        CancellationToken cancellationToken = default,
        IProgress<PersonalCloudSetupProgress>? progress = null)
    {
        if (_personalCloudSetup?.IsConfigured != true)
        {
            PersonalCloudStatusText = "Not available in this build";
            PersonalCloudSummaryText = "Cloudflare authorization must be configured before Personal Cloud can create account resources.";
            return null;
        }

        IsConnectingPersonalCloud = true;
        PersonalCloudStatusText = "Connecting";
        PersonalCloudSummaryText = "Authorize Cloudflare in your browser. Openza will then create and verify your Personal Cloud.";
        var previousConnection = _personalCloudSetup.CurrentConnection;
        try
        {
            var result = await _personalCloudSetup.ConnectAsync(cancellationToken, progress);
            PersonalCloudStatusText = "Initial sync";
            PersonalCloudSummaryText = "Your cloud is ready. Your existing tasks are now syncing.";
            PersonalCloudActionText = "Manage Personal Cloud";
            NotifyPersonalCloudConnectionChanged();
            PersonalCloudSyncResult sync;
            try { sync = await SyncPersonalCloudWithProgressAsync(cancellationToken); }
            catch
            {
                await RefreshInitialSyncProgressAsync();
                if (_initialSyncProgress is null)
                    PersonalCloudSummaryText = "Your cloud is ready. Initial sync was interrupted. Retry Sync; no new setup is needed.";
                return result;
            }
            if (!IsPausedBy(sync))
            {
                PersonalCloudStatusText = sync.BlockedCode is null ? "Connected" : "Sync blocked";
                if (sync.InitialSyncProgress is { } progressState) ApplyInitialSyncProgress(progressState);
                PersonalCloudSummaryText = CloudSyncSummary(sync, $"This computer is connected with {result.ServiceOrigin.Host}.");
            }
            PersonalCloudActionText = "Manage Personal Cloud";
            NotifyPersonalCloudConnectionChanged();
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (_personalCloudSetup.CurrentConnection is { } saved && saved != previousConnection)
            {
                ReportPairedSyncIncomplete(saved);
                await RefreshInitialSyncProgressAsync();
                return null;
            }
            PersonalCloudStatusText = "Not connected";
            PersonalCloudSummaryText = "Personal Cloud setup was cancelled. You can start again whenever you are ready.";
            return null;
        }
        catch (PersonalCloudK0ContractException exception)
        {
            if (_personalCloudSetup.CurrentConnection is { } saved && saved != previousConnection)
            {
                ReportPairedSyncIncomplete(saved);
                await RefreshInitialSyncProgressAsync();
                return null;
            }
            if (exception.DispatchStatus is { } pause) { ShowDispatchPause(pause); return null; }
            PersonalCloudStatusText = "Needs attention";
            PersonalCloudSummaryText = exception.Code switch
            {
                "oauth_denied" => "Cloudflare authorization was cancelled. No new setup step was started.",
                "oauth_state_mismatch" => "Cloudflare authorization did not match this setup attempt. Start again from Openza.",
                "oauth_revoke_failed" => "Personal Cloud was created, but Cloudflare authorization could not be discarded. Revoke Openza from Cloudflare before retrying.",
                "release_unavailable" or "release_requires_newer_desktop" or "release_invalid" or "desktop_update_required" => exception.Message,
                _ => "Personal Cloud setup stopped safely. Choose Connect Cloudflare to resume from the last verified step.",
            };
            return null;
        }
        catch
        {
            if (_personalCloudSetup.CurrentConnection is { } saved && saved != previousConnection)
            {
                ReportPairedSyncIncomplete(saved);
                await RefreshInitialSyncProgressAsync();
                return null;
            }
            PersonalCloudStatusText = "Needs attention";
            PersonalCloudSummaryText = "Personal Cloud setup stopped safely. Choose Set up Personal Cloud to resume from the last verified step.";
            return null;
        }
        finally
        {
            IsConnectingPersonalCloud = false;
        }
    }

    public Task OpenPersonalCloudAsync(CancellationToken cancellationToken = default) =>
        _personalCloudSetup?.OpenAsync(cancellationToken) ?? Task.CompletedTask;

    public async Task<PersonalCloudConnectionProfile?> PairExistingPersonalCloudAsync(
        string serviceAddress,
        string pairingGrant,
        bool providerBridge,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(pairingGrant))
        {
            PersonalCloudStatusText = "Needs attention";
            PersonalCloudSummaryText = "Enter the pairing code.";
            return null;
        }

        if (_personalCloudSetup?.IsConfigured != true ||
            !Uri.TryCreate(serviceAddress.Trim(), UriKind.Absolute, out var serviceOrigin))
        {
            PersonalCloudStatusText = "Needs attention";
            PersonalCloudSummaryText = "Enter the HTTPS address shown by your Personal Cloud.";
            return null;
        }

        IsConnectingPersonalCloud = true;
        PersonalCloudStatusText = "Pairing";
        PersonalCloudSummaryText = "Verifying this Personal Cloud and pairing this desktop.";
        PersonalCloudConnectionProfile? pairedConnection = null;
        try
        {
            // Pairing can change this computer's tasks, so a copy of them comes first. Without it, nothing is changed.
            if (_backupService.Value is { } backupService)
            {
                try { await Task.Run(() => backupService.CreatePrePairingBackupAsync(cancellationToken), cancellationToken); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
                {
                    PersonalCloudStatusText = "Needs attention";
                    PersonalCloudSummaryText = "A copy of the tasks on this computer could not be saved. Nothing was changed. Check that the disk has free space, then pair again.";
                    return null;
                }
            }
            var connection = await _personalCloudSetup.PairExistingAsync(
                serviceOrigin,
                pairingGrant.Trim(),
                Environment.MachineName,
                providerBridge,
                cancellationToken);
            pairedConnection = connection;
            await TrySaveSetupChecklistAsync(show: true);
            if (_preferencesStore.Load().WindowsCloudRecoveryRequired)
                await _preferencesStore.UpdateAsync(value => value with
                {
                    WindowsCloudRecoveryRequired = false,
                    WindowsContinuityNotices = value.WindowsContinuityNotices.Where(notice => notice is not (WindowsContinuityCoordinator.CloudRecoveryNotice or WindowsContinuityCoordinator.EarlierCloudRecoveryNotice)).ToArray(),
                });
            IsPairingInitialSync = true;
            PersonalCloudStatusText = "Initial sync";
            PersonalCloudSummaryText = "This computer is connected. Your existing tasks are now syncing.";
            PersonalCloudActionText = "Manage Personal Cloud";
            NotifyPersonalCloudConnectionChanged();
            var sync = await SyncPersonalCloudWithProgressAsync(cancellationToken);
            if (!IsPausedBy(sync))
            {
                PersonalCloudStatusText = sync.BlockedCode is null ? "Connected" : "Sync blocked";
                if (sync.InitialSyncProgress is { } progressState) ApplyInitialSyncProgress(progressState);
                PersonalCloudSummaryText = CloudSyncSummary(sync, $"This computer is connected with {connection.ServiceOrigin.Host}.");
            }
            PersonalCloudActionText = "Manage Personal Cloud";
            NotifyPersonalCloudConnectionChanged();
            return connection;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (pairedConnection is not null) return ReportPairedSyncIncomplete(pairedConnection);
            PersonalCloudStatusText = "Not connected";
            PersonalCloudSummaryText = "Connecting was cancelled. You can use the same code until it expires.";
            return null;
        }
        catch (PersonalCloudK0ContractException exception)
        {
            if (exception.DispatchStatus is { } pause) ShowDispatchPause(pause);
            if (pairedConnection is not null) return ReportPairedSyncIncomplete(pairedConnection);
            if (exception.DispatchStatus is not null) return null;
            PersonalCloudStatusText = "Needs attention";
            PersonalCloudSummaryText = exception.Code switch
            {
                "health_mismatch" => "Update your Personal Cloud before connecting this computer.",
                "desktop_update_required" => exception.Message,
                "pending_intents" => "Some changes haven't synced yet. Sync them or settle them first. Nothing was lost.",
                _ => "The address or one-time pairing code didn't work.",
            };
            return null;
        }
        catch
        {
            if (pairedConnection is not null) return ReportPairedSyncIncomplete(pairedConnection);
            PersonalCloudStatusText = "Needs attention";
            PersonalCloudSummaryText = "Pairing stopped safely. Create a new code in Personal Cloud Settings and try again.";
            return null;
        }
        finally
        {
            IsPairingInitialSync = false;
            IsConnectingPersonalCloud = false;
            if (pairedConnection is not null) await RefreshSetupChecklistAsync();
        }
    }

    private PersonalCloudConnectionProfile ReportPairedSyncIncomplete(PersonalCloudConnectionProfile connection)
    {
        if (_cloudDispatchStatus is { IsPaused: true } pause)
        {
            PersonalCloudStatusText = "Paused";
            PersonalCloudSummaryText = DescribePause(pause);
            PersonalCloudSummaryDetail = pause.Summary;
            PersonalCloudActionText = "Manage Personal Cloud";
            NotifyPersonalCloudConnectionChanged();
            return connection;
        }
        PersonalCloudStatusText = "Needs attention";
        PersonalCloudSummaryText = "This computer is connected, but its first sync didn't finish. Press Sync. You don't need a new code.";
        PersonalCloudActionText = "Manage Personal Cloud";
        NotifyPersonalCloudConnectionChanged();
        if (_initialSyncProgress is { } progress) ApplyInitialSyncProgress(progress);
        return connection;
    }

    public Task OpenPersonalCloudSettingsAsync(CancellationToken cancellationToken = default)
    {
        _continuitySession?.EnsureCloudAccess();
        var current = _personalCloudSetup?.CurrentConnection
            ?? throw new PersonalCloudK0ContractException("not_connected", "Personal Cloud is not connected.");
        return OpenUriAsync(new Uri(current.ServiceOrigin, "/settings"), cancellationToken);
    }

    public async Task<bool> ExportPersonalCloudAsync(
        Func<CloudflareD1Export, CancellationToken, Task> saveBackup,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(saveBackup);
        if (_personalCloudSetup is null) return false;
        return await RunManagementAsync(
            "Waiting for Cloudflare authorization",
            "Complete Cloudflare authorization in your browser to prepare a backup. You can cancel this attempt in the management window; authorization expires after five minutes.",
            async () =>
            {
                var result = await _personalCloudSetup.ExportAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                PersonalCloudStatusText = "Saving backup";
                PersonalCloudSummaryText = "Choose a local destination for the Personal Cloud backup.";
                await saveBackup(result, cancellationToken);
                PersonalCloudSummaryText = "Personal Cloud backup saved.";
            });
    }

    private string _personalCloudReleaseText = "Checking for a newer Personal Cloud release…";

    public string PersonalCloudReleaseText
    {
        get => _personalCloudReleaseText;
        private set => SetProperty(ref _personalCloudReleaseText, value);
    }

    // Cloud releases ship separately from Desktop; Desktop only installs them when asked.
    public async Task CheckPersonalCloudReleaseAsync(CancellationToken cancellationToken = default)
    {
        if (_personalCloudSetup is not IPersonalCloudReleaseStatusService releases) return;
        PersonalCloudReleaseText = "Checking for a newer Personal Cloud release…";
        try
        {
            var status = await releases.CheckForCloudUpdateAsync(cancellationToken);
            var installed = _personalCloudSetup.CurrentConnection?.ArtifactVersion;
            PersonalCloudReleaseText = status switch
            {
                { UpdateAvailable: true, AvailableVersion: { } available } => $"Update available: {available} (installed {installed ?? "unknown"}).",
                { NewerVersionNeedingDesktop: { } newer, RequiredDesktopVersion: { } desktop } => $"Up to date for this computer. Personal Cloud {newer} needs Openza Desktop {desktop} or newer.",
                { AvailableVersion: { } } => $"Up to date ({installed}).",
                _ => "No signed Personal Cloud release is available yet.",
            };
        }
        catch (OperationCanceledException)
        {
        }
        catch (PersonalCloudK0ContractException exception)
        {
            PersonalCloudReleaseText = exception.Message;
        }
        catch (Exception)
        {
            // Called from the window's Opened handler; a check must never crash the app.
            PersonalCloudReleaseText = "Couldn't check for a newer Personal Cloud release. Try again later.";
        }
    }

    public async Task<bool> UpgradePersonalCloudAsync(CancellationToken cancellationToken = default)
    {
        if (_personalCloudSetup is null) return false;
        return await RunManagementAsync(
            "Updating",
            "Getting the newest signed Personal Cloud release, then authorize Cloudflare to install it.",
            async () =>
            {
                var result = await _personalCloudSetup.UpgradeAsync(cancellationToken);
                PersonalCloudSummaryText = $"Personal Cloud is updated to {result.ArtifactVersion}.";
                PersonalCloudReleaseText = $"Up to date ({result.ArtifactVersion}).";
            });
    }

    public async Task<bool> DisconnectPersonalCloudAsync(CancellationToken cancellationToken = default)
    {
        if (_personalCloudSetup is null) return false;
        return await RunManagementAsync(
            "Disconnecting",
            "Disconnecting this computer. Your tasks and Personal Cloud stay.",
            async () =>
            {
                await _personalCloudSetup.DisconnectAsync(cancellationToken);
                SetDisconnected("This computer is disconnected. Your tasks here and in Personal Cloud stay.");
                await EndSetupChecklistAsync();
            });
    }

    public async Task<bool> RemovePersonalCloudAsync(CancellationToken cancellationToken = default)
    {
        if (_personalCloudSetup is null) return false;
        return await RunManagementAsync(
            "Removing",
            "Authorize Cloudflare to permanently delete the Personal Cloud Web app and database.",
            async () =>
            {
                await _personalCloudSetup.RemoveAsync(cancellationToken);
                SetDisconnected("Personal Cloud was removed. Your local Openza tasks remain on this desktop.");
                await EndSetupChecklistAsync();
            });
    }

    private async Task<bool> RunManagementAsync(string status, string summary, Func<Task> action)
    {
        _isManagingPersonalCloud = true;
        IsConnectingPersonalCloud = true;
        PersonalCloudStatusText = status;
        PersonalCloudSummaryText = summary;
        try
        {
            await action();
            if (IsPersonalCloudConnected) PersonalCloudStatusText = "Connected";
            return true;
        }
        catch (OperationCanceledException)
        {
            PersonalCloudStatusText = IsPersonalCloudConnected ? "Connected" : "Not connected";
            PersonalCloudSummaryText = "The Personal Cloud action was cancelled. No further change was made.";
            return false;
        }
        catch (PersonalCloudK0ContractException exception)
        {
            if (exception.DispatchStatus is { } pause) { ShowDispatchPause(pause); return false; }
            PersonalCloudStatusText = "Needs attention";
            PersonalCloudSummaryText = exception.Code switch
            {
                "pending_intents" => "Some changes haven't synced yet. Sync them or settle them first. Nothing was lost.",
                "oauth_denied" => "Cloudflare authorization was cancelled. No cloud resource was changed.",
                "oauth_timeout" => "Cloudflare authorization expired. Open Manage Personal Cloud and try Download backup again.",
                "resource_not_found" => "The Personal Cloud resources were not found in the authorized Cloudflare account.",
                "account_selection_required" => "Authorize only the Cloudflare account containing this Personal Cloud.",
                "cloudflare_export_timeout" => "Cloudflare did not finish the backup in time. Your Personal Cloud was not changed.",
                "migration_mismatch" => "This release's database migrations differ from this Personal Cloud's history. Your Personal Cloud was not changed.",
                "release_unavailable" or "release_requires_newer_desktop" or "release_invalid" or "release_rollback" => exception.Message + " Your Personal Cloud was not changed.",
                "desktop_update_required" => exception.Message,
                "operation_in_progress" => exception.Message,
                _ => "The Personal Cloud action stopped safely. You can try again.",
            };
            return false;
        }
        catch
        {
            PersonalCloudStatusText = "Needs attention";
            PersonalCloudSummaryText = "The Personal Cloud action stopped safely. You can try again.";
            return false;
        }
        finally
        {
            _isManagingPersonalCloud = false;
            IsConnectingPersonalCloud = false;
        }
    }

    private void SetDisconnected(string summary)
    {
        _cloudDispatchStatus = null;
        OnPropertyChanged(nameof(IsPersonalCloudPaused));
        _initialSyncProgress = null;
        OnPropertyChanged(nameof(HasActiveInitialSyncProgress));
        OnPropertyChanged(nameof(HasInitialSyncProgress));
        OnPropertyChanged(nameof(CanRetryInitialSync));
        OnPropertyChanged(nameof(InitialSyncSummary));
        PersonalCloudStatusText = "Not connected";
        PersonalCloudSummaryText = summary;
        PersonalCloudActionText = "Set up Personal Cloud";
        NotifyPersonalCloudConnectionChanged();
    }

    private static Task OpenUriAsync(Uri uri, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        return Task.CompletedTask;
    }
}
