using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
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
        Assert.Equal("2 changed, 0 skipped", dialog.FindControl<TextBlock>("SearchBulkStatusText")!.Text);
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
