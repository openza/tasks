using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Desktop.ViewModels;

/// <summary>What still waits to leave this computer, read from the local queue rather than from the last sync result.</summary>
public sealed partial class MainWindowViewModel
{
    private const string ConnectedStatusText = "Connected";
    private PersonalCloudWaitingChanges _cloudWaiting = PersonalCloudWaitingChanges.None;
    private IReadOnlyDictionary<string, PersonalCloudProviderRequestCounts> _providerRequests = new Dictionary<string, PersonalCloudProviderRequestCounts>();

    public long CloudChangesWaiting => IsPersonalCloudConnected ? _cloudWaiting.Total : 0;

    /// <summary>The pause and initial sync messages already carry their own counts and next step.</summary>
    public string CloudChangesWaitingText
    {
        get
        {
            if (CloudChangesWaiting == 0 || IsPersonalCloudPaused || HasActiveInitialSyncProgress) return string.Empty;
            var lines = new List<string>();
            var forUpdate = _cloudWaiting.Held - _cloudWaiting.HeldForTaskLink;
            if (forUpdate > 0) lines.Add($"{ChangeCount(forUpdate)} waiting for a Personal Cloud update. Choose Manage Personal Cloud to update it.");
            if (_cloudWaiting.HeldForTaskLink > 0)
                lines.Add($"{ChangeCount(_cloudWaiting.HeldForTaskLink)} waiting until a deleted task's link to its connected app can be removed. The reason is under Waiting in Personal Cloud on the Sync page.");
            var held = string.Join(" ", lines);
            if (_cloudWaiting.Ready == 0) return held;
            var waiting = $"{ChangeCount(_cloudWaiting.Ready)} waiting to upload.";
            if (!IsSyncing && _personalCloudBlockedCode is null && !HasPersonalCloudTaskConflicts)
                waiting += AutomaticSyncEnabled
                    ? " The next automatic sync sends them, or choose Sync now."
                    : " Choose Sync now, or turn on automatic sync.";
            return held.Length == 0 ? waiting : $"{waiting} {held}";
        }
    }
    public bool HasCloudChangesWaitingText => CloudChangesWaitingText.Length > 0;
    public bool CanSyncWaitingChanges => HasCloudChangesWaitingText && _cloudWaiting.Ready > 0 && !IsSyncing && !IsConnectingPersonalCloud;

    public string AutomaticSyncOffText => IsPersonalCloudConnected && !AutomaticSyncEnabled
        ? "Automatic sync is off on this computer. Changes sync when you choose Sync." : string.Empty;
    public bool HasAutomaticSyncOffText => AutomaticSyncOffText.Length > 0;

    public string ProviderRequestsWaitingText
    {
        get
        {
            if (!IsPersonalCloudConnected) return string.Empty;
            var lines = new List<string>();
            foreach (var app in new[] { IntegrationIds.Todoist, IntegrationIds.MicrosoftToDo })
            {
                if (!_providerRequests.TryGetValue(app, out var counts)) continue;
                var name = IntegrationIds.DisplayName(app);
                if (counts.Waiting > 0)
                    lines.Add($"{ChangeCount(counts.Waiting)} waiting for {name}. {(counts.Waiting == 1 ? "It is" : "They are")} sent when a computer connected to {name} syncs.");
                if (counts.Blocked > 0)
                    lines.Add($"{ChangeCount(counts.Blocked)} for {name} {(counts.Blocked == 1 ? "is" : "are")} stopped. The Sync page shows why.");
            }
            return string.Join(Environment.NewLine, lines);
        }
    }
    public bool HasProviderRequestsWaiting => ProviderRequestsWaitingText.Length > 0;

    /// <summary>When a pause may end, so an open window can read the state again.</summary>
    public DateTimeOffset? PersonalCloudPauseEndsAt => IsPersonalCloudPaused ? _cloudDispatchStatus?.ResumeAt : null;

    public async Task RefreshPersonalCloudPauseAsync()
    {
        // A running Sync reports its own result.
        if (IsPersonalCloudPaused && !IsSyncing && !IsConnectingPersonalCloud) await RefreshInitialSyncProgressAsync();
    }

    public async Task RefreshCloudBacklogAsync()
    {
        var waiting = PersonalCloudWaitingChanges.None;
        IReadOnlyDictionary<string, PersonalCloudProviderRequestCounts> requests = new Dictionary<string, PersonalCloudProviderRequestCounts>();
        if (_store is SqliteTaskStore store && _personalCloudSetup?.CurrentConnection is { } current)
        {
            try
            {
                (waiting, requests) = await Task.Run(async () => (
                    await store.GetPersonalCloudWaitingChangesAsync(current.InstanceId, current.DeviceId),
                    await store.GetPendingPersonalCloudProviderCommandCountsAsync(current.InstanceId)));
            }
            catch (Microsoft.Data.Sqlite.SqliteException exception)
            {
                // A count that cannot be read is not zero; keep the last known one.
                System.Diagnostics.Trace.TraceWarning("Could not read waiting Personal Cloud changes: {0}", exception.SqliteErrorCode);
                return;
            }
            if (_personalCloudSetup.CurrentConnection?.InstanceId != current.InstanceId) return;
        }
        _cloudWaiting = waiting;
        _providerRequests = requests;
        NotifyCloudBacklogChanged();
    }

    private void NotifyCloudBacklogChanged()
    {
        OnPropertyChanged(nameof(CloudChangesWaiting));
        OnPropertyChanged(nameof(CloudChangesWaitingText));
        OnPropertyChanged(nameof(HasCloudChangesWaitingText));
        OnPropertyChanged(nameof(CanSyncWaitingChanges));
        OnPropertyChanged(nameof(AutomaticSyncOffText));
        OnPropertyChanged(nameof(HasAutomaticSyncOffText));
        OnPropertyChanged(nameof(ProviderRequestsWaitingText));
        OnPropertyChanged(nameof(HasProviderRequestsWaiting));
        OnPropertyChanged(nameof(PersonalCloudStatusText));
        RebuildSyncProblems();
    }

    private static string ChangeCount(long count) => count == 1 ? "1 change" : $"{count:N0} changes";
}
