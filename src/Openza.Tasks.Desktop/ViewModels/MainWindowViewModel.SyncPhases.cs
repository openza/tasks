using System.Collections.ObjectModel;
using Openza.Tasks.Application.Sync;

namespace Openza.Tasks.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    public sealed record SyncPhaseRow(ConnectedSyncPhase Phase, string Name, string Result, string? Detail);

    public ObservableCollection<SyncPhaseRow> SyncPhases { get; } = [];

    private string _syncNotice = string.Empty;
    private bool _isSyncPhaseRunning;
    private bool _isSyncError;

    public string SyncNotice
    {
        get => _syncNotice;
        private set => SetProperty(ref _syncNotice, value);
    }

    public bool IsSyncPhaseRunning
    {
        get => _isSyncPhaseRunning;
        private set => SetProperty(ref _isSyncPhaseRunning, value);
    }

    public void ClearSyncNotice() => SyncNotice = string.Empty;

    private void ApplySyncPhase(ConnectedSyncPhaseStatus status)
    {
        var name = SyncPhaseName(status.Phase);
        var row = new SyncPhaseRow(status.Phase, name, status.Outcome switch
        {
            ConnectedSyncPhaseOutcome.Running => "Running",
            ConnectedSyncPhaseOutcome.Succeeded => "Complete",
            ConnectedSyncPhaseOutcome.TimedOut => "Took too long",
            ConnectedSyncPhaseOutcome.Failed => "Failed",
            _ => "Not run",
        }, status.Detail);
        var index = SyncPhases.IndexOf(SyncPhases.FirstOrDefault(item => item.Phase == status.Phase)!);
        if (index < 0) SyncPhases.Add(row);
        else SyncPhases[index] = row;
        if (status.Outcome == ConnectedSyncPhaseOutcome.Skipped && !IsSyncPhaseRunning) return;
        IsSyncPhaseRunning = status.Outcome == ConnectedSyncPhaseOutcome.Running;
        SyncNotice = IsSyncPhaseRunning
            ? row.Detail is { Length: > 0 } detail ? $"{name} · {detail}" : $"{name}…"
            : $"{name}: {row.Result.ToLowerInvariant()}";
    }

    /// <summary>Shows what went wrong on the Sync page and the Sync mark, never on top of the task list.</summary>
    private void PublishSyncErrors(ConnectedSyncResult result, string? cloudError = null, bool clearPrevious = false)
    {
        // An error message from an older version of this flow must not linger over the list either.
        if (_isSyncError) DismissStatusMessage();
        var decisions = IsPersonalCloudConnected ? PersonalCloudTaskConflicts.Count : 0;
        SetSyncRunProblems(DescribeSyncProblems(result, cloudError, decisions));
    }

    private static string SyncPhaseName(ConnectedSyncPhase phase) => phase switch
    {
        ConnectedSyncPhase.Providers => "Connected apps",
        ConnectedSyncPhase.PersonalCloud => "Personal Cloud",
        ConnectedSyncPhase.ProviderBridge => "Connected apps through Personal Cloud",
        _ => "Personal Cloud, remaining changes",
    };

    internal const string TimedOutText = "it took too long, so sync stopped. Your changes are kept and go with the next sync.";
}
