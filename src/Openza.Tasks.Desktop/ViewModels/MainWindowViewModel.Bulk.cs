using Openza.Tasks.Core.Models;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Desktop.Dialogs;

namespace Openza.Tasks.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private IReadOnlyList<TaskBulkUndo> _taskBulkUndo = [];
    // The status message that the retained Undo belongs to. Any other message clears it, and the Undo with
    // it: once its status is gone there is no way to reach it.
    private string? _taskBulkUndoStatus;
    internal string LastBulkSummary { get; private set; } = string.Empty;
    private bool _taskBulkRunning;
    public bool CanUndoTaskBulkAction => _taskBulkUndo.Count > 0;
    public bool ShowUndoTaskBulkAction => CanUndoTaskBulkAction && !IsTaskActionBusy && StatusMessage == _taskBulkUndoStatus;
    public bool ShowStatusWarning => IsStatusMessagePersistent;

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
                ShowBulkStatusMessage(items, result.Undo, ActionFor(edit, labels));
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
                var action = _taskBulkUndo.All(entry => entry.DeletedTasks is not null) ? BulkAction.Restored : BulkAction.Undone;
                foreach (var entry in _taskBulkUndo.ToArray())
                {
                    var outcome = await _taskService.UndoTasksAsync([entry]);
                    results.AddRange(outcome);
                    if (outcome.All(item => item.Error is null))
                        remaining.Remove(entry);
                }
                ShowBulkStatusMessage(results, remaining, action);
                // Keep the open task open, as other refreshes do; it closes only if it is gone.
                await RefreshAsyncCore(SelectedTask?.Task.Id, preserveEditor: true);
            }, rethrow: true, reportError: false);
        }
        finally { _taskBulkRunning = false; }
        return results;
    }

    // A batch with failures stays until dismissed. The window decides how long the others stay.
    private void ShowBulkStatusMessage(IReadOnlyList<TaskBulkItemResult> items, IReadOnlyList<TaskBulkUndo> undo, BulkAction action)
    {
        var summary = BulkSummary(items, action);
        LastBulkSummary = summary;
        StatusMessage = summary;
        _taskBulkUndo = undo;
        _taskBulkUndoStatus = undo.Count > 0 ? summary : null;
        IsStatusMessagePersistent = items.Any(item => item.Error is not null);
        OnPropertyChanged(nameof(CanUndoTaskBulkAction));
        NotifyTaskBulkStatus();
    }

    /// <summary>
    /// Offers Undo after finishing one task. Undo reopens it, which for a repeating task also
    /// takes back the next round while it is unchanged.
    /// </summary>
    private void OfferCompletionUndo(TaskItem completed)
    {
        var reopen = new UpdateTaskRequest
        {
            TaskId = completed.Id,
            ExpectedRevision = completed.Revision,
            Completed = OptionalValue<bool>.Set(false),
        };
        _taskBulkUndo = [new TaskBulkUndo(completed.Id, completed.Title,
            [new TaskBulkEditUndo(reopen, completed.PlannedAt, completed.DeadlineAt, null)], null)];
        _taskBulkUndoStatus = "Task completed";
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

    internal enum BulkAction { Deleted, Restored, Undone, Completed, Reopened, Moved, Labels, Status, Priority, PlannedDate, Deadline }

    private static BulkAction ActionFor(UpdateTaskRequest? edit, TaskLabelChange? labels) =>
        edit is null ? BulkAction.Deleted :
        labels is not null ? BulkAction.Labels :
        edit.Completed.IsSpecified ? edit.Completed.Value ? BulkAction.Completed : BulkAction.Reopened :
        edit.Project.IsSpecified || edit.Space.IsSpecified ? BulkAction.Moved :
        edit.Status.IsSpecified ? BulkAction.Status :
        edit.Priority.IsSpecified ? BulkAction.Priority :
        edit.PlannedOn.IsSpecified ? BulkAction.PlannedDate : BulkAction.Deadline;

    internal static string BulkSummary(IReadOnlyList<TaskBulkItemResult> items, BulkAction action)
    {
        var skipped = items.Count(item => item.Error is not null);
        var unchanged = items.Count(item => item.Error is null && item.Unchanged);
        var changed = items.Count - skipped - unchanged;
        var tasks = $"{changed} {(changed == 1 ? "task" : "tasks")}";
        var result = changed == 0 ? "No tasks changed" : action switch
        {
            BulkAction.Deleted => $"{tasks} deleted",
            BulkAction.Restored => $"{tasks} restored",
            BulkAction.Undone => $"Change undone on {tasks}",
            BulkAction.Completed => $"{tasks} completed",
            BulkAction.Reopened => $"{tasks} reopened",
            BulkAction.Moved => $"{tasks} moved",
            BulkAction.Labels => $"Labels changed on {tasks}",
            BulkAction.Status => $"Status changed on {tasks}",
            BulkAction.Priority => $"Priority changed on {tasks}",
            BulkAction.PlannedDate => $"Planned date changed on {tasks}",
            _ => $"Deadline changed on {tasks}",
        };
        if (unchanged > 0) result += $", {unchanged} already set";
        if (skipped > 0) result += $", {skipped} skipped";
        return result;
    }
}
