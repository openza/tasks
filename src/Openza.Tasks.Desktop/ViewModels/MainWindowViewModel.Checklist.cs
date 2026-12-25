using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Desktop.ViewModels;

/// <summary>
/// The open task's checklist (openza/tasks#206): plain lines to tick, add, rename, move and
/// delete. Items are child tasks with status None, in the parent's space and project, so they
/// never show in a list of their own. Todoist subtasks stay read-only: they can be ticked, and
/// moved in Openza only. "Turn into project" makes a project from a task whose checklist grew.
/// </summary>
public sealed partial class MainWindowViewModel
{
    /// <summary>True when the open task is one of Openza's own top-level tasks, so it takes new items.</summary>
    public bool CanAddChecklistItem => SelectedTask?.Task is { } task && task.ParentId is null &&
        !TaskFieldCapabilities.IsProviderLinked(task) && !IsRecentlyDeletedView;

    /// <summary>The checklist shows when the task has items, or can take its first one.</summary>
    public bool ShowChecklist => HasSubtasks || CanAddChecklistItem;

    public bool CanTurnSelectedTaskIntoProject => HasSubtasks && SelectedTask?.Task.ParentId is null &&
        !IsRecentlyDeletedView && Subtasks.Any(item => !TaskFieldCapabilities.IsProviderLinked(item.Task));

    public static bool CanEditChecklistItem(TaskListItemViewModel item) => !TaskFieldCapabilities.IsProviderLinked(item.Task);

    private void NotifyChecklistChanged()
    {
        OnPropertyChanged(nameof(CanAddChecklistItem));
        OnPropertyChanged(nameof(ShowChecklist));
        OnPropertyChanged(nameof(CanTurnSelectedTaskIntoProject));
    }

    /// <summary>Adds an item at the bottom of the open task's checklist. Returns false if nothing was added.</summary>
    public async Task<bool> AddChecklistItemAsync(string title)
    {
        var text = title.Trim();
        if (text.Length == 0 || !CanAddChecklistItem || SelectedTask?.Task is not { } parent) return false;
        return await RunBusyAsync(async () =>
        {
            await _taskService.AddChecklistItemAsync(parent.Id, text);
            await RefreshAsyncCore(parent.Id, preserveEditor: true);
        }, showBusy: false);
    }

    /// <summary>Renames an item. Empty text, or the same text, changes nothing.</summary>
    public async Task<bool> RenameChecklistItemAsync(TaskListItemViewModel item, string title)
    {
        var text = title.Trim();
        if (text.Length == 0 || text == item.Task.Title.Trim() || !CanEditChecklistItem(item)) return false;
        var parentId = SelectedTask?.Task.Id;
        return await RunBusyAsync(async () =>
        {
            await _taskService.UpdateTaskFromSnapshotAsync(new UpdateTaskRequest
            {
                TaskId = item.Task.Id,
                ExpectedRevision = item.Task.Revision,
                Title = OptionalValue<string?>.Set(text),
            }, item.Task);
            await RefreshAsyncCore(parentId, preserveEditor: true);
        }, showBusy: false);
    }

    public async Task<bool> MoveChecklistItemAsync(TaskListItemViewModel item, ChecklistMove move)
    {
        var parentId = SelectedTask?.Task.Id;
        return await RunBusyAsync(async () =>
        {
            await _taskService.MoveChecklistItemAsync(item.Task.Id, move, expectedRevision: item.Task.Revision);
            await RefreshAsyncCore(parentId, preserveEditor: true);
        }, showBusy: false);
    }

    /// <summary>Deletes an item (and anything under it); the status message offers Undo.</summary>
    public async Task DeleteChecklistItemAsync(TaskListItemViewModel item)
    {
        if (!CanEditChecklistItem(item)) return;
        var parentId = SelectedTask?.Task.Id;
        await RunBusyAsync(async () =>
        {
            await _taskService.DeleteTaskFromSnapshotAsync(item.Task);
            ShowTaskDeletionUndo(item.Task.Id, "Item deleted", parentId);
            await RefreshAsyncCore(parentId, preserveEditor: true);
        }, showBusy: false);
    }

    /// <summary>What Turn into project would do with the open task, for the confirmation.</summary>
    public Task<TaskToProjectPlan> PreviewTurnSelectedTaskIntoProjectAsync() =>
        _taskService.PreviewTaskToProjectAsync(SelectedTask!.Task.Id, SelectedTask.Task.Revision);

    /// <summary>
    /// Turns the open task into a project. The list stays where it is; the message says what
    /// happened. Returns the new project's id, or null when nothing changed.
    /// </summary>
    public async Task<string?> TurnSelectedTaskIntoProjectAsync()
    {
        if (SelectedTask?.Task is not { } task || _backupService.Value is not { } backup) return null;
        string? projectId = null;
        await RunBusyAsync(async () =>
        {
            var result = await _taskService.TurnTaskIntoProjectAsync(task.Id, task.Revision, backup);
            projectId = result.ProjectId;
            await RefreshAsyncCore(result.OriginalDeleted ? null : task.Id, preserveEditor: !result.OriginalDeleted);
            StatusMessage = TurnIntoProjectMessage(result);
        });
        return projectId;
    }

    internal static string TurnIntoProjectMessage(TaskToProjectResult result)
    {
        var moved = result.Plan.Moves.Count(move => move.ParentId is null);
        var text = $"Project \"{result.Plan.ProjectName}\" created with {moved} {(moved == 1 ? "task" : "tasks")}.";
        if (result.Plan.Kept.Count > 0)
            text += $" {result.Plan.Kept.Count} {(result.Plan.Kept.Count == 1 ? "item stays" : "items stay")} with the task in {result.Plan.Kept[0].LinkedTo}.";
        if (result.Plan.LinkedTo is { } linkedTo)
            text += $" The original stays in {linkedTo}.";
        else if (result.Plan.NotCarriedOver.Count > 0)
            text += $" Not carried over: {string.Join(", ", result.Plan.NotCarriedOver)}.";
        return text;
    }
}
