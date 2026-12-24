using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Desktop.ViewModels.Editing;

namespace Openza.Tasks.Tests;

public sealed partial class DesktopListSwitchingTests
{
    [Fact]
    public Task Back_reports_that_it_was_not_shown_when_a_newer_pick_takes_over() => Run(async context =>
    {
        var vm = context.Vm;
        await vm.SelectNavigationAsync(context.List(TaskListKind.Open));
        Assert.True(await vm.GoToTaskProjectAsync(vm.Tasks.Single(item => item.Task.Id == "next")));
        context.Hold();
        var back = vm.ReturnFromTaskProjectAsync();
        await context.ReadStarted();
        context.Picker.SelectedItem = context.Space("other");
        context.FailReadsOf("other");
        context.Release();

        Assert.False(await back);
        await Until(() => !vm.IsListPending && !vm.IsBusy);
        Assert.True(vm.CanReturnFromProject);
    });

    [Fact]
    public Task A_repeat_whose_task_cannot_be_read_after_the_save_shows_an_error() => Run(async context =>
    {
        var vm = context.Vm;
        await vm.SelectNavigationAsync(context.List(TaskListKind.NextActions));
        await vm.SelectTaskAsync(vm.Tasks.Single(item => item.Task.Id == "next"));
        context.Hold();
        context.Picker.SelectedItem = context.Space("other");
        await context.ReadStarted();
        vm.DetailTitle = "Renamed";
        var held = context.Proxy.Intercept!;
        context.Proxy.Intercept = (method, args) => method.Name == nameof(ITaskStore.GetTaskAsync) &&
            Environment.StackTrace.Contains("ReadAfterSaveAsync", StringComparison.Ordinal)
                ? Task.FromException<TaskItem?>(new IOException("disk unavailable"))
                : held(method, args);
        var setting = vm.SetSelectedRepeatAsync(RepeatRule.Daily(1).ToString());
        context.Release();
        await setting;

        Assert.Contains("disk unavailable", vm.StatusMessage);
    });

    [Fact]
    public Task Connected_task_notices_are_raised_with_the_new_rows_in_place() => Run(async context =>
    {
        var vm = context.Vm;
        await SeedConnectedItemsAsync(context);
        await vm.SelectNavigationAsync(context.List(TaskListKind.Open));
        var seen = new List<string[]>();
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(vm.ConnectedTaskCount))
                seen.Add(vm.Tasks.Select(item => item.Task.Id).ToArray());
        };
        context.Picker.SelectedItem = context.Space("other");
        await Until(() => !vm.IsListPending && !vm.IsBusy);

        Assert.NotEmpty(seen);
        Assert.All(seen, ids => Assert.Equal(["elsewhere"], ids));
    });
}
