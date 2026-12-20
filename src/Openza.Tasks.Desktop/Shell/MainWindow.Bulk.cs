using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Desktop.Dialogs;

namespace Openza.Tasks.Desktop.Shell;

public sealed partial class MainWindow
{
    private async void OnTaskBulkActionsClicked(object? sender, RoutedEventArgs e) =>
        await ShowTaskBulkActionsAsync(this, ViewModel.IsCalendarTimelineView
            ? CalendarDayView.SelectedTaskIds : TaskList.SelectedTaskIds);

    private async Task ShowTaskBulkActionsAsync(Window owner, IReadOnlyList<string> ids)
    {
        if (ids.Count < 2 || !await ViewModel.SaveSelectedAsync()) return;
        try
        {
            var action = await PickAsync("Bulk actions",
                [new("project", "Move to project"), new("space", "Move to space"), new("status", "Status"),
                 new("labels", "Labels"), new("priority", "Priority"), new("dates", "Dates"),
                 new("complete", "Complete"), new("reopen", "Reopen"), new("delete", "Delete")]);
            if (action is null) return;
            var edit = new UpdateTaskRequest { TaskId = ids[0] };
            switch (action)
            {
                case "project":
                    var projects = await ViewModel.BulkProjectsAsync();
                    var project = await PickAsync("Move to project", [new("", "No project"), .. projects]);
                    if (project is null) return;
                    edit = edit with { Project = OptionalValue<string?>.Set(project.Length == 0 ? null : project) };
                    break;
                case "space":
                    var space = await PickAsync("Move to space", ViewModel.EditableSpaceItems
                        .Where(item => item.SpaceId is not null).Select(item => new PickerOption(item.SpaceId!, item.Title)).ToArray());
                    if (space is null) return;
                    edit = edit with { Space = OptionalValue<string?>.Set(space) };
                    break;
                case "status":
                    var status = await PickAsync("Set status", Enum.GetValues<TaskWorkflowStatus>()
                        .Select(item => new PickerOption(item.ToString(), item.ToString())).ToArray());
                    if (status is null) return;
                    edit = edit with { Status = OptionalValue<TaskWorkflowStatus>.Set(Enum.Parse<TaskWorkflowStatus>(status)) };
                    break;
                case "labels":
                    var available = await ViewModel.GetSettingsLabelsAsync();
                    var labels = await new LabelPickerWindow(available.Select(label => label.Name), []).ShowDialog<string?>(owner);
                    if (labels is null) return;
                    edit = edit with { Labels = OptionalValue<IReadOnlyList<string>>.Set(labels.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) };
                    break;
                case "priority":
                    var priority = await PickAsync("Set priority", [new("1", "P1"), new("2", "P2"), new("3", "P3"), new("4", "P4")]);
                    if (priority is null) return;
                    edit = edit with { Priority = OptionalValue<int>.Set(int.Parse(priority, System.Globalization.CultureInfo.InvariantCulture)) };
                    break;
                case "dates":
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
                case "complete":
                case "reopen":
                    edit = edit with { Completed = OptionalValue<bool>.Set(action == "complete") };
                    break;
                case "delete":
                    if (!await new ConfirmWindow("Delete tasks?", $"Delete {ids.Count} selected tasks and their subtasks?").ShowDialog<bool>(owner))
                        return;
                    break;
            }
            var result = await ViewModel.ApplyTaskBulkActionAsync(ids, action == "delete" ? null : edit);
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
    {
        try { await ShowBulkResultAsync(this, await ViewModel.UndoTaskBulkActionAsync(), undo: true); }
        catch (Exception error)
        {
            await new ConfirmWindow("Could not undo bulk action", error.Message, "Close", false).ShowDialog<bool>(this);
        }
    }

    private static Task ShowBulkResultAsync(Window owner, IReadOnlyList<TaskBulkItemResult> results, bool undo)
    {
        var failures = results.Where(item => item.Error is not null).ToArray();
        return failures.Length == 0 ? Task.CompletedTask :
            new ConfirmWindow(undo ? "Bulk Undo results" : "Bulk action results",
                $"{results.Count - failures.Length} changed, {failures.Length} skipped.\n" +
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
