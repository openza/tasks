using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Desktop.Commands;
using Openza.Tasks.Desktop.Dialogs;
using Openza.Tasks.Desktop.ViewModels;
using Openza.Tasks.Desktop.Views;

namespace Openza.Tasks.Desktop.Shell;

// The agreed key map (#218). Commands/ShortcutCatalog.cs says which keys mean what; this file
// says what each command does. A key that is held down acts once.
public sealed partial class MainWindow
{
    private readonly HashSet<Key> _heldShortcutKeys = [];

    private void InitializeShortcuts()
    {
        // Ctrl+Enter must reach the window before a notes box turns it into a new line.
        AddHandler(KeyDownEvent, OnShortcutKeyDownTunnel, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, (_, e) => _heldShortcutKeys.Remove(e.Key), RoutingStrategies.Tunnel, handledEventsToo: true);
        // A dialog opened by a key takes its key-up, so forget held keys whenever the window steps back.
        Deactivated += (_, _) => _heldShortcutKeys.Clear();
        // Keys read from the catalogue, so a tooltip never shows a key that does something else.
        ToolTip.SetTip(SyncNavigationButton, ShortcutCatalog.Tooltip("Sync now", ShortcutCatalog.SyncNow));
        ToolTip.SetTip(SettingsNavigationButton, ShortcutCatalog.Tooltip("Settings", ShortcutCatalog.OpenSettings));
    }

    private async Task ShowShortcutsAsync()
    {
        var focused = FocusManager?.GetFocusedElement() as InputElement;
        await new ShortcutsWindow(number => number <= ViewModel.NavigationItems.Count
            ? ViewModel.NavigationItems[number - 1].Title : null).ShowDialog(this);
        focused?.Focus();
    }

    private ShortcutCommand? MatchShortcut(KeyEventArgs e) =>
        ShortcutCatalog.Match(ShortcutScope.MainWindow, e.Key, e.PhysicalKey, e.KeyModifiers);

    private bool IsTyping => FocusManager?.GetFocusedElement() is TextBox;

    private async void OnShortcutKeyDownTunnel(object? sender, KeyEventArgs e)
    {
        if (MatchShortcut(e)?.Id == ShortcutCatalog.CompleteTask)
        {
            e.Handled = true;
            if (_heldShortcutKeys.Add(e.Key))
                await CompleteTaskFromKeyboardAsync();
        }
    }

    /// <summary>Runs a command from the agreed key map. Returns false when the key is not one of them.</summary>
    private async Task<bool> RunShortcutAsync(ShortcutCommand command, KeyEventArgs e)
    {
        if (!command.WorksWhileTyping && IsTyping)
            return false;

        e.Handled = true;
        if (!_heldShortcutKeys.Add(e.Key))
            return true;

        if (ShortcutCatalog.ListNumber(command.Id) is { } number)
        {
            await GoToSidebarListAsync(number);
            return true;
        }

        if (ShortcutCatalog.StatusIndex(command.Id) is { } statusIndex)
        {
            await SetStatusFromKeyboardAsync(statusIndex);
            return true;
        }

        switch (command.Id)
        {
            case ShortcutCatalog.AddProject:
                OnCreateProjectClicked(this, new RoutedEventArgs());
                break;
            case ShortcutCatalog.SyncNow:
                await ViewModel.RunTodoistSyncAsync();
                break;
            case ShortcutCatalog.ShowShortcuts:
                await ShowShortcutsAsync();
                break;
            case ShortcutCatalog.OpenSettings:
                await OpenSettingsAsync();
                break;
            case ShortcutCatalog.NextPane:
                MoveFocusBetweenAreas(forward: true);
                break;
            case ShortcutCatalog.PreviousPane:
                MoveFocusBetweenAreas(forward: false);
                break;
            case ShortcutCatalog.GoBack:
                if (ProjectBackButton.IsEffectivelyVisible && ViewModel.CanReturnFromProject)
                    OnProjectBackClicked(this, new RoutedEventArgs());
                break;
            case ShortcutCatalog.ScheduleToday:
                await ScheduleTodayFromKeyboardAsync();
                break;
            case ShortcutCatalog.MoveToProject:
                await MoveToProjectFromKeyboardAsync();
                break;
            case ShortcutCatalog.GoToProject:
                if (KeyboardTask() is { } task && await ViewModel.SaveSelectedAsync())
                    await GoToTaskProjectAsync(task);
                break;
            case ShortcutCatalog.RenameTask:
                await RenameFromKeyboardAsync();
                break;
            case ShortcutCatalog.DeleteTask:
                await DeleteFromKeyboardAsync();
                break;
            case ShortcutCatalog.Undo:
                await UndoFromKeyboardAsync();
                break;
            default:
                e.Handled = false;
                _heldShortcutKeys.Remove(e.Key);
                return false;
        }
        return true;
    }

