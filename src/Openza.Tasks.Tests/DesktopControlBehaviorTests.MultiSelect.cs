using Openza.Tasks.Core.Models;
using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Openza.Tasks.Application.Tasks;
using Avalonia.VisualTree;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Desktop.Dialogs;
using Openza.Tasks.Desktop.ViewModels;
using Openza.Tasks.Desktop.Views;

namespace Openza.Tasks.Tests;

public sealed partial class DesktopControlBehaviorTests
{
    [Fact]
    public Task Multi_select_task_rows_hides_details_without_completing_tasks() => Run(async context =>
    {
        var window = context.Window;
        var list = window.FindControl<TaskListBox>("TaskList")!;
        var details = window.FindControl<Border>("DetailsPane")!;
        var bar = window.FindControl<Border>("TaskSelectionBar")!;
        var entries = context.Vm.TaskEntries.Where(entry => entry.IsTask).ToArray();
        var first = entries[0];
        var second = entries[1];
        await ClickSelectionTarget(window, () => (ListBoxItem)list.ContainerFromItem(first)!);
        await Until(() => details.IsVisible);

        var select = () => ((ListBoxItem)list.ContainerFromItem(second)!).GetVisualDescendants()
            .OfType<TaskSelectionCheckBox>().Single();
        await ClickSelectionTarget(window, select);
        Assert.Equal($"Select {second.Task!.Title}", AutomationProperties.GetName(select()));
        Assert.True(select().IsChecked);
        Assert.Equal(2, list.SelectedTaskCount);
        Assert.False(details.IsVisible);
        Assert.True(bar.IsVisible);
        Assert.Equal("2 selected", window.FindControl<TextBlock>("TaskSelectionCount")!.Text);
        var actions = bar.GetVisualDescendants().OfType<Button>().ToArray();
        Assert.Equal(new[] { "Move to project", "Move to space", "Status", "Labels", "Priority", "Dates", "Complete", "Reopen", "Delete" },
            actions.Select(button => button.Content));
        Assert.All(actions, button => Assert.True(button.Focusable));
        Assert.False((await context.Store.GetTaskAsync(second.Task.Task.Id))!.IsCompleted);

        await ClickSelectionTarget(window, () => (ListBoxItem)list.ContainerFromItem(second)!, RawInputModifiers.Control);
        Assert.Equal(1, list.SelectedTaskCount);
        await ClickSelectionTarget(window, () => (ListBoxItem)list.ContainerFromItem(entries[^1])!, RawInputModifiers.Shift);
        Assert.True(list.SelectedTaskCount >= 2);
        window.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.Control);
        Assert.Equal(entries.Length, list.SelectedTaskCount);
        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        await Until(() => list.SelectedTaskCount == 0 && !bar.IsVisible && context.Vm.SelectedTask is null);
        Assert.False(details.IsVisible);
    });

    [Fact]
    public Task Multi_select_bulk_complete_button_works_from_the_keyboard() => Run(async context =>
    {
        var window = context.Window;
        var list = window.FindControl<TaskListBox>("TaskList")!;
        var entries = context.Vm.TaskEntries.Where(entry => entry.IsTask).Take(2).ToArray();
        await ClickSelectionTarget(window, () => (ListBoxItem)list.ContainerFromItem(entries[0])!);
        await ClickSelectionTarget(window, () => (ListBoxItem)list.ContainerFromItem(entries[1])!, RawInputModifiers.Control);
        var button = FindButton(window.FindControl<TaskBulkActionBar>("TaskBulkActions")!, "Complete");
        Assert.True(button.Focus());
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        await UntilAsync(async () => (await context.Store.GetTaskAsync(entries[0].Task!.Task.Id))!.IsCompleted &&
            (await context.Store.GetTaskAsync(entries[1].Task!.Task.Id))!.IsCompleted);
    });

    [Fact]
    public Task Global_search_bulk_undo_works_without_closing_the_dialog() => Run(async context =>
    {
        var window = context.Window;
        window.KeyPressQwerty(PhysicalKey.K, RawInputModifiers.Control);
        await Until(() => window.OwnedWindows.OfType<GlobalSearchWindow>().Any());
        var dialog = window.OwnedWindows.OfType<GlobalSearchWindow>().Single();
        dialog.FindControl<TextBox>("SearchBox")!.Text = "Control test";
        var list = dialog.FindControl<TaskListBox>("TaskResultsList")!;
        await Until(() => list.ItemCount >= 2);
        var results = list.Items.Cast<GlobalSearchResult>().Take(2).ToArray();
        await ClickSelectionTarget(dialog, () => (ListBoxItem)list.ContainerFromItem(results[0])!);
        await ClickSelectionTarget(dialog, () => (ListBoxItem)list.ContainerFromItem(results[1])!, RawInputModifiers.Control);
        Click(dialog.FindControl<TaskBulkActionBar>("SearchBulkActions")!, "Complete");
        var undo = dialog.FindControl<Button>("SearchBulkUndo")!;
        var status = dialog.FindControl<Border>("SearchBulkStatus")!;
        await Until(() => status.IsVisible && undo.IsVisible);
        Assert.Equal("2 tasks completed", dialog.FindControl<TextBlock>("SearchBulkStatusText")!.Text);
        Assert.False(window.FindControl<Border>("StatusOverlay")!.IsVisible);
        Assert.True(undo.Focus());
        dialog.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        await Until(() => !undo.IsVisible);
        foreach (var result in results)
            Assert.False((await context.Store.GetTaskAsync(result.Id))!.IsCompleted);
        Assert.True(dialog.IsVisible);
        Assert.False(context.Vm.CanUndoTaskBulkAction);
        dialog.Close();
    });

    [Fact]
    public Task Multi_select_search_results_extends_and_shrinks_with_arrows_and_disables_open() => Run(async context =>
    {
        var results = Enumerable.Range(1, 4).Select(i => new GlobalSearchResult { Id = $"task-{i}", Title = $"Task {i}" }).ToArray();
        var dialog = new GlobalSearchWindow((_, _, _) => Task.FromResult<IReadOnlyList<GlobalSearchResult>>(results));
        var closed = dialog.ShowDialog<GlobalSearchResult?>(context.Window);
        dialog.FindControl<TextBox>("SearchBox")!.Text = "task";
        var list = dialog.FindControl<TaskListBox>("TaskResultsList")!;
        var open = dialog.FindControl<Button>("OpenResultButton")!;
        await Until(() => open.IsEnabled);
        await ClickSelectionTarget(dialog, () => (ListBoxItem)list.ContainerFromItem(results[0])!);
        windowKey(PhysicalKey.ArrowDown, RawInputModifiers.Shift);
        Assert.Equal(2, list.SelectedTaskCount);
        Assert.False(open.IsEnabled);
        windowKey(PhysicalKey.ArrowDown, RawInputModifiers.Shift);
        Assert.Equal(3, list.SelectedTaskCount);
        windowKey(PhysicalKey.ArrowUp, RawInputModifiers.Shift);
        Assert.Equal(2, list.SelectedTaskCount);
        Assert.Equal("2 selected", dialog.FindControl<TextBlock>("SearchSelectionCount")!.Text);

        windowKey(PhysicalKey.Escape, RawInputModifiers.None);
        Assert.Equal(0, list.SelectedTaskCount);
        Assert.False(closed.IsCompleted);
        Assert.False(open.IsEnabled);
        await ClickSelectionTarget(dialog, () => (ListBoxItem)list.ContainerFromItem(results[2])!);
        Click(dialog, "Open selected");
        Assert.Equal(results[2], await closed);

        void windowKey(PhysicalKey key, RawInputModifiers modifiers) => dialog.KeyPressQwerty(key, modifiers);
    });

    [Fact]
    public Task Multi_select_dropping_to_one_task_shows_that_task() => Run(async context =>
    {
        var window = context.Window;
        var list = window.FindControl<TaskListBox>("TaskList")!;
        var details = window.FindControl<Border>("DetailsPane")!;
        var entries = context.Vm.TaskEntries.Where(entry => entry.IsTask).Take(2).ToArray();
        ListBoxItem Row(int index) => (ListBoxItem)list.ContainerFromItem(entries[index])!;
        await ClickSelectionTarget(window, () => Row(0));
        await Until(() => details.IsVisible);
        await ClickSelectionTarget(window, () => Row(1), RawInputModifiers.Control);
        await ClickSelectionTarget(window, () => Row(0), RawInputModifiers.Control);

        await Until(() => details.IsVisible && context.Vm.SelectedTask?.Task.Id == entries[1].Task!.Task.Id);
        Assert.Equal(1, list.SelectedTaskCount);
    });

    [Fact]
    public Task Multi_select_today_panel_selection_survives_a_refresh() => Run(async context =>
    {
        var window = context.Window;
        await context.Store.UpsertTaskAsync((await context.Store.GetTaskAsync("task-1"))! with { PlannedOn = DateOnly.FromDateTime(DateTime.Today) });
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Calendar));
        window.FindControl<Control>("CalendarDayViewButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => context.Vm.IsCalendarDayView);
        window.FindControl<Control>("CalendarTodayPanelButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var view = window.FindControl<CalendarDayView>("CalendarDayView")!;
        var list = view.FindControl<TaskListBox>("TodayTaskList")!;
        await Until(() => list.ItemCount >= 2);
        // Row 0 is the Today heading, with no ring or selection box of its own.
        window.UpdateLayout();
        Assert.DoesNotContain(list.ContainerFromIndex(0)!.GetVisualDescendants().OfType<CheckBox>(), box => box.IsEffectivelyVisible);
        list.Selection.Select(1);
        list.Selection.Select(2);
        var ids = list.SelectedTaskIds.Order().ToArray();
        var changed = (await context.Store.GetTaskAsync(ids[0]))! with { Title = "Renamed elsewhere" };
        await context.Store.UpsertTaskAsync(changed);

        await context.Vm.RefreshExternalTaskChangesAsync();

        await Until(() => context.Vm.CalendarDay.FilteredTodayTasks.Any(item => item.Title == "Renamed elsewhere"));
        Assert.Equal(ids, list.SelectedTaskIds.Order());
    });

    [Fact]
    public Task Multi_select_bulk_undo_shows_only_with_its_own_batch_status() => Run(async context =>
    {
        var ids = new[] { "task-0", "task-1" };
        var priorities = await Priorities();
        var edit = new UpdateTaskRequest { TaskId = ids[0], Priority = OptionalValue<int>.Set(4) };

        var first = ApplyBulk(context.Vm, ids, edit);
        var repeat = ApplyBulk(context.Vm, ids, edit);
        Assert.Empty(await repeat);
        Assert.Equal(2, (await first).Count);
        var status = context.Window.FindControl<Border>("StatusOverlay")!;
        var undo = status.GetVisualDescendants().OfType<Button>()
            .Single(button => AutomationProperties.GetName(button) == "Undo bulk action");
        await Until(() => status.IsVisible && undo.IsVisible);
        Assert.False(context.Vm.ShowStatusWarning);

        // A batch that changes nothing says so and offers no Undo.
        await ApplyBulk(context.Vm, ids, edit);
        Assert.Equal("No tasks changed, 2 already set", context.Vm.StatusMessage);
        Assert.False(undo.IsVisible);
        Assert.False(context.Vm.CanUndoTaskBulkAction);

        await ApplyBulk(context.Vm, ids, edit with { Priority = OptionalValue<int>.Set(3) });
        await Until(() => undo.IsVisible);
        context.Vm.DismissStatusMessage();
        await Until(() => !undo.IsVisible);
        Assert.False(context.Vm.CanUndoTaskBulkAction);
        Assert.Equal(new[] { 3, 3 }, await Priorities());
        Assert.NotEqual([3, 3], priorities);

        async Task<int[]> Priorities() => (await Task.WhenAll(ids.Select(id => context.Store.GetTaskAsync(id))))
            .Select(task => task!.Priority).ToArray();
    });

    [Fact]
    public Task Global_search_offers_no_undo_after_a_batch_that_changed_nothing() => Run(async context =>
    {
        var window = context.Window;
        await ApplyBulk(context.Vm, ["task-0", "task-1"],
            new UpdateTaskRequest { TaskId = "task-0", Priority = OptionalValue<int>.Set(4) });
        context.Vm.DismissStatusMessage();
        window.KeyPressQwerty(PhysicalKey.K, RawInputModifiers.Control);
        await Until(() => window.OwnedWindows.OfType<GlobalSearchWindow>().Any());
        var dialog = window.OwnedWindows.OfType<GlobalSearchWindow>().Single();
        dialog.FindControl<TextBox>("SearchBox")!.Text = "Control test";
        var list = dialog.FindControl<TaskListBox>("TaskResultsList")!;
        await Until(() => list.ItemCount >= 2);
        var results = list.Items.Cast<GlobalSearchResult>().Take(2).ToArray();
        await ClickSelectionTarget(dialog, () => (ListBoxItem)list.ContainerFromItem(results[0])!);
        await ClickSelectionTarget(dialog, () => (ListBoxItem)list.ContainerFromItem(results[1])!, RawInputModifiers.Control);

        Click(dialog.FindControl<TaskBulkActionBar>("SearchBulkActions")!, "Reopen");

        var status = dialog.FindControl<Border>("SearchBulkStatus")!;
        await Until(() => status.IsVisible);
        Assert.Equal("No tasks changed, 2 already set", dialog.FindControl<TextBlock>("SearchBulkStatusText")!.Text);
        Assert.False(dialog.FindControl<Button>("SearchBulkUndo")!.IsVisible);
        dialog.Close();
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Multi_select_bulk_removal_of_the_whole_selection_opens_nothing(bool delete) => Run(async context =>
    {
        var window = context.Window;
        var list = window.FindControl<TaskListBox>("TaskList")!;
        var details = window.FindControl<Border>("DetailsPane")!;
        var entries = context.Vm.TaskEntries.Where(entry => entry.IsTask).Take(2).ToArray();
        var ids = entries.Select(entry => entry.Task!.Task.Id).ToArray();
        await ClickSelectionTarget(window, () => (ListBoxItem)list.ContainerFromItem(entries[1])!);
        await ClickSelectionTarget(window, () => (ListBoxItem)list.ContainerFromItem(entries[0])!, RawInputModifiers.Control);

        await ApplyBulk(context.Vm, ids, delete ? null
            : new UpdateTaskRequest { TaskId = ids[0], Completed = OptionalValue<bool>.Set(true) });

        await Task.Delay(200);
        Assert.Null(context.Vm.SelectedTask);
        Assert.False(details.IsVisible);
    });

    [Fact]
    public Task Multi_select_partly_failed_batch_shows_the_one_task_left_selected() => Run(async context =>
    {
        var window = context.Window;
        await context.Store.UpsertTaskAsync(new TaskItem
        {
            Id = "linked-child", Title = "Linked child", ParentId = "task-1", IntegrationId = IntegrationIds.Todoist,
            SourceIntegrationId = IntegrationIds.Todoist, SourceExternalId = "synthetic", SourceProviderTaskId = "synthetic",
        });
        await context.Vm.RefreshExternalTaskChangesAsync();
        var list = window.FindControl<TaskListBox>("TaskList")!;
        TaskListEntryViewModel Entry(string id) => context.Vm.TaskEntries.Single(entry => entry.Task?.Task.Id == id);
        await ClickSelectionTarget(window, () => (ListBoxItem)list.ContainerFromItem(Entry("task-0"))!);
        await ClickSelectionTarget(window, () => (ListBoxItem)list.ContainerFromItem(Entry("task-1"))!, RawInputModifiers.Control);

        var results = await ApplyBulk(context.Vm, ["task-0", "task-1"], null);

        Assert.NotNull(results[1].Error);
        await Until(() => context.Vm.SelectedTask?.Task.Id == "task-1" &&
            window.FindControl<Border>("DetailsPane")!.IsVisible);
        Assert.Equal(1, list.SelectedTaskCount);
    });

    [Fact]
    public Task Multi_select_dropping_to_one_saves_pending_edits_to_the_opened_task() => Run(async context =>
    {
        var window = context.Window;
        var list = window.FindControl<TaskListBox>("TaskList")!;
        var entries = context.Vm.TaskEntries.Where(entry => entry.IsTask).Take(2).ToArray();
        var ids = entries.Select(entry => entry.Task!.Task.Id).ToArray();
        await ClickSelectionTarget(window, () => (ListBoxItem)list.ContainerFromItem(entries[0])!);
        await Until(() => context.Vm.SelectedTask?.Task.Id == ids[0]);
        context.Vm.DetailTitle = "Edited before selecting more";
        await ClickSelectionTarget(window, () => (ListBoxItem)list.ContainerFromItem(entries[1])!, RawInputModifiers.Control);
        await ClickSelectionTarget(window, () => (ListBoxItem)list.ContainerFromItem(
            context.Vm.TaskEntries.Single(entry => entry.Task?.Task.Id == ids[0]))!, RawInputModifiers.Control);

        await Until(() => context.Vm.SelectedTask?.Task.Id == ids[1]);
        Assert.Equal("Edited before selecting more", (await context.Store.GetTaskAsync(ids[0]))!.Title);
        Assert.Equal(entries[1].Task!.Title, (await context.Store.GetTaskAsync(ids[1]))!.Title);
    });

    [Fact]
    public Task Multi_select_today_panel_refresh_that_leaves_one_task_opens_it() => Run(async context =>
    {
        var window = context.Window;
        var today = DateOnly.FromDateTime(DateTime.Today);
        await context.Store.UpsertTaskAsync((await context.Store.GetTaskAsync("task-1"))! with { PlannedOn = today });
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Calendar));
        window.FindControl<Control>("CalendarDayViewButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => context.Vm.IsCalendarDayView);
        window.FindControl<Control>("CalendarTodayPanelButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var list = window.FindControl<CalendarDayView>("CalendarDayView")!.FindControl<TaskListBox>("TodayTaskList")!;
        await Until(() => list.ItemCount >= 2);
        // Row 0 is the Today heading.
        list.Selection.Select(1);
        list.Selection.Select(2);
        var ids = list.SelectedTaskIds.ToArray();
        await context.Store.UpsertTaskAsync((await context.Store.GetTaskAsync(ids[0]))! with { PlannedOn = today.AddDays(5), WorkflowStatus = TaskWorkflowStatus.None });

        await context.Vm.RefreshExternalTaskChangesAsync();

        await Until(() => context.Vm.SelectedTask?.Task.Id == ids[1]);
    });

    [Fact]
    public Task Multi_select_labels_show_all_some_or_none_and_report_only_changes() => Run(async context =>
    {
        var dialog = LabelPickerWindow.ForSelection([("all", 2), ("none", 0), ("some", 1)], 2);
        var result = dialog.ShowDialog<TaskLabelChange?>(context.Window);
        await Until(() => dialog.GetVisualDescendants().OfType<CheckBox>().Count() == 3);
        CheckBox Box(string label) => dialog.GetVisualDescendants().OfType<CheckBox>()
            .Single(box => ((LabelChoice)box.DataContext!).Name == label);
        void Space(CheckBox box)
        {
            box.Focus();
            dialog.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
            dialog.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
        }

        Assert.Equal([(true, false), (false, false), (null, true)],
            new[] { "all", "none", "some" }.Select(name => (Box(name).IsChecked, Box(name).IsThreeState)));
        Assert.Equal("some, on some selected tasks", AutomationProperties.GetName(Box("some")));

        // A partly applied label cycles back to untouched.
        foreach (var expected in new bool?[] { false, true, null })
        {
            Space(Box("some"));
            Assert.Equal(expected, Box("some").IsChecked);
        }
        Space(Box("all"));
        Space(Box("none"));
        Assert.Equal("all, on no selected tasks", AutomationProperties.GetName(Box("all")));
        Assert.Equal("none, on all selected tasks", AutomationProperties.GetName(Box("none")));
        Click(dialog, "Apply");

        var change = (await result)!;
        Assert.Equal(["none"], change.Add);
        Assert.Equal(["all"], change.Remove);
    });

    private static Task<IReadOnlyList<TaskBulkItemResult>> ApplyBulk(MainWindowViewModel vm, string[] ids, UpdateTaskRequest? edit) =>
        (Task<IReadOnlyList<TaskBulkItemResult>>)typeof(MainWindowViewModel)
            .GetMethod("ApplyTaskBulkActionAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(vm, [ids, edit, null])!;

    private static async Task ClickSelectionTarget(Window window, Func<Control> target, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        var control = target();
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseMove(point, modifiers);
        window.MouseDown(point, MouseButton.Left, modifiers);
        window.MouseUp(point, MouseButton.Left, modifiers);
        await Task.Delay(30);
    }
}
