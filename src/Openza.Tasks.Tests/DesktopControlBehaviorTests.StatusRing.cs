using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Desktop.ViewModels;
using Openza.Tasks.Desktop.Views;

namespace Openza.Tasks.Tests;

public sealed partial class DesktopControlBehaviorTests
{
    [Theory]
    [InlineData(TaskWorkflowStatus.Inbox, false, TaskItemStatus.Inbox, "Inbox. Press to complete", "Status: Inbox")]
    [InlineData(TaskWorkflowStatus.Next, false, TaskItemStatus.Next, "Next. Press to complete", "Status: Next")]
    [InlineData(TaskWorkflowStatus.Waiting, false, TaskItemStatus.Waiting, "Waiting For. Press to complete", "Status: Waiting For")]
    [InlineData(TaskWorkflowStatus.Someday, false, TaskItemStatus.Someday, "Someday. Press to complete", "Status: Someday")]
    [InlineData(TaskWorkflowStatus.None, false, TaskItemStatus.None, "No status. Press to complete", "Status: No status")]
    [InlineData(TaskWorkflowStatus.Waiting, true, TaskItemStatus.Completed, "Completed. Press to reopen", "Status: Completed")]
    public Task Status_ring_shows_the_status_and_says_what_pressing_does(
        TaskWorkflowStatus status, bool completed, TaskItemStatus mark, string tip, string help) => Run(context =>
    {
        var ring = new StatusRing { Status = status, IsChecked = completed };
        Assert.Equal(mark, ring.Mark);
        Assert.Equal(tip, ToolTip.GetTip(ring));
        Assert.Equal(help, AutomationProperties.GetHelpText(ring));
        return Task.CompletedTask;
    });

    [Fact]
    public Task Pressing_a_ring_completes_that_task_without_opening_it_and_keeps_the_open_task() => Run(async context =>
    {
        var open = context.Vm.Tasks.Single(task => task.Task.Id == "task-0");
        await context.Vm.SelectTaskAsync(open);
        await Until(() => !context.Vm.IsUpdatingDetails && !context.Vm.IsBusy);
        context.Vm.DetailNotes = "Unsaved synthetic edit";

        await ClickSelectionTarget(context.Window, () => Ring(context.Window, "task-1"));
        await UntilAsync(async () => (await context.Store.GetTaskAsync("task-1"))!.IsCompleted);
        await Until(() => !context.Vm.IsBusy);

        var completed = (await context.Store.GetTaskAsync("task-1"))!;
        Assert.Equal(TaskWorkflowStatus.Next, completed.WorkflowStatus);
        Assert.Equal("Unsaved synthetic edit", (await context.Store.GetTaskAsync("task-0"))!.Notes);
        Assert.Equal("task-0", context.Vm.SelectedTask?.Task.Id);
        Assert.Equal("Unsaved synthetic edit", context.Vm.DetailNotes);
        Assert.True(context.Vm.CanUndoTaskBulkAction);
    });

    [Fact]
    public Task Pressing_the_open_tasks_own_ring_saves_its_edits_before_completing_it() => Run(async context =>
    {
        var open = context.Vm.Tasks.Single(task => task.Task.Id == "task-0");
        await context.Vm.SelectTaskAsync(open);
        await Until(() => !context.Vm.IsUpdatingDetails && !context.Vm.IsBusy);
        context.Vm.DetailNotes = "Unsaved synthetic edit";

        await ClickSelectionTarget(context.Window, () => context.Window.FindControl<Border>("DetailsPane")!
            .GetVisualDescendants().OfType<StatusRing>().First(ring => ring.IsEffectivelyVisible));
        await UntilAsync(async () => (await context.Store.GetTaskAsync("task-0"))!.IsCompleted);
        await Until(() => !context.Vm.IsBusy);

        Assert.Equal("Unsaved synthetic edit", (await context.Store.GetTaskAsync("task-0"))!.Notes);
    });

    [Fact]
    public Task Pressing_a_ring_with_no_task_open_does_not_open_one() => Run(async context =>
    {
        Assert.Null(context.Vm.SelectedTask);
        await ClickSelectionTarget(context.Window, () => Ring(context.Window, "task-2"));
        await UntilAsync(async () => (await context.Store.GetTaskAsync("task-2"))!.IsCompleted);
        await Until(() => !context.Vm.IsBusy);
        Assert.Null(context.Vm.SelectedTask);
        Assert.False(context.Window.FindControl<Border>("DetailsPane")!.IsVisible);
    });

    [Fact]
    public Task Space_on_a_focused_ring_completes_the_task() => Run(async context =>
    {
        var ring = Ring(context.Window, "task-3");
        Assert.True(ring.Focus(NavigationMethod.Tab));
        context.Window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
        context.Window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
        await UntilAsync(async () => (await context.Store.GetTaskAsync("task-3"))!.IsCompleted);
        Assert.Null(context.Vm.SelectedTask);
    });

    private static StatusRing Ring(Window window, string taskId)
    {
        window.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        return window.FindControl<ListBox>("TaskList")!.GetVisualDescendants().OfType<ListBoxItem>()
            .Single(item => item.DataContext is TaskListEntryViewModel { Task.Task.Id: var id } && id == taskId)
            .GetVisualDescendants().OfType<StatusRing>().Single();
    }
}