    private bool CanActOnTasks => TaskWorkspace.IsVisible && !ViewModel.IsRecentlyDeletedView;

    private bool FocusInOpenTask => TaskEditor.IsKeyboardFocusWithin && ViewModel.SelectedTask is not null;

    /// <summary>The tasks a key acts on when two or more are selected, else empty.</summary>
    private IReadOnlyList<string> KeyboardSelection()
    {
        if (!CanActOnTasks || FocusInOpenTask) return [];
        var ids = ViewModel.IsCalendarTimelineView ? CalendarDayView.SelectedTaskIds : TaskList.SelectedTaskIds;
        return ids.Count >= 2 ? ids : [];
    }

    /// <summary>
    /// The one task a key acts on: the open task while the cursor is in it, otherwise the highlighted
    /// row (which, with no task open, is not open yet), otherwise the open task.
    /// </summary>
    private TaskListItemViewModel? KeyboardTask()
    {
        if (!CanActOnTasks) return null;
        if (FocusInOpenTask) return ViewModel.SelectedTask;
        if (!ViewModel.IsCalendarTimelineView && TaskList.SelectedTaskCount == 1 &&
            TaskList.SelectedItem is TaskListEntryViewModel { Task: { } row })
            return row;
        return ViewModel.SelectedTask;
    }

    private bool IsOpenTask(TaskListItemViewModel task) =>
        string.Equals(ViewModel.SelectedTask?.Task.Id, task.Task.Id, StringComparison.Ordinal);

