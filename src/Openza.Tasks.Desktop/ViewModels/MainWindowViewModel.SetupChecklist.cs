using System.Collections.ObjectModel;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Desktop.ViewModels;

public enum SetupChecklistTarget { AutomaticSync, Todoist, TodoistRules, MicrosoftToDo, GitHub, OneDriveBackup }

public sealed record SetupChecklistItem(SetupChecklistTarget Target, string Text, string ActionText);

/// <summary>What a newly paired computer still lacks, because pairing does not bring it over.</summary>
public sealed partial class MainWindowViewModel
{
    private bool _isGitHubConnected;

    public ObservableCollection<SetupChecklistItem> SetupChecklist { get; } = [];
    public bool HasSetupChecklist => IsPersonalCloudConnected && SetupChecklist.Count > 0;

    public async Task RefreshSetupChecklistAsync()
    {
        var preferences = _preferencesStore.Load();
        var items = new List<SetupChecklistItem>();
        if (preferences.ShowSetupChecklist && _personalCloudSetup?.CurrentConnection is { } current)
        {
            var linked = await ReadLinkedAppsAsync(current.InstanceId);
            if (!AutomaticSyncEnabled)
                items.Add(new(SetupChecklistTarget.AutomaticSync, "Automatic sync is off on this computer.", "Go to automatic sync"));
            if (linked.Contains(IntegrationIds.Todoist))
            {
                if (!IsTodoistConnected)
                    items.Add(new(SetupChecklistTarget.Todoist, "Connect Todoist to refresh Todoist-linked tasks.", "Go to Todoist"));
                if (HasNoTodoistRoutingRules)
                    items.Add(new(SetupChecklistTarget.TodoistRules, "Todoist rules are set on each computer. This one has none.", "Go to Todoist rules"));
            }
            if (linked.Contains(IntegrationIds.MicrosoftToDo) && preferences.MicrosoftToDoAccount is null)
                items.Add(new(SetupChecklistTarget.MicrosoftToDo, "Connect Microsoft To Do to refresh its linked tasks.", "Go to Microsoft To Do"));
            if (!_isGitHubConnected)
                items.Add(new(SetupChecklistTarget.GitHub, "GitHub is not connected on this computer. It is only needed to create issues from tasks.", "Go to GitHub"));
            if (!preferences.OneDriveEnabled)
                items.Add(new(SetupChecklistTarget.OneDriveBackup, "OneDrive backup is off on this computer.", "Go to OneDrive backup"));
        }
        if (!SetupChecklist.SequenceEqual(items))
        {
            SetupChecklist.Clear();
            foreach (var item in items) SetupChecklist.Add(item);
        }
        OnPropertyChanged(nameof(HasSetupChecklist));
    }

    private async Task<IReadOnlySet<string>> ReadLinkedAppsAsync(string instanceId)
    {
        if (_store is not SqliteTaskStore store) return new HashSet<string>();
        try { return await Task.Run(() => store.GetPersonalCloudLinkedAppsAsync(instanceId)); }
        catch (Microsoft.Data.Sqlite.SqliteException exception)
        {
            // Pairing has already succeeded; the list is only a reminder and is read again when Settings opens.
            System.Diagnostics.Trace.TraceWarning("Could not read linked apps for the setup list: {0}", exception.SqliteErrorCode);
            return new HashSet<string>();
        }
    }

    public async Task DismissSetupChecklistAsync()
    {
        await _preferencesStore.UpdateAsync(value => value with { ShowSetupChecklist = false });
        await RefreshSetupChecklistAsync();
    }
}
