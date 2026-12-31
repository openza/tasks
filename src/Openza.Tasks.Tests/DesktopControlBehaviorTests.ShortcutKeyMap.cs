using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Desktop.Commands;
using Openza.Tasks.Desktop.Dialogs;
using Openza.Tasks.Desktop.Shell;
using Openza.Tasks.Desktop.ViewModels;
using Openza.Tasks.Desktop.Views;

namespace Openza.Tasks.Tests;

// The agreed key map (#218), pressed as real keys in the main window.
public sealed partial class DesktopControlBehaviorTests
{
    private static async Task<TaskListEntryViewModel> OpenFirstTaskAsync(Context context)
    {
        var list = context.Window.FindControl<TaskListBox>("TaskList")!;
        var entry = context.Vm.TaskEntries.First(item => item.IsTask);
        await ClickSelectionTarget(context.Window, () => (ListBoxItem)list.ContainerFromItem(entry)!);
        await Until(() => context.Vm.SelectedTask?.Task.Id == entry.Task!.Task.Id);
        return entry;
    }

    private static TextBox EditorBox(Window window, string name) =>
        window.FindControl<TaskEditorView>("TaskEditor")!.GetVisualDescendants().OfType<TextBox>()
            .First(box => AutomationProperties.GetName(box) == name);

    [Fact]
    public Task Ctrl_enter_completes_the_open_task_even_from_notes_and_undo_reopens_it() => Run(async context =>
    {
        var window = context.Window;
        var entry = await OpenFirstTaskAsync(context);
        var id = entry.Task!.Task.Id;
        var notes = EditorBox(window, "Task notes");
        Assert.True(notes.Focus());
        var before = notes.Text;

        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.Control);
        await UntilAsync(async () => (await context.Store.GetTaskAsync(id))!.IsCompleted);
        Assert.Equal(before, (await context.Store.GetTaskAsync(id))!.Notes);
        window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.Control);

