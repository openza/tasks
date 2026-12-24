using System.Collections.ObjectModel;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Desktop.Services;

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
    private int _setupChecklistTurn;

    public ObservableCollection<SetupChecklistItem> SetupChecklist { get; } = [];
    public bool HasSetupChecklist => IsPersonalCloudConnected && SetupChecklist.Count > 0;

    public async Task RefreshSetupChecklistAsync()
    {
        // A later read, Done or another connection makes this one outdated.
        var turn = ++_setupChecklistTurn;
        DesktopPreferences preferences;
        try { preferences = _preferencesStore.Load(); }
        catch (Exception exception) when (IsSettingsStorageError(exception))
        {
            TraceSetupChecklistStorage(exception);
            return;
        }
        var items = new List<SetupChecklistItem>();
        if (preferences.ShowSetupChecklist && _personalCloudSetup?.CurrentConnection is { } current)
        {
            var (linked, allKnown) = await ReadLinkedAppsAsync(current.InstanceId, current.DeviceId);
            var connected = _personalCloudSetup.CurrentConnection;
            if (turn != _setupChecklistTurn || connected?.InstanceId != current.InstanceId || connected.DeviceId != current.DeviceId) return;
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
                await TrySaveSetupChecklistAsync(show: false);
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
            return await Task.Run(() => ReadLinkedAppsAsync(
                () => store.GetPersonalCloudLinkedAppsAsync(instanceId),
                () => store.GetPersonalCloudInitialSyncProgressAsync(instanceId, deviceId)));
        }
        catch (Microsoft.Data.Sqlite.SqliteException exception)
        {
            // Pairing has already succeeded; the list is only a reminder and is read again when Settings opens.
            System.Diagnostics.Trace.TraceWarning("Could not read linked apps for the setup list: {0}", exception.SqliteErrorCode);
            return (new HashSet<string>(), false);
        }
    }

    internal static async Task<(IReadOnlySet<string> Apps, bool AllKnown)> ReadLinkedAppsAsync(
        Func<Task<IReadOnlySet<string>>> readApps, Func<Task<PersonalCloudInitialSyncProgress?>> readFirstSync)
    {
        // Progress first: a first sync that finishes in between cannot then count missing apps as known.
        var firstSync = await readFirstSync();
        var apps = await readApps();
        return (apps, firstSync is not { IsComplete: false });
    }

    public async Task DismissSetupChecklistAsync()
    {
        if (!await EndSetupChecklistAsync())
            SetPersistentStatusMessage("Could not hide the setup list because settings could not be saved.");
    }

    private async Task<bool> EndSetupChecklistAsync()
    {
        var saved = await TrySaveSetupChecklistAsync(show: false);
        await RefreshSetupChecklistAsync();
        return saved;
    }

    /// <summary>The list is only a reminder, so a settings file that cannot be written never fails the action around it.</summary>
    private async Task<bool> TrySaveSetupChecklistAsync(bool show)
    {
        try
        {
            await _preferencesStore.UpdateAsync(value => value with { ShowSetupChecklist = show });
            return true;
        }
        catch (Exception exception) when (IsSettingsStorageError(exception))
        {
            TraceSetupChecklistStorage(exception);
            return false;
        }
    }

    private static bool IsSettingsStorageError(Exception exception) => exception is IOException or UnauthorizedAccessException;

    private static void TraceSetupChecklistStorage(Exception exception) =>
        System.Diagnostics.Trace.TraceWarning("Could not use the setup list setting: {0}", exception.GetType().Name);
}
