using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Desktop.Views;

namespace Openza.Tasks.Tests;

public sealed partial class DesktopControlBehaviorTests
{
    [Fact]
    public Task Recently_deleted_offers_no_bulk_actions_for_a_selection() => Run(async context =>
    {
        var window = context.Window;
        var list = window.FindControl<TaskListBox>("TaskList")!;
        await ApplyBulk(context.Vm, ["task-0", "task-1"], null);
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Deleted));
        await Until(() => context.Vm.TaskEntries.Count(entry => entry.IsTask) == 2);
        var row = context.Vm.TaskEntries.First(entry => entry.IsTask);
        await ClickSelectionTarget(window, () => (ListBoxItem)list.ContainerFromItem(row)!);
        window.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.Control);

        await Until(() => list.SelectedTaskCount == 2);

        Assert.False(window.FindControl<TaskBulkActionBar>("TaskBulkActions")!.IsVisible);
        Assert.False(window.FindControl<Border>("DetailsPane")!.IsVisible);
        Assert.Equal(2, (await context.Store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Deleted })).Count);
    });

    [Fact]
    public Task Single_and_bulk_undo_never_show_or_act_for_each_other() => Run(async context =>
    {
        foreach (var id in new[] { "one", "two", "three", "four" })
            await context.Store.UpsertTaskAsync(new TaskItem { Id = id, Title = id });
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
        var single = context.Window.FindControl<Button>("UndoTaskDeleteButton")!;
        var bulk = context.Window.FindControl<Border>("StatusOverlay")!.GetVisualDescendants().OfType<Button>()
            .Single(button => AutomationProperties.GetName(button) == "Undo bulk action");

        await DeleteRow("one");
        await Until(() => single.IsVisible);
        Assert.False(bulk.IsVisible);

        await ApplyBulk(context.Vm, ["two", "three"], null);
        await Until(() => bulk.IsVisible && !single.IsVisible);
        Press(single);
        await Task.Delay(200);
        Assert.Equal(["one", "three", "two"], await Trash());
        Press(bulk);
        await UntilAsync(async () => (await Trash()).Length == 1);
        Assert.Equal(["one"], await Trash());
        // A bulk action started while another is still finishing is dropped.
        await Until(() => !context.Vm.CanUndoTaskBulkAction && !context.Vm.IsTaskActionBusy);

        Assert.Equal(2, (await ApplyBulk(context.Vm, ["two", "three"], null)).Count);
        await DeleteRow("four");
        await Until(() => single.IsVisible && !bulk.IsVisible);
        Assert.False(context.Vm.CanUndoTaskBulkAction);
        Press(bulk);
        await Task.Delay(200);
        Assert.Equal(["four", "one", "three", "two"], await Trash());
        Press(single);
        await UntilAsync(async () => (await Trash()).Length == 3);
        Assert.Equal(["one", "three", "two"], await Trash());

        Task DeleteRow(string id) => context.Vm.DeleteTaskFromRowAsync(context.Vm.Tasks.Single(item => item.Task.Id == id));
        static void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        async Task<string[]> Trash() => (await context.Store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Deleted }))
            .Select(task => task.Id).Order().ToArray();
    });
}
