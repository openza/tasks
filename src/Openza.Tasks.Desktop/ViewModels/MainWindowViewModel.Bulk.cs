using Openza.Tasks.Core.Models;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Desktop.Dialogs;

namespace Openza.Tasks.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private IReadOnlyList<TaskBulkUndo> _taskBulkUndo = [];
    // The status messages that the retained Undo and a failure-free batch belong to. Any other message
    // clears them, and the Undo with it: once its status is gone there is no way to reach it.
    private string? _taskBulkUndoStatus;
    private string? _taskBulkCleanStatus;
    private bool _taskBulkRunning;
    public bool CanUndoTaskBulkAction => _taskBulkUndo.Count > 0;
    public bool ShowUndoTaskBulkAction => CanUndoTaskBulkAction && !IsTaskActionBusy && StatusMessage == _taskBulkUndoStatus;
    public bool ShowStatusWarning => IsStatusMessagePersistent && StatusMessage != _taskBulkCleanStatus;

    internal async Task<IReadOnlyList<PickerOption>> BulkProjectsAsync() =>
        (await _taskService.ListProjectsAsync()).Select(project => new PickerOption(project.Id, project.Name)).ToArray();

    // How many of the selected tasks carry each label name.
    internal async Task<(int Tasks, IReadOnlyList<(string Name, int Tasks)> Labels)> BulkLabelCountsAsync(IReadOnlyList<string> ids)
    {
        var tasks = new List<TaskItem>();
        foreach (var id in ids.Distinct(StringComparer.Ordinal))
            if (await _store.GetTaskAsync(id) is { } task) tasks.Add(task);
        var names = (await GetSettingsLabelsAsync()).Select(label => label.Name)
            .Concat(tasks.SelectMany(task => task.Labels.Select(label => label.Name)))
            .Distinct(StringComparer.CurrentCultureIgnoreCase);
        return (tasks.Count, names.Select(name => (name, tasks.Count(task =>
            task.Labels.Any(label => string.Equals(label.Name, name, StringComparison.CurrentCultureIgnoreCase))))).ToArray());
    }

    internal async Task<IReadOnlyList<TaskBulkItemResult>> ApplyTaskBulkActionAsync(IReadOnlyList<string> ids, UpdateTaskRequest? edit,
        TaskLabelChange? labels = null)
    {
        IReadOnlyList<TaskBulkItemResult> items = [];
        // A second activation while one is running is dropped; an empty result means nothing ran.
        if (_taskBulkRunning) return items;
        _taskBulkRunning = true;
        try
        {
            await RunBusyAsync(async () =>
            {
                var result = edit is null ? await _taskService.DeleteTasksAsync(ids) : await _taskService.EditTasksAsync(ids, edit, labels: labels);
                items = result.Items;
                ShowBulkStatusMessage(items, result.Undo, persistent: true);
                await RefreshAsyncCore();
            }, rethrow: true, reportError: false);
        }
        finally { _taskBulkRunning = false; }
        return items;
    }

    internal async Task<IReadOnlyList<TaskBulkItemResult>> UndoTaskBulkActionAsync()
    {
        var results = new List<TaskBulkItemResult>();
        if (_taskBulkRunning || _taskBulkUndo.Count == 0) return results;
        _taskBulkRunning = true;
        try
        {
            await RunBusyAsync(async () =>
            {
                // One entry at a time, so only the entries that were undone are dropped.
                var remaining = _taskBulkUndo.ToList();
                foreach (var entry in _taskBulkUndo.ToArray())
                {
                    var outcome = await _taskService.UndoTasksAsync([entry]);
                    results.AddRange(outcome);
                    if (outcome.All(item => item.Error is null))
                        remaining.Remove(entry);
                }
                ShowBulkStatusMessage(results, remaining, persistent: remaining.Count > 0);
                await RefreshAsyncCore();
            }, rethrow: true, reportError: false);
        }
        finally { _taskBulkRunning = false; }
        return results;
    }

    private void ShowBulkStatusMessage(IReadOnlyList<TaskBulkItemResult> items, IReadOnlyList<TaskBulkUndo> undo, bool persistent)
    {
        var summary = BulkSummary(items);
        StatusMessage = summary;
        _taskBulkUndo = undo;
        _taskBulkUndoStatus = undo.Count > 0 ? summary : null;
        _taskBulkCleanStatus = items.All(item => item.Error is null) ? summary : null;
        IsStatusMessagePersistent = persistent;
        OnPropertyChanged(nameof(CanUndoTaskBulkAction));
        NotifyTaskBulkStatus();
    }

    private void DropTaskBulkUndo()
    {
        _taskBulkUndoStatus = null;
        if (_taskBulkUndo.Count == 0) return;
        _taskBulkUndo = [];
        OnPropertyChanged(nameof(CanUndoTaskBulkAction));
    }

    private void NotifyTaskBulkStatus()
    {
        OnPropertyChanged(nameof(ShowUndoTaskBulkAction));
        OnPropertyChanged(nameof(ShowStatusWarning));
    }

    internal static string BulkSummary(IReadOnlyList<TaskBulkItemResult> items)
    {
        var skipped = items.Count(item => item.Error is not null);
        var unchanged = items.Count(item => item.Error is null && item.Unchanged);
        var alreadySet = unchanged > 0 ? $", {unchanged} already set" : string.Empty;
        return $"{items.Count - skipped - unchanged} changed{alreadySet}, {skipped} skipped";
    }
}
