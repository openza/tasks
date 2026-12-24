using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Desktop.ViewModels.Editing;

namespace Openza.Tasks.Tests;

// Repeating tasks alongside list switching.
public sealed partial class DesktopListSwitchingTests
{
    [Fact]
    public Task A_repeat_chosen_while_another_space_loads_is_saved_on_its_own_task() => Run(async context =>
    {
        var vm = context.Vm;
        await vm.SelectNavigationAsync(context.List(TaskListKind.NextActions));
        await vm.SelectTaskAsync(vm.Tasks.Single(item => item.Task.Id == "next"));
        context.Hold();
        context.Picker.SelectedItem = context.Space("other");
        await context.ReadStarted();
        vm.DetailTitle = "Renamed";
        vm.DetailRepeat.KindIndex = RepeatPickerViewModel.Daily;
        context.Release();
        await Until(() => !vm.IsListPending && !vm.IsBusy);

        await Until(() => context.Store.GetTaskAsync("next").Result!.RecurrenceRule is not null);
        await context.Settled("other", TaskListKind.NextActions, []);
        Assert.Equal("Renamed", (await context.Store.GetTaskAsync("next"))!.Title);
        Assert.Null((await context.Store.GetTaskAsync("elsewhere"))!.RecurrenceRule);
    });

    [Fact]
    public Task A_repeat_and_an_edit_are_both_saved_when_the_selection_moves_during_the_save() => Run(async context =>
    {
        var vm = context.Vm;
        await vm.SelectNavigationAsync(context.List(TaskListKind.NextActions));
        await vm.SelectTaskAsync(vm.Tasks.Single(item => item.Task.Id == "next"));
        vm.DetailTitle = "Renamed";
        context.HoldCall(nameof(ITaskStore.TryUpsertTaskWithPendingUpdatesAsync));
        vm.DetailRepeat.KindIndex = RepeatPickerViewModel.Daily;
        await context.ReadStarted();
        var selecting = vm.SelectTaskAsync(vm.Tasks.Single(item => item.Task.Id == "loose"));
        context.Release();
        await selecting;

        await Until(() => !vm.IsBusy && context.Store.GetTaskAsync("next").Result!.RecurrenceRule is not null);
        Assert.Equal("Renamed", (await context.Store.GetTaskAsync("next"))!.Title);
        Assert.Null((await context.Store.GetTaskAsync("loose"))!.RecurrenceRule);
    });

    [Fact]
    public Task A_skip_after_a_save_works_from_the_saved_task_when_the_selection_has_moved() => Run(async context =>
    {
        var vm = context.Vm;
        await vm.SelectNavigationAsync(context.List(TaskListKind.NextActions));
        await vm.SelectTaskAsync(vm.Tasks.Single(item => item.Task.Id == "next"));
        await vm.SetSelectedRepeatAsync(RepeatRule.Daily(1).ToString());
        var before = (await context.Store.GetTaskAsync("next"))!.PlannedOn;
        vm.DetailTitle = "Renamed";
        context.HoldCall(nameof(ITaskStore.TryUpsertTaskWithPendingUpdatesAsync));
        var skipping = vm.SkipSelectedRoundAsync();
        await context.ReadStarted();
        var selecting = vm.SelectTaskAsync(vm.Tasks.Single(item => item.Task.Id == "loose"));
        context.Release();
        await selecting;
        await skipping;

        var after = (await context.Store.GetTaskAsync("next"))!;
        Assert.True(after.PlannedOn > before, vm.StatusMessage);
        Assert.Equal("Renamed", after.Title);
    });

    [Fact]
    public Task A_completed_repeating_task_is_followed_by_its_next_round_in_the_list() => Run(async context =>
    {
        var vm = context.Vm;
        await vm.SelectNavigationAsync(context.List(TaskListKind.Open));
        await vm.SelectTaskAsync(vm.Tasks.Single(item => item.Task.Id == "next"));
        await vm.SetSelectedRepeatAsync(RepeatRule.Daily(1).ToString());
        var before = (await context.Store.GetTaskAsync("next"))!.PlannedOn;

        Assert.True(await vm.ToggleSelectedCompletionAsync(), vm.StatusMessage);

        var round = TaskApplicationService.NextRoundId("next");
        Assert.True((await context.Store.GetTaskAsync(round))!.PlannedOn > before);
        Assert.Contains(vm.Tasks, item => item.Task.Id == round);
        Assert.DoesNotContain(vm.Tasks, item => item.Task.Id == "next");

        await vm.SelectNavigationAsync(context.List(TaskListKind.Waiting));
        await vm.SelectNavigationAsync(context.List(TaskListKind.Open));
        Assert.Contains(vm.Tasks, item => item.Task.Id == round);
    }, realStore: true);

    [Fact]
    public Task Replacing_the_rows_leaves_the_repeat_picker_on_the_saved_repeat() => Run(async context =>
    {
        var vm = context.Vm;
        await vm.SelectNavigationAsync(context.List(TaskListKind.Open));
        await vm.SelectTaskAsync(vm.Tasks.Single(item => item.Task.Id == "next"));
        await vm.SetSelectedRepeatAsync(RepeatRule.Daily(1).ToString());
        var saved = (await context.Store.GetTaskAsync("next"))!;

        await vm.SelectNavigationAsync(context.List(TaskListKind.NextActions));
        await vm.SelectTaskAsync(vm.Tasks.Single(item => item.Task.Id == "next"));
        await vm.RefreshExternalTaskChangesAsync();

        Assert.Equal(RepeatPickerViewModel.Daily, vm.DetailRepeat.KindIndex);
        Assert.Equal("next", vm.SelectedTask?.Task.Id);
        Assert.Equal(saved.Revision, (await context.Store.GetTaskAsync("next"))!.Revision);
    });
}