    /// <summary>
    /// Runs a key's action on the highlighted row. When the row leaves the list (a new status, project or
    /// a delete), the row now in its place is highlighted, so the Inbox can be cleared key by key.
    /// </summary>
    private async Task KeepHighlightAsync(Func<Task> action)
    {
        var index = !ViewModel.IsCalendarTimelineView && TaskList.SelectedItem is TaskListEntryViewModel { Task: not null } entry
            ? TaskList.IndexFromContainer(TaskList.ContainerFromItem(entry) ?? TaskList) : -1;
        var hadRowFocus = TaskList.IsKeyboardFocusWithin;
        await action();
        if (index < 0 || ViewModel.SelectedTask is not null || TaskList.SelectedItem is TaskListEntryViewModel { Task: not null })
            return;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var rows = TaskList.ItemCount;
            for (var offset = 0; offset < rows; offset++)
            {
                foreach (var candidate in new[] { index + offset, index - offset - 1 })
                {
                    if (candidate < 0 || candidate >= rows ||
                        TaskList.Items[candidate] is not TaskListEntryViewModel { Task: not null } next)
                        continue;
                    _taskListKeyMove = true;
                    TaskList.SelectedItem = next;
                    _taskListKeyMove = false;
                    TaskList.ScrollIntoView(next);
                    if (hadRowFocus) TaskList.ContainerFromItem(next)?.Focus(NavigationMethod.Directional);
                    return;
                }
            }
        }, DispatcherPriority.Loaded);
    }

    private async Task GoToSidebarListAsync(int number)
    {
        if (number > ViewModel.NavigationItems.Count || !await ViewModel.SaveSelectedAsync())
            return;
        await NavigateToAsync(ViewModel.NavigationItems[number - 1]);
    }

    private async Task CompleteTaskFromKeyboardAsync()
    {
        if (KeyboardSelection() is { Count: >= 2 } ids)
        {
            var allDone = ids.All(id => ViewModel.TaskEntries.Any(entry => entry.Task?.Task.Id == id && entry.Task.Task.IsCompleted));
            await RunTaskBulkActionAsync(this, ids, allDone ? TaskBulkAction.Reopen : TaskBulkAction.Complete);
            return;
        }

        if (_taskCompletionInProgress || KeyboardTask() is not { } task)
            return;
        _taskCompletionInProgress = true;
        try
        {
            // The same operation as the ring, so repeats make their next round and Undo is offered.
            if (!await ViewModel.SaveSelectedAsync()) return;
            if (IsOpenTask(task)) await ViewModel.ToggleSelectedCompletionAsync();
            else await ViewModel.ToggleTaskCompletionAsync(task.Task);
        }
        finally { _taskCompletionInProgress = false; }
    }

    private async Task SetStatusFromKeyboardAsync(int statusIndex)
    {
        var status = statusIndex switch
        {
            1 => TaskItemStatus.Next,
            2 => TaskItemStatus.Waiting,
            3 => TaskItemStatus.Someday,
            _ => TaskItemStatus.Inbox,
        };
        if (KeyboardSelection() is { Count: >= 2 } ids)
        {
            await ApplyBulkEditFromKeyboardAsync(ids, edit => edit with
            {
                Status = OptionalValue<TaskWorkflowStatus>.Set(status.ToWorkflowStatus()),
            });
            return;
        }

        if (KeyboardTask() is { } task && await ViewModel.SaveSelectedAsync())
            await KeepHighlightAsync(() => ViewModel.SetTaskStatusFromRowAsync(task, status));
    }

    private async Task ScheduleTodayFromKeyboardAsync()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        if (KeyboardSelection() is { Count: >= 2 } ids)
        {
            await ApplyBulkEditFromKeyboardAsync(ids, edit => edit with { PlannedOn = OptionalValue<DateOnly?>.Set(today) });
            return;
        }

        if (KeyboardTask() is { } task && await ViewModel.SaveSelectedAsync())
            await KeepHighlightAsync(() => ViewModel.SetTaskDateFromRowAsync(task, today));
    }

    private async Task ApplyBulkEditFromKeyboardAsync(IReadOnlyList<string> ids, Func<UpdateTaskRequest, UpdateTaskRequest> change)
    {
        if (!await ViewModel.SaveSelectedAsync()) return;
        try
        {
            var result = await ViewModel.ApplyTaskBulkActionAsync(ids, change(new UpdateTaskRequest { TaskId = ids[0] }));
            await ShowBulkResultAsync(this, result, undo: false);
        }
        catch (Exception error)
        {
            await new ConfirmWindow("Could not apply bulk action", error.Message, "Close", false).ShowDialog<bool>(this);
        }
    }

    private async Task MoveToProjectFromKeyboardAsync()
    {
        if (KeyboardSelection() is { Count: >= 2 } ids)
        {
            await RunTaskBulkActionAsync(this, ids, TaskBulkAction.MoveToProject);
            return;
        }

        if (KeyboardTask() is not { } task || !await ViewModel.SaveSelectedAsync())
            return;
        if (IsOpenTask(task))
            ((ITaskEditorHost)this).OnDetailProjectPickerClicked(this, new RoutedEventArgs());
        else
            await KeepHighlightAsync(() => PickProjectForRowAsync(task));
    }

    private async Task RenameFromKeyboardAsync()
    {
        if (KeyboardSelection().Count >= 2 || KeyboardTask() is not { } task)
            return;
        if (!IsOpenTask(task) && !await SelectTaskAfterSavingAsync(task))
            return;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (TaskEditor.GetVisualDescendants().OfType<TextBox>()
                    .FirstOrDefault(box => Avalonia.Automation.AutomationProperties.GetName(box) == "Task title") is { IsReadOnly: false } title)
            {
                title.Focus(NavigationMethod.Tab);
                title.SelectAll();
            }
        }, DispatcherPriority.Loaded);
    }

    private async Task DeleteFromKeyboardAsync()
    {
        if (KeyboardSelection() is { Count: >= 2 } ids)
        {
            // Several tasks still ask first, as the bar at the bottom does.
            await RunTaskBulkActionAsync(this, ids, TaskBulkAction.Delete);
            return;
        }

        if (KeyboardTask() is not { } task)
            return;
        if (IsOpenTask(task))
            await ConfirmAndDeleteTaskAsync(task.Task, () => ViewModel.DeleteSelectedAsync(task.Task));
        else
            await KeepHighlightAsync(() => ConfirmAndDeleteTaskAsync(task.Task, () => ViewModel.DeleteTaskFromRowAsync(task)));
    }

    private async Task UndoFromKeyboardAsync()
    {
        // Only an Undo that is showing; a message that has gone takes its Undo with it.
        if (ViewModel.ShowUndoTaskBulkAction)
            await UndoTaskBulkActionAsync(this);
        else if (UndoTaskDeleteButton.IsEffectivelyVisible && ViewModel is { CanUndoTaskDeletion: true, TaskDeletionUndoId: { } id })
            await ChangeTrashAsync(id, permanently: false);
    }

    private void MoveFocusBetweenAreas(bool forward)
    {
        var areas = new List<Control> { NavigationList };
        if (TaskWorkspace.IsVisible)
        {
            if (ViewModel.IsCalendarTimelineView) areas.Add(CalendarDayView);
            else if (TaskList.IsEffectivelyVisible) areas.Add(TaskList);
            if (TaskEditor.IsEffectivelyVisible && ViewModel.SelectedTask is not null) areas.Add(TaskEditor);
        }

        var current = areas.FindIndex(area => area.IsKeyboardFocusWithin);
        var next = areas[((current < 0 ? (forward ? -1 : 0) : current) + (forward ? 1 : areas.Count - 1)) % areas.Count];
        FocusArea(next);
    }

    private void FocusArea(Control area)
    {
        if (area is ListBox list)
        {
            var row = list.SelectedItem is { } item ? list.ContainerFromItem(item) : list.ContainerFromIndex(0);
            if (row?.Focus(NavigationMethod.Tab) != true) list.Focus(NavigationMethod.Tab);
            return;
        }

        var first = area.GetVisualDescendants().OfType<InputElement>()
            .FirstOrDefault(element => element.Focusable && element.IsEffectivelyVisible && element.IsEffectivelyEnabled);
        if (first?.Focus(NavigationMethod.Tab) != true) area.Focus(NavigationMethod.Tab);
    }

    /// <summary>Escape does one step a press: close a selection, then the open task, then the search.</summary>
    private async Task StepBackAsync()
    {
        var searchFocused = SearchBox.IsKeyboardFocusWithin && !string.IsNullOrEmpty(ViewModel.SearchText);
        if (TaskWorkspace.IsVisible && !searchFocused && ActiveTaskListSelectionCount >= 2)
        {
            if (ViewModel.IsCalendarTimelineView) CalendarDayView.ClearTaskSelection();
            else TaskList.ClearTaskSelection();
            return;
        }

        if (TaskWorkspace.IsVisible && !searchFocused && ViewModel.SelectedTask is not null)
        {
            if (!await ViewModel.SaveSelectedAsync()) return;
            var focusList = TaskEditor.IsKeyboardFocusWithin;
            TaskList.SelectedItem = null;
            ViewModel.CloseTaskDetails();
            _connectedPaneOpen = false;
            UpdateWorkbenchLayout();
            if (focusList) TaskList.Focus(NavigationMethod.Tab);
            return;
        }

        if (TaskWorkspace.IsVisible && !string.IsNullOrEmpty(ViewModel.SearchText))
        {
            ViewModel.SearchText = string.Empty;
            _taskSearchTimer.Stop();
            await ViewModel.ApplySearchAsync();
        }
    }
}
