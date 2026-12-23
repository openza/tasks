using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Desktop.Dialogs;
using Openza.Tasks.Desktop.ViewModels;
using Openza.Tasks.Desktop.Views;

namespace Openza.Tasks.Desktop.Shell;

public sealed partial class MainWindow
{
    private bool _globalSearchOpen;

    private async void OnTaskBulkActionRequested(object? sender, TaskBulkAction action) =>
        await RunTaskBulkActionAsync(this, ViewModel.IsCalendarTimelineView
            ? CalendarDayView.SelectedTaskIds : TaskList.SelectedTaskIds, action);

    private async Task RunTaskBulkActionAsync(Window owner, IReadOnlyList<string> ids, TaskBulkAction action)
    {
        if (ids.Count < 2 || !await ViewModel.SaveSelectedAsync()) return;
        try
        {
            var edit = new UpdateTaskRequest { TaskId = ids[0] };
            TaskLabelChange? labelChange = null;
            switch (action)
            {
                case TaskBulkAction.MoveToProject:
                    var projects = await ViewModel.BulkProjectsAsync();
                    var project = await PickAsync("Move to project", [new("", "No project"), .. projects]);
                    if (project is null) return;
                    edit = edit with { Project = OptionalValue<string?>.Set(project.Length == 0 ? null : project) };
                    break;
                case TaskBulkAction.MoveToSpace:
                    var space = await PickAsync("Move to space", ViewModel.EditableSpaceItems
                        .Where(item => item.SpaceId is not null).Select(item => new PickerOption(item.SpaceId!, item.Title)).ToArray());
                    if (space is null) return;
                    edit = edit with { Space = OptionalValue<string?>.Set(space) };
                    break;
                case TaskBulkAction.Status:
                    var status = await PickAsync("Set status", Enum.GetValues<TaskWorkflowStatus>()
                        .Select(item => new PickerOption(item.ToString(), item.ToString())).ToArray());
                    if (status is null) return;
                    edit = edit with { Status = OptionalValue<TaskWorkflowStatus>.Set(Enum.Parse<TaskWorkflowStatus>(status)) };
                    break;
                case TaskBulkAction.Labels:
                    var (count, labels) = await ViewModel.BulkLabelCountsAsync(ids);
                    labelChange = await LabelPickerWindow.ForSelection(labels, count).ShowDialog<TaskLabelChange?>(owner);
                    if (labelChange is null || labelChange.Add.Count + labelChange.Remove.Count == 0) return;
                    break;
                case TaskBulkAction.Priority:
                    var priority = await PickAsync("Set priority", [new("1", "P1"), new("2", "P2"), new("3", "P3"), new("4", "P4")]);
                    if (priority is null) return;
                    edit = edit with { Priority = OptionalValue<int>.Set(int.Parse(priority, System.Globalization.CultureInfo.InvariantCulture)) };
                    break;
                case TaskBulkAction.Dates:
                    var dateKind = await PickAsync("Dates", [new("plan", "Set planned date"), new("deadline", "Set deadline"),
                        new("clear-plan", "Clear planned date"), new("clear-deadline", "Clear deadline")]);
                    if (dateKind is null) return;
                    DateOnly? date = null;
                    if (!dateKind.StartsWith("clear-", StringComparison.Ordinal))
                    {
                        date = await PickBulkDateAsync(owner);
                        if (date is null) return;
                    }
                    edit = dateKind.EndsWith("plan", StringComparison.Ordinal)
                        ? edit with { PlannedOn = OptionalValue<DateOnly?>.Set(date) }
                        : edit with { DeadlineOn = OptionalValue<DateOnly?>.Set(date) };
                    break;
                case TaskBulkAction.Complete:
                case TaskBulkAction.Reopen:
                    edit = edit with { Completed = OptionalValue<bool>.Set(action == TaskBulkAction.Complete) };
                    break;
                case TaskBulkAction.Delete:
                    if (!await new ConfirmWindow("Delete tasks?", $"Delete {ids.Count} selected tasks and their subtasks?", "Delete", showCancel: true).ShowDialog<bool>(owner))
                        return;
                    break;
            }
            var result = await ViewModel.ApplyTaskBulkActionAsync(ids, action == TaskBulkAction.Delete ? null : edit, labelChange);
            await ShowBulkResultAsync(owner, result, undo: false);
        }
        catch (Exception error)
        {
            await new ConfirmWindow("Could not apply bulk action", error.Message, "Close", false).ShowDialog<bool>(owner);
        }

        Task<string?> PickAsync(string title, IReadOnlyList<PickerOption> options) =>
            new OptionPickerWindow(title, "", options, null).ShowDialog<string?>(owner);
    }

    private async void OnUndoTaskBulkActionClicked(object? sender, RoutedEventArgs e)
        => await UndoTaskBulkActionAsync(this);

    private async Task UndoTaskBulkActionAsync(Window owner)
    {
        try { await ShowBulkResultAsync(owner, await ViewModel.UndoTaskBulkActionAsync(), undo: true); }
        catch (Exception error)
        {
            await new ConfirmWindow("Could not undo bulk action", error.Message, "Close", false).ShowDialog<bool>(owner);
        }
    }

    private Task ShowBulkResultAsync(Window owner, IReadOnlyList<TaskBulkItemResult> results, bool undo)
    {
        if (results.Count == 0)
        {
            // Nothing ran. If the Undo is gone, take its button away too.
            if (undo && !ViewModel.CanUndoTaskBulkAction) (owner as GlobalSearchWindow)?.HideBulkUndo();
            return Task.CompletedTask;
        }
        if (owner is GlobalSearchWindow search)
            search.ShowBulkStatus(MainWindowViewModel.BulkSummary(results), ViewModel.ShowUndoTaskBulkAction);
        var failures = results.Where(item => item.Error is not null).ToArray();
        return failures.Length == 0 ? Task.CompletedTask :
            new ConfirmWindow(undo ? "Bulk Undo results" : "Bulk action results",
                $"{MainWindowViewModel.BulkSummary(results)}.\n" +
                string.Join("\n", failures.Select(item => $"{item.Title}: {item.Error}")), "Close", false).ShowDialog<bool>(owner);
    }

    private static Task<DateOnly?> PickBulkDateAsync(Window owner)
    {
        var date = new CalendarDatePicker { SelectedDate = DateTime.Today };
        AutomationProperties.SetName(date, "Task date");
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var apply = new Button { Content = "Apply", IsDefault = true };
        var dialog = new Window
        {
            Title = "Set task date", SizeToContent = SizeToContent.WidthAndHeight, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel { Margin = new Avalonia.Thickness(16), Spacing = 8,
                Children = { date, new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8, Children = { cancel, apply } } } },
        };
        cancel.Click += (_, _) => dialog.Close(null);
        apply.Click += (_, _) => dialog.Close(date.SelectedDate is { } value ? DateOnly.FromDateTime(value) : (DateOnly?)null);
        return dialog.ShowDialog<DateOnly?>(owner);
    }
}
