using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Desktop.Dialogs;

namespace Openza.Tasks.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private IReadOnlyList<TaskBulkUndo> _taskBulkUndo = [];
    public bool CanUndoTaskBulkAction => _taskBulkUndo.Count > 0;

    internal async Task<IReadOnlyList<PickerOption>> BulkProjectsAsync() =>
        (await _taskService.ListProjectsAsync()).Select(project => new PickerOption(project.Id, project.Name)).ToArray();

    internal async Task<IReadOnlyList<TaskBulkItemResult>> ApplyTaskBulkActionAsync(IReadOnlyList<string> ids, UpdateTaskRequest? edit)
    {
        IReadOnlyList<TaskBulkItemResult> items = [];
        await RunBusyAsync(async () =>
        {
            var result = edit is null ? await _taskService.DeleteTasksAsync(ids) : await _taskService.EditTasksAsync(ids, edit);
            items = result.Items;
            _taskBulkUndo = result.Undo;
            StatusMessage = BulkSummary(items);
            IsStatusMessagePersistent = true;
            OnPropertyChanged(nameof(CanUndoTaskBulkAction));
            await RefreshAsyncCore();
        }, rethrow: true, reportError: false);
        return items;
    }

    internal async Task<IReadOnlyList<TaskBulkItemResult>> UndoTaskBulkActionAsync()
    {
        IReadOnlyList<TaskBulkItemResult> results = [];
        await RunBusyAsync(async () =>
        {
            var undo = _taskBulkUndo;
            _taskBulkUndo = [];
            OnPropertyChanged(nameof(CanUndoTaskBulkAction));
            results = await _taskService.UndoTasksAsync(undo);
            StatusMessage = BulkSummary(results);
            await RefreshAsyncCore();
        }, rethrow: true, reportError: false);
        return results;
    }

    internal static string BulkSummary(IReadOnlyList<TaskBulkItemResult> items)
    {
        var changed = items.Count(item => item.Error is null);
        return $"{changed} changed, {items.Count - changed} skipped";
    }
}
