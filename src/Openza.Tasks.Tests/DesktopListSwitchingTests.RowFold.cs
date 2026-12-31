using Avalonia.Controls;
using Avalonia.Layout;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Tests;

public sealed partial class DesktopListSwitchingTests
{
    [Fact]
    public Task The_open_task_folds_away_when_it_is_finished() => Run(async context =>
    {
        var vm = context.Vm;
        await vm.SelectNavigationAsync(context.List(TaskListKind.Open));
        context.Window.UpdateLayout();
        await vm.SelectTaskAsync(vm.Tasks.Single(task => task.Task.Id == "captured"));
        var fold = vm.FoldRows!;
        var folding = Array.Empty<string>();
        vm.FoldRows = ids =>
        {
            folding = ids.ToArray();
            return fold(ids);
        };

        Assert.True(await vm.ToggleSelectedCompletionAsync());

        Assert.Equal(["captured"], folding);
        Assert.DoesNotContain(vm.TaskEntries, entry => entry.Task?.Task.Id == "captured");
    });

    [Fact]
    public Task A_finished_row_folds_away_and_the_reused_rows_come_back_whole() => Run(async context =>
    {
        var vm = context.Vm;
        var list = context.Window.FindControl<ListBox>("TaskList")!;
        await vm.SelectNavigationAsync(context.List(TaskListKind.Open));
        context.Window.UpdateLayout();
        var row = list.GetRealizedContainers().Single(container =>
            container.DataContext is TaskListEntryViewModel { Task.Task.Id: "captured" });
        var fold = vm.FoldRows!;
        ((Openza.Tasks.Desktop.Views.TaskRowFold)fold.Target!).MotionWanted = () => true;
        var closedTo = double.NaN;
        vm.FoldRows = async ids =>
        {
            var folded = await fold(ids);
            closedTo = row.Height;
            return folded;
        };

        Assert.True(await vm.ToggleTaskCompletionAsync(vm.Tasks.Single(task => task.Task.Id == "captured").Task));
        await Until(() => vm.TaskEntries.All(entry => entry.Task?.Task.Id != "captured"));
        context.Window.UpdateLayout();

        Assert.Equal(0, closedTo);
        Assert.All(list.GetRealizedContainers(), container =>
        {
            Assert.False(container.IsSet(Layoutable.HeightProperty));
            Assert.Equal(1, container.Opacity);
            Assert.True(container.IsHitTestVisible);
        });
    });
}
