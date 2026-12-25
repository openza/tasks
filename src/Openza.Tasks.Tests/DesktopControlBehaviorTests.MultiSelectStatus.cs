using System.Reflection;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Desktop.Shell;

namespace Openza.Tasks.Tests;

public sealed partial class DesktopControlBehaviorTests
{
    [Fact]
    public Task Undo_messages_stay_longer_wait_for_focus_and_do_not_come_back() => Run(async context =>
    {
        var window = context.Window;
        var vm = context.Vm;
        var timer = (Avalonia.Threading.DispatcherTimer)typeof(MainWindow)
            .GetField("_statusHideTimer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
        void Expire() => typeof(MainWindow).GetMethod("OnStatusHideTick", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(window, [null, EventArgs.Empty]);
        var row = window.FindControl<Grid>("TaskStatusRow")!;

        vm.ReportStatus("Task added");
        Assert.Equal(TimeSpan.FromSeconds(4), timer.Interval);

        await vm.DeleteTaskFromRowAsync(vm.Tasks.Single(item => item.Task.Id == "task-2"));
        var single = window.FindControl<Button>("UndoTaskDeleteButton")!;
        await Until(() => single.IsEffectivelyVisible);
        Assert.Equal(TimeSpan.FromSeconds(10), timer.Interval);
        Assert.True(single.Focus());
        Expire();
        Assert.Equal("Task deleted", vm.StatusMessage);
        Assert.True(row.IsVisible);
        window.OpenListSearch();
        Assert.True(window.FindControl<TextBox>("SearchBox")!.IsFocused);
        Expire();
        Assert.Equal(string.Empty, vm.StatusMessage);
        Assert.False(row.IsVisible);
        await vm.SelectNavigationAsync(vm.NavigationItems.Single(item => item.Kind == TaskListKind.Deleted));
        Assert.False(row.IsVisible);
        Assert.False(single.IsVisible);
        await vm.SelectNavigationAsync(vm.NavigationItems.Single(item => item.Kind == TaskListKind.Inbox));

        await ApplyBulk(vm, ["task-0", "task-1"], null);
        Assert.Equal("2 tasks deleted", vm.StatusMessage);
        var bulk = window.FindControl<Border>("StatusOverlay")!.GetVisualDescendants().OfType<Button>()
            .Single(button => AutomationProperties.GetName(button) == "Undo bulk action");
        await Until(() => bulk.IsEffectivelyVisible);
        Assert.False(vm.IsStatusMessagePersistent);
        Assert.Equal(TimeSpan.FromSeconds(10), timer.Interval);
        Assert.True(bulk.Focus());
        Expire();
        Assert.True(vm.CanUndoTaskBulkAction);
        window.OpenListSearch();
        Assert.True(window.FindControl<TextBox>("SearchBox")!.IsFocused);
        Expire();
        Assert.False(vm.CanUndoTaskBulkAction);
        Assert.False(row.IsVisible);
    });

    [Fact]
    public Task Bulk_results_say_what_happened() => Run(async context =>
    {
        var vm = context.Vm;
        var ids = new[] { "task-0", "task-1" };
        await ApplyBulk(vm, ids, null);
        await UndoBulk();
        Assert.Equal("2 tasks restored", vm.StatusMessage);
        await ApplyBulk(vm, ids, new UpdateTaskRequest { TaskId = ids[0], Priority = OptionalValue<int>.Set(4) });
        Assert.Equal("Priority changed on 2 tasks", vm.StatusMessage);
        await UndoBulk();
        Assert.Equal("Change undone on 2 tasks", vm.StatusMessage);
        await ApplyLabels(new(["Fresh"], []));
        Assert.Equal("Labels changed on 2 tasks", vm.StatusMessage);
        await ApplyBulk(vm, ["task-0", "task-0"], null);
        Assert.Equal("1 task deleted", vm.StatusMessage);

        Task UndoBulk() => (Task)typeof(Openza.Tasks.Desktop.ViewModels.MainWindowViewModel)
            .GetMethod("UndoTaskBulkActionAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(vm, [])!;
        Task ApplyLabels(TaskLabelChange change) => (Task)typeof(Openza.Tasks.Desktop.ViewModels.MainWindowViewModel)
            .GetMethod("ApplyTaskBulkActionAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(vm, [ids, new UpdateTaskRequest { TaskId = ids[0] }, change])!;
    });

    // Undo brings back the finished task without closing the task that is open.
    [Fact]
    public Task Undo_keeps_the_open_task_open() => Run(async context =>
    {
        var vm = context.Vm;
        await vm.SelectTaskAsync(vm.Tasks.Single(item => item.Task.Id == "task-0"));
        Assert.True(await vm.ToggleSelectedCompletionAsync());
        await vm.SelectTaskAsync(vm.Tasks.Single(item => item.Task.Id == "task-1"));
        Assert.True(vm.CanUndoTaskBulkAction);

        await vm.UndoTaskBulkActionAsync();

        Assert.Contains(vm.Tasks, item => item.Task.Id == "task-0" && !item.Task.IsCompleted);
        Assert.Equal("task-1", vm.SelectedTask?.Task.Id);
        Assert.True(vm.HasSelectedTask);
    });
}
