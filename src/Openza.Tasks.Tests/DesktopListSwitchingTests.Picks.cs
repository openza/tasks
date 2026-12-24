using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Tests;

// Picks made while something else is still loading. All of them go through the window's controls.
public sealed partial class DesktopListSwitchingTests
{
    [Fact]
    public Task A_list_picked_while_a_space_loads_opens_in_that_space_with_its_connected_tasks() => Run(async context =>
    {
        var vm = context.Vm;
        await SeedConnectedTasksAsync(context);
        await vm.SelectNavigationAsync(context.List(TaskListKind.NextActions));
        context.Hold();
        context.Picker.SelectedItem = context.Space("other");
        await context.ReadStarted();
        context.Sidebar.SelectedItem = context.List(TaskListKind.Inbox);
        context.Release();

        await context.Settled("other", TaskListKind.Inbox, ["elsewhere"]);
        Assert.Equal(["From Other"], vm.FilteredConnectedTasks.Select(item => item.Source.Title));
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task A_project_outside_the_wanted_space_falls_back_to_all_tasks(bool spaceFirst) => Run(async context =>
    {
        var vm = context.Vm;
        await vm.SelectNavigationAsync(context.List(TaskListKind.Open));
        context.Window.UpdateLayout();
        var alpha = vm.ProjectItems.Single();
        context.Hold();
        if (spaceFirst)
        {
            context.Picker.SelectedItem = context.Space("other");
            await context.ReadStarted();
            context.Projects.SelectedItem = alpha;
        }
        else
        {
            context.Projects.SelectedItem = alpha;
            await context.ReadStarted();
            context.Picker.SelectedItem = context.Space("other");
        }
        context.Release();

        await context.Settled("other", TaskListKind.Open, ["elsewhere"]);
        Assert.Null(vm.SelectedProject);
    });

    [Fact]
    public Task All_spaces_picked_while_a_list_loads_is_opened() => Run(async context =>
    {
        context.Hold();
        context.Sidebar.SelectedItem = context.List(TaskListKind.Open);
        await context.ReadStarted();
        context.Picker.SelectedItem = context.Vm.SpaceItems.Single(item => item.SpaceId is null);
        context.Release();

        await context.Settled(null, TaskListKind.Open, ["captured", "elsewhere", "loose", "next"]);
    });

    [Fact]
    public Task The_last_of_several_space_picks_wins() => Run(async context =>
    {
        context.Hold();
        context.Picker.SelectedItem = context.Space("other");
        await context.ReadStarted();
        context.Picker.SelectedItem = context.Space("third");
        context.Picker.SelectedItem = context.Space("other");
        context.Release();

        await context.Settled("other", TaskListKind.Inbox, ["elsewhere"]);
    });

    [Fact]
    public Task A_sync_that_reloads_spaces_does_not_undo_a_space_change() => Run(async context =>
    {
        var vm = context.Vm;
        context.Hold();
        context.Picker.SelectedItem = context.Space("other");
        await context.ReadStarted();
        var reload = typeof(MainWindowViewModel).GetMethod("ReloadSpacesAsync",
            BindingFlags.Instance | BindingFlags.NonPublic, Type.EmptyTypes)!;
        await (Task)reload.Invoke(vm, null)!;
        Assert.Equal("other", ((SpaceNavigationItemViewModel)context.Picker.SelectedItem!).SpaceId);
        context.Release();

        await context.Settled("other", TaskListKind.Inbox, ["elsewhere"]);
    });

    [Fact]
    public Task A_failed_save_drops_the_pick_and_puts_the_controls_back() => Run(async context =>
    {
        var vm = context.Vm;
        context.Window.UpdateLayout();
        context.Window.FindControl<ListBox>("TaskList")!.SelectedItem = vm.TaskEntries.Single(entry => entry.IsTask);
        await Until(() => vm.SelectedTask?.Task.Id == "captured" && !vm.IsBusy);
        context.Hold();
        context.Sidebar.SelectedItem = context.List(TaskListKind.NextActions);
        await context.ReadStarted();
        context.Picker.SelectedItem = context.Space("other");
        context.Sidebar.SelectedItem = context.List(TaskListKind.Waiting);
        vm.DetailTitle = "Edited while loading";
        var read = context.Proxy.Intercept!;
        context.Proxy.Intercept = (method, args) => method.Name.Contains("Upsert", StringComparison.Ordinal)
            ? throw new IOException("disk unavailable") : read(method, args);
        try
        {
            context.Release();

            await Until(() => !vm.IsListPending && !vm.IsBusy);
            Assert.False(context.Window.FindControl<ProgressBar>("ListProgressBar")!.IsVisible);
            Assert.Equal(vm.SelectedSpace, context.Picker.SelectedItem);
            Assert.Equal(vm.SelectedSidebarNavigation, context.Sidebar.SelectedItem);
            Assert.Equal("Edited while loading", vm.DetailTitle);
        }
        // The window stays open while the edit cannot be saved.
        finally { context.Proxy.Intercept = read; }
    });

    [Fact]
    public Task A_pointer_click_on_a_sidebar_list_reads_it_once() => Run(async context =>
    {
        context.Window.UpdateLayout();
        var reads = 0;
        // A person holds the button for a moment, so the list is already being read when it is let go.
        context.Hold();
        var row = context.Sidebar.ContainerFromItem(context.List(TaskListKind.Waiting))!;
        var point = row.TranslatePoint(new Point(40, row.Bounds.Height / 2), context.Window)!.Value;
        var hold = context.Proxy.Intercept!;
        context.Proxy.Intercept = (method, args) =>
        {
            if (method.Name == nameof(ITaskStore.GetTaskListRefreshSnapshotAsync)) reads++;
            return hold(method, args);
        };
        context.Window.MouseDown(point, MouseButton.Left);
        await context.ReadStarted();
        context.Window.MouseUp(point, MouseButton.Left);
        context.Release();
        await Until(() => context.Vm.PageTitle == "Waiting For" && !context.Vm.IsListPending && !context.Vm.IsBusy);
        await Task.Delay(150);
        Assert.Equal(1, reads);

        // A click on the list already shown reads nothing.
        context.Window.MouseDown(point, MouseButton.Left);
        context.Window.MouseUp(point, MouseButton.Left);
        await Task.Delay(150);
        Assert.Equal(1, reads);
    });

    private static async Task SeedConnectedTasksAsync(Context context)
    {
        await SeedConnectedItemsAsync(context);
        await context.Vm.LoadConnectedTasksAsync();
    }

    private static async Task SeedConnectedItemsAsync(Context context)
    {
        foreach (var (id, space, title) in new[] { ("mine", SpaceIds.Default, "From Default"), ("theirs", "other", "From Other") })
            await context.Store.UpsertProviderSourceItemAsync(new ProviderSourceItem
            {
                Id = id, IntegrationId = IntegrationIds.Todoist, ProviderConnectionId = "todoist_default",
                ExternalId = id, ProviderTaskId = id, Title = title, SuggestedSpaceId = space, SnapshotJson = "{}",
            });
    }

    private sealed partial class Context
    {
        public ComboBox Picker => Window.FindControl<ComboBox>("SpacePicker")!;
        public ListBox Sidebar => Window.FindControl<ListBox>("NavigationList")!;
        public ListBox Projects => Window.FindControl<ListBox>("ProjectList")!;
        public SpaceNavigationItemViewModel Space(string id) => Vm.SpaceItems.Single(item => item.SpaceId == id);

        /// <summary>Waits for the picks to run out and checks that everything agrees on where they ended.</summary>
        public async Task Settled(string? spaceId, TaskListKind kind, string[] tasks)
        {
            await Task.Delay(150);
            await Until(() => !Vm.IsListPending && !Vm.IsBusy);
            Assert.Equal(spaceId, Vm.SelectedSpace?.SpaceId);
            Assert.Equal(spaceId, ((SpaceNavigationItemViewModel)Picker.SelectedItem!).SpaceId);
            Assert.Equal(kind, Vm.SelectedNavigation?.Kind);
            Assert.Same(Vm.SelectedSidebarNavigation, Sidebar.SelectedItem);
            Assert.Equal(tasks, Vm.Tasks.Select(row => row.Task.Id).Order());
        }
    }
}
