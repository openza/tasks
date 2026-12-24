using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Desktop.ViewModels;

/// <summary>What still waits to leave this computer, read from the local queue rather than from the last sync result.</summary>
public sealed partial class MainWindowViewModel
{
    private const string ConnectedStatusText = "Connected";
    private PersonalCloudWaitingChanges _cloudWaiting = PersonalCloudWaitingChanges.None;
    private IReadOnlyDictionary<string, long> _providerRequestsWaiting = new Dictionary<string, long>();

    public long CloudChangesWaiting => IsPersonalCloudConnected ? _cloudWaiting.Total : 0;

    /// <summary>The pause and initial sync messages already carry their own counts and next step.</summary>
    public string CloudChangesWaitingText
    {
        get
        {
            if (CloudChangesWaiting == 0 || IsPersonalCloudPaused || HasActiveInitialSyncProgress) return string.Empty;
            if (_cloudWaiting.Ready == 0)
                return $"{ChangeCount(_cloudWaiting.Held)} waiting for a Personal Cloud update. Choose Manage Personal Cloud to update it.";
            var waiting = $"{ChangeCount(_cloudWaiting.Total)} waiting to upload.";
            if (IsSyncing || _personalCloudBlockedCode is not null || HasPersonalCloudTaskConflicts) return waiting;
            return waiting + (AutomaticSyncEnabled
                ? " The next automatic sync sends them, or choose Sync now."
                : " Choose Sync now, or turn on automatic sync.");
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
            return string.Join(Environment.NewLine, new[] { IntegrationIds.Todoist, IntegrationIds.MicrosoftToDo }
                .Where(app => _providerRequestsWaiting.GetValueOrDefault(app) > 0)
                .Select(app =>
                {
                    var count = _providerRequestsWaiting[app];
                    var name = IntegrationIds.DisplayName(app);
                    return $"{ChangeCount(count)} waiting for {name}. {(count == 1 ? "It is" : "They are")} sent when a computer connected to {name} syncs.";
                }));
        }
    }
    public bool HasProviderRequestsWaiting => ProviderRequestsWaitingText.Length > 0;

    public async Task RefreshCloudBacklogAsync()
    {
        var waiting = PersonalCloudWaitingChanges.None;
        IReadOnlyDictionary<string, long> requests = new Dictionary<string, long>();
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
        _providerRequestsWaiting = requests;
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
    }

    private static string ChangeCount(long count) => count == 1 ? "1 change" : $"{count:N0} changes";
}
