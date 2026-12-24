using System.Collections.ObjectModel;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Desktop.ViewModels;

public enum SetupChecklistTarget { AutomaticSync, Todoist, TodoistRules, MicrosoftToDo, GitHub, OneDriveBackup }

public sealed record SetupChecklistItem(SetupChecklistTarget Target, string Text, string ActionText);

/// <summary>What a newly paired computer still lacks, because pairing does not bring it over.</summary>
public sealed partial class MainWindowViewModel
{
    private const string AlreadyListedWarning = " Afterwards, Connected may list tasks you already have. Don't add those again.";
    private bool _isGitHubConnected;
    private bool _todoistConnectionLoaded;
    private bool _todoistRulesLoaded;
    private bool _gitHubConnectionLoaded;

    public ObservableCollection<SetupChecklistItem> SetupChecklist { get; } = [];
    public bool HasSetupChecklist => IsPersonalCloudConnected && SetupChecklist.Count > 0;

    public async Task RefreshSetupChecklistAsync()
    {
        var preferences = _preferencesStore.Load();
        var items = new List<SetupChecklistItem>();
        if (preferences.ShowSetupChecklist && _personalCloudSetup?.CurrentConnection is { } current)
        {
            var (linked, allKnown) = await ReadLinkedAppsAsync(current.InstanceId, current.DeviceId);
            if (!AutomaticSyncEnabled)
                items.Add(new(SetupChecklistTarget.AutomaticSync, "Automatic sync is off on this computer.", "Go to automatic sync"));
            if (linked.Contains(IntegrationIds.Todoist))
            {
                if (!IsTodoistConnected)
                    items.Add(new(SetupChecklistTarget.Todoist, "Connect Todoist to refresh Todoist-linked tasks." + AlreadyListedWarning, "Go to Todoist"));
                if (HasNoTodoistRoutingRules)
                    items.Add(new(SetupChecklistTarget.TodoistRules, "Todoist rules are set on each computer. This one has none.", "Go to Todoist rules"));
            }
            if (linked.Contains(IntegrationIds.MicrosoftToDo) && preferences.MicrosoftToDoAccount is null)
                items.Add(new(SetupChecklistTarget.MicrosoftToDo, "Connect Microsoft To Do to refresh its linked tasks." + AlreadyListedWarning, "Go to Microsoft To Do"));
            if (!_isGitHubConnected)
                items.Add(new(SetupChecklistTarget.GitHub, "GitHub is not connected on this computer. It is only needed to create issues from tasks.", "Go to GitHub"));
            if (!preferences.OneDriveEnabled)
                items.Add(new(SetupChecklistTarget.OneDriveBackup, "OneDrive backup is off on this computer.", "Go to OneDrive backup"));
            // Set up once is enough: turning something off later is a choice, not unfinished setup.
            if (items.Count == 0 && allKnown && _todoistConnectionLoaded && _todoistRulesLoaded && _gitHubConnectionLoaded)
                await _preferencesStore.UpdateAsync(value => value with { ShowSetupChecklist = false });
        }
        if (!SetupChecklist.SequenceEqual(items))
        {
            SetupChecklist.Clear();
            foreach (var item in items) SetupChecklist.Add(item);
        }
        OnPropertyChanged(nameof(HasSetupChecklist));
    }

    /// <summary>Linked apps are not all known while the first sync is unfinished or when the store cannot be read.</summary>
    private async Task<(IReadOnlySet<string> Apps, bool AllKnown)> ReadLinkedAppsAsync(string instanceId, string deviceId)
    {
        if (_store is not SqliteTaskStore store) return (new HashSet<string>(), false);
        try
        {
            return await Task.Run(async () =>
            {
                var apps = await store.GetPersonalCloudLinkedAppsAsync(instanceId);
                var firstSync = await store.GetPersonalCloudInitialSyncProgressAsync(instanceId, deviceId);
                return (apps, firstSync is not { IsComplete: false });
            });
        }
        catch (Microsoft.Data.Sqlite.SqliteException exception)
        {
            // Pairing has already succeeded; the list is only a reminder and is read again when Settings opens.
            System.Diagnostics.Trace.TraceWarning("Could not read linked apps for the setup list: {0}", exception.SqliteErrorCode);
            return (new HashSet<string>(), false);
        }
    }

    public async Task DismissSetupChecklistAsync()
    {
        await _preferencesStore.UpdateAsync(value => value with { ShowSetupChecklist = false });
        await RefreshSetupChecklistAsync();
    }
}