        // Ctrl+Z undoes only while Undo is showing; it is, so the task is reopened.
        await Until(() => context.Vm.ShowUndoTaskBulkAction);
        window.FindControl<TaskListBox>("TaskList")!.Focus();
        window.KeyPressQwerty(PhysicalKey.Z, RawInputModifiers.Control);
        await UntilAsync(async () => !(await context.Store.GetTaskAsync(id))!.IsCompleted);
    });

    [Fact]
    public Task Holding_ctrl_enter_completes_only_once() => Run(async context =>
    {
        var window = context.Window;
        var entry = await OpenFirstTaskAsync(context);
        var id = entry.Task!.Task.Id;
        for (var repeat = 0; repeat < 4; repeat++)
        {
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.Control);
            await Task.Delay(50);
        }
        await UntilAsync(async () => (await context.Store.GetTaskAsync(id))!.IsCompleted);
        await Task.Delay(200);
        Assert.True((await context.Store.GetTaskAsync(id))!.IsCompleted);
    });

    [Fact]
    public Task Ctrl_shift_number_sets_status_and_ctrl_t_schedules_today() => Run(async context =>
    {
        var window = context.Window;
        var entry = await OpenFirstTaskAsync(context);
        var id = entry.Task!.Task.Id;

        window.KeyPressQwerty(PhysicalKey.Digit3, RawInputModifiers.Control | RawInputModifiers.Shift);
        await UntilAsync(async () => (await context.Store.GetTaskAsync(id))!.Status == TaskItemStatus.Waiting);
        window.KeyReleaseQwerty(PhysicalKey.Digit3, RawInputModifiers.Control | RawInputModifiers.Shift);

        // Ctrl+T on a task planned for another day.
        var later = context.Vm.TaskEntries.First(item => item.Task?.Task.PlannedOn > DateOnly.FromDateTime(DateTime.Today));
        var list = window.FindControl<TaskListBox>("TaskList")!;
        await ClickSelectionTarget(window, () => (ListBoxItem)list.ContainerFromItem(later)!);
        await Until(() => context.Vm.SelectedTask?.Task.Id == later.Task!.Task.Id);
        window.KeyPressQwerty(PhysicalKey.T, RawInputModifiers.Control);
        await UntilAsync(async () => (await context.Store.GetTaskAsync(later.Task!.Task.Id))!.PlannedOn == DateOnly.FromDateTime(DateTime.Today));
        // Project and status stay as they were.
        var task = (await context.Store.GetTaskAsync(later.Task!.Task.Id))!;
        Assert.Equal("project", task.ProjectId);
        Assert.Equal(TaskItemStatus.Next, task.Status);
        Assert.Equal(TaskItemStatus.Waiting, (await context.Store.GetTaskAsync(id))!.Status);
    });

    [Fact]
    public Task Ctrl_number_goes_to_the_list_in_sidebar_order() => Run(async context =>
    {
        var window = context.Window;
        for (var number = 1; number <= Math.Min(9, context.Vm.NavigationItems.Count); number++)
        {
            var wanted = context.Vm.NavigationItems[number - 1];
            window.KeyPressQwerty(PhysicalKey.Digit0 + number, RawInputModifiers.Control);
            window.KeyReleaseQwerty(PhysicalKey.Digit0 + number, RawInputModifiers.Control);
            await Until(() => ReferenceEquals(context.Vm.SelectedSidebarNavigation, wanted) && !context.Vm.IsListPending);
        }
    });

    [Fact]
    public Task Delete_removes_the_highlighted_task_with_undo_but_not_while_typing() => Run(async context =>
    {
        var window = context.Window;
        var entry = await OpenFirstTaskAsync(context);
        var id = entry.Task!.Task.Id;

        var title = EditorBox(window, "Task title");
        Assert.True(title.Focus());
        title.CaretIndex = 0;
        window.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
        await Task.Delay(100);
        Assert.Contains(context.Vm.TaskEntries, item => item.Task?.Task.Id == id);

        await context.Vm.SaveSelectedAsync();
        window.FindControl<TaskListBox>("TaskList")!.ContainerFromItem(entry)!.Focus();
        window.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
        await Until(() => context.Vm.TaskEntries.All(item => item.Task?.Task.Id != id));
        window.KeyReleaseQwerty(PhysicalKey.Delete, RawInputModifiers.None);
        await Until(() => context.Vm.CanUndoTaskDeletion);
        window.KeyPressQwerty(PhysicalKey.Z, RawInputModifiers.Control);
        await Until(() => context.Vm.TaskEntries.Any(item => item.Task?.Task.Id == id));
    });

    [Fact]
    public Task Ctrl_s_with_nothing_open_does_not_sync() => Run(async context =>
    {
        var synced = false;
        context.Vm.PropertyChanged += (_, e) => synced |= e.PropertyName == nameof(context.Vm.IsSyncing);
        context.Window.KeyPressQwerty(PhysicalKey.S, RawInputModifiers.Control);
        await Task.Delay(100);
        Assert.False(synced);
    });

    [Theory]
    [InlineData(PhysicalKey.F5, RawInputModifiers.None)]
    [InlineData(PhysicalKey.R, RawInputModifiers.Control)]
    public Task F5_and_ctrl_r_sync(PhysicalKey key, RawInputModifiers modifiers) => Run(async context =>
    {
        var synced = false;
        context.Vm.PropertyChanged += (_, e) => synced |= e.PropertyName == nameof(context.Vm.IsSyncing);
        context.Window.KeyPressQwerty(key, modifiers);
        await Until(() => synced);
        // Let the sync finish before the window closes, so it does not report into a closed window.
        await Until(() => !context.Vm.IsSyncing && !context.Vm.IsBusy);
    });

    [Fact]
    public Task Escape_closes_the_open_task_first_and_the_search_next() => Run(async context =>
    {
        var window = context.Window;
        context.Vm.SearchText = "Control";
        await context.Vm.ApplySearchAsync();
        await OpenFirstTaskAsync(context);

        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        await Until(() => context.Vm.SelectedTask is null);
        Assert.Equal("Control", context.Vm.SearchText);

        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        await Until(() => context.Vm.SearchText.Length == 0);
    });

    [Fact]
    public Task Escape_in_an_open_date_calendar_closes_only_the_calendar_and_cancels_the_pick() => Run(async context =>
    {
        var window = context.Window;
        await OpenFirstTaskAsync(context);
        var picker = window.FindControl<TaskEditorView>("TaskEditor")!.GetVisualDescendants()
            .OfType<CalendarDatePicker>().First(item => item.Name == "DetailDatePicker");
        picker.SelectedDate = DateTime.Today;
        await Until(() => picker.IsEffectivelyVisible);
        picker.IsDropDownOpen = true;
        var popup = picker.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.Popup>().First();
        await Until(() => popup.IsOpen);
        // The theme puts a border around the calendar in its pop-up.
        var calendar = Assert.Single(popup.Child!.GetSelfAndVisualDescendants().OfType<Calendar>());
        Assert.Same(picker, MainWindow.OpenDatePickerOf(calendar));
        calendar.Focus();
        window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
        await Until(() => picker.SelectedDate == DateTime.Today.AddDays(1));

        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        await Until(() => !picker.IsDropDownOpen);
        Assert.Equal(DateTime.Today, picker.SelectedDate);
        Assert.NotNull(context.Vm.SelectedTask);
        Assert.Null(MainWindow.OpenDatePickerOf(calendar));

        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        await Until(() => context.Vm.SelectedTask is null);
    });

    [Fact]
    public Task Escape_closes_an_open_date_calendar_even_when_the_focus_never_reached_it() => Run(async context =>
    {
        // The first time a calendar opens on Windows its pop-up is not ready for the focus yet.
        var window = context.Window;
        var entry = await OpenFirstTaskAsync(context);
        var picker = window.FindControl<TaskEditorView>("TaskEditor")!.GetVisualDescendants()
            .OfType<CalendarDatePicker>().First(item => item.Name == "DetailDatePicker");
        await Until(() => picker.IsEffectivelyVisible);
        picker.IsDropDownOpen = true;
        var popup = picker.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.Popup>().First();
        await Until(() => popup.IsOpen);
        var row = window.FindControl<TaskListBox>("TaskList")!.ContainerFromItem(entry)!;
        row.Focus();
        Assert.Null(MainWindow.OpenDatePickerOf(row));

        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        await Until(() => !picker.IsDropDownOpen);
        Assert.NotNull(context.Vm.SelectedTask);
    });

    [Fact]
    public Task F2_opens_the_highlighted_task_with_its_title_ready_to_edit() => Run(async context =>
    {
        var window = context.Window;
        var entry = await OpenFirstTaskAsync(context);
        window.FindControl<TaskListBox>("TaskList")!.ContainerFromItem(entry)!.Focus();
        window.KeyPressQwerty(PhysicalKey.F2, RawInputModifiers.None);
        var title = EditorBox(window, "Task title");
        await Until(() => title.IsFocused);
        Assert.Equal(title.Text?.Length ?? 0, title.SelectionEnd - title.SelectionStart);
    });

    [Fact]
    public Task F6_moves_between_sidebar_list_and_task() => Run(async context =>
    {
        var window = context.Window;
        await OpenFirstTaskAsync(context);
        var navigation = window.FindControl<ListBox>("NavigationList")!;
        var list = window.FindControl<TaskListBox>("TaskList")!;
        var editor = window.FindControl<TaskEditorView>("TaskEditor")!;
        navigation.ContainerFromIndex(0)!.Focus();

        window.KeyPressQwerty(PhysicalKey.F6, RawInputModifiers.None);
        window.KeyReleaseQwerty(PhysicalKey.F6, RawInputModifiers.None);
        await Until(() => list.IsKeyboardFocusWithin);
        window.KeyPressQwerty(PhysicalKey.F6, RawInputModifiers.None);
        window.KeyReleaseQwerty(PhysicalKey.F6, RawInputModifiers.None);
        await Until(() => editor.IsKeyboardFocusWithin);
        window.KeyPressQwerty(PhysicalKey.F6, RawInputModifiers.Shift);
        window.KeyReleaseQwerty(PhysicalKey.F6, RawInputModifiers.Shift);
        await Until(() => list.IsKeyboardFocusWithin);
    });

    [Fact]
    public Task Changing_status_by_key_highlights_the_next_row_without_opening_it() => Run(async context =>
    {
        var window = context.Window;
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.NextActions));
        window.UpdateLayout();
        var list = window.FindControl<TaskListBox>("TaskList")!;
        var rows = context.Vm.TaskEntries.Where(item => item.IsTask).ToArray();
        Assert.True(rows.Length >= 2);
        list.SelectedItem = rows[0];
        list.ContainerFromItem(rows[0])!.Focus();
        context.Vm.CloseTaskDetails();
        await Until(() => context.Vm.SelectedTask is null);
        list.SelectedItem = rows[0];
        await Until(() => context.Vm.SelectedTask is null || context.Vm.SelectedTask.Task.Id == rows[0].Task!.Task.Id);
        context.Vm.CloseTaskDetails();
        list.ContainerFromItem(rows[0])!.Focus();

        window.KeyPressQwerty(PhysicalKey.Digit4, RawInputModifiers.Control | RawInputModifiers.Shift);
        await UntilAsync(async () => (await context.Store.GetTaskAsync(rows[0].Task!.Task.Id))!.Status == TaskItemStatus.Someday);
        await Until(() => list.SelectedItem is TaskListEntryViewModel { Task: { } next } && next.Task.Id == rows[1].Task!.Task.Id);
        Assert.Null(context.Vm.SelectedTask);
    });

    [Fact]
    public Task F1_lists_every_shortcut_with_spoken_names_and_escape_closes_it() => Run(async context =>
    {
        var window = context.Window;
        window.KeyPressQwerty(PhysicalKey.F1, RawInputModifiers.None);
        await Until(() => window.OwnedWindows.OfType<ShortcutsWindow>().Any());
        var dialog = window.OwnedWindows.OfType<ShortcutsWindow>().Single();
        dialog.UpdateLayout();
        var rows = dialog.GetVisualDescendants().OfType<ListBox>().SelectMany(list => list.Items.Cast<ShortcutRow>()).ToArray();
        var expectedLists = Math.Min(9, context.Vm.NavigationItems.Count);
        Assert.Equal(ShortcutCatalog.Commands.Count - 9 + expectedLists, rows.Length);
        Assert.Contains(rows, row => row.Name == $"Go to {context.Vm.NavigationItems[0].Title}" && row.Keys == "Ctrl+1");
        Assert.Contains(rows, row => row.Name == "Complete or reopen" && row.Keys == "Ctrl+Enter" && row.Spoken == "Control Enter");
        Assert.Contains(rows, row => row.Name == "Sync now" && row.Keys == "F5 or Ctrl+R");
        var item = dialog.GetVisualDescendants().OfType<ListBoxItem>().First();
        Assert.Equal("Add a task, Control N", AutomationProperties.GetName(item));

        dialog.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        await Until(() => !window.OwnedWindows.OfType<ShortcutsWindow>().Any());
    });
}
