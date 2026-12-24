using System.Reflection;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Tests;

// Choices made on the Sync page while a list is still loading.
public sealed partial class DesktopListSwitchingTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task A_missing_task_reviewed_while_a_list_loads_waits_its_turn_to_refresh(bool delete) => Run(async context =>
    {
        var vm = context.Vm;
        await SeedConnectedItemsAsync(context);
        var task = (await context.Store.AdoptProviderSourceItemAsync("mine", SpaceIds.Default))!;
        await ((SqliteTaskStore)context.Proxy.Inner).MarkProviderSourceItemMissingAsync("mine", DateTimeOffset.UtcNow, default);
        await vm.SelectNavigationAsync(context.List(TaskListKind.Open));
        Assert.Contains(vm.Tasks, item => item.Task.Id == task.Id);
        // Held as a list load holds it.
        var gate = (SemaphoreSlim)typeof(MainWindowViewModel)
            .GetField("_operationGate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm)!;
        await gate.WaitAsync();

        // Set once something is queued for the gate, which here can only be the review's own refresh.
        var queued = typeof(SemaphoreSlim).GetField("m_asyncHead", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var reviewing = vm.ReviewMissingProviderTaskAsync(task.Id, delete);
        try
        {
            await Until(() => reviewing.IsCompleted || queued.GetValue(gate) is not null);
            Assert.False(reviewing.IsCompleted);
        }
        finally { gate.Release(); }
        await reviewing;

        Assert.Equal(!delete, vm.Tasks.Any(item => item.Task.Id == task.Id));
        Assert.Empty(vm.MissingProviderTasks);
    }, realStore: true);
}
