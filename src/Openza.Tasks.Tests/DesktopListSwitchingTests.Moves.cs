using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Tests;

// The app's own moves, startup and connected tasks, each with a pick made while they are under way.
public sealed partial class DesktopListSwitchingTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task A_pick_made_while_a_project_is_created_is_kept(bool space) => Run(async context =>
    {
        var vm = context.Vm;
        context.Hold();
        vm.NewProjectName = "Gamma";
        var creating = vm.CreateProjectAsync();
        await context.ReadStarted();
        if (space) context.Picker.SelectedItem = context.Space("other");
        else context.Sidebar.SelectedItem = context.List(TaskListKind.NextActions);
        context.Release();
        await creating;

        await context.Settled(space ? "other" : SpaceIds.Default,
            space ? TaskListKind.Inbox : TaskListKind.NextActions, space ? ["elsewhere"] : ["loose", "next"]);
        context.AssertCurrentSpace(space ? "other" : SpaceIds.Default);
        Assert.Null(vm.SelectedProject);
    });

    [Fact]
    public Task A_pick_made_while_the_open_project_is_deleted_is_kept() => Run(async context =>
    {
        var vm = context.Vm;
        await vm.SelectProjectAsync(vm.ProjectItems.Single());
        context.HoldCall(nameof(ITaskStore.DeleteProjectAsync));
        var deleting = vm.DeleteProjectAsync("alpha");
        await context.ReadStarted();
        context.Picker.SelectedItem = context.Space("other");
        context.Release();
        await deleting;

        await context.Settled("other", TaskListKind.Open, ["elsewhere"]);
        context.AssertCurrentSpace("other");
    });

    [Fact]
    public Task A_pick_made_while_an_added_task_is_revealed_is_kept() => Run(async context =>
    {
        var vm = context.Vm;
        await vm.SelectNavigationAsync(context.List(TaskListKind.Waiting));
        context.Hold();
        var adding = vm.CreateTaskAsync(new("Fresh", string.Empty, null, 0, 2, null, string.Empty, true));
        await context.ReadStarted();
        context.Picker.SelectedItem = context.Space("other");
        context.Release();
        await adding;

        await context.Settled("other", TaskListKind.Waiting, []);
        context.AssertCurrentSpace("other");
    });

    [Fact]
    public Task A_pick_made_while_going_to_a_project_is_kept() => Run(async context =>
    {
        var vm = context.Vm;
        await vm.SelectNavigationAsync(context.List(TaskListKind.Open));
        var row = vm.Tasks.Single(item => item.Task.Id == "next");
        context.HoldCall(nameof(ITaskStore.GetTaskAsync));
        var going = vm.GoToTaskProjectAsync(row);
        await context.ReadStarted();
        context.Picker.SelectedItem = context.Space("other");
        context.Release();
        await going;

        await context.Settled("other", TaskListKind.Open, ["elsewhere"]);
        context.AssertCurrentSpace("other");
        Assert.False(vm.CanReturnFromProject);
    });

    [Fact]
    public Task A_pick_made_while_a_search_result_opens_a_project_is_kept() => Run(async context =>
    {
        var vm = context.Vm;
        context.Hold();
        var opening = vm.OpenGlobalSearchResultAsync(new GlobalSearchResult
        {
            Kind = GlobalSearchResultKind.Project, Id = "alpha", SpaceId = SpaceIds.Default, Title = "Alpha",
        });
        await context.ReadStarted();
        context.Picker.SelectedItem = context.Space("other");
        context.Release();
        await opening;

        await context.Settled("other", TaskListKind.Open, ["elsewhere"]);
        context.AssertCurrentSpace("other");
        Assert.Null(vm.SelectedProject);
    });

    [Fact]
    public Task A_search_result_in_another_space_moves_the_picker_with_its_rows() => Run(async context =>
    {
        await context.Vm.OpenGlobalSearchResultAsync(new GlobalSearchResult
        {
            Kind = GlobalSearchResultKind.Task, Id = "elsewhere", SpaceId = "other", Title = "Elsewhere",
        });

        await context.Settled("other", TaskListKind.Open, ["elsewhere"]);
        context.AssertCurrentSpace("other");
        Assert.Equal("other", context.Preferences.Load().SelectedSpaceId);
    });

    [Fact]
    public Task A_search_result_that_cannot_be_read_reports_it_and_stays() => Run(async context =>
    {
        context.Proxy.Intercept = (method, _) => method.Name == nameof(ITaskStore.GetTaskListRefreshSnapshotAsync)
            ? Task.FromException<TaskListRefreshSnapshot>(new IOException("disk unavailable")) : null;
        await context.Vm.OpenGlobalSearchResultAsync(new GlobalSearchResult
        {
            Kind = GlobalSearchResultKind.Task, Id = "elsewhere", SpaceId = "other", Title = "Elsewhere",
        });

        Assert.Contains("disk unavailable", context.Vm.StatusMessage);
        Assert.Equal(SpaceIds.Default, context.Vm.SelectedSpace?.SpaceId);
        Assert.Equal("Inbox", context.Vm.PageTitle);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task A_space_picked_while_one_is_archived_is_kept(bool archivingCurrent) => Run(async context =>
    {
        var vm = context.Vm;
        if (archivingCurrent) await vm.SelectSpaceAsync(context.Space("third"));
        context.HoldCall(nameof(ITaskStore.GetSpacesAsync));
        var archiving = vm.ArchiveSpaceAsync(context.Space("third"));
        await context.ReadStarted();
        context.Picker.SelectedItem = context.Space("other");
        context.Release();
        await archiving;

        await context.Settled("other", TaskListKind.Inbox, ["elsewhere"]);
        context.AssertCurrentSpace("other");
    });

    [Fact]
    public Task A_list_picked_in_a_space_that_is_being_archived_is_dropped() => Run(async context =>
    {
        var vm = context.Vm;
        await vm.SelectSpaceAsync(context.Space("third"));
        context.HoldCall(nameof(ITaskStore.GetSpacesAsync));
        var archiving = vm.ArchiveSpaceAsync(context.Space("third"));
        await context.ReadStarted();
        context.Sidebar.SelectedItem = context.List(TaskListKind.Waiting);
        context.Release();
        await archiving;

        await context.Settled(SpaceIds.Default, TaskListKind.Inbox, ["captured"]);
        context.AssertCurrentSpace(SpaceIds.Default);
    });

    [Fact]
    public Task A_space_archived_under_a_pick_that_fails_leaves_an_existing_space_current() => Run(async context =>
    {
        var vm = context.Vm;
        await vm.SelectSpaceAsync(context.Space("third"));
        context.HoldCall(nameof(ITaskStore.GetSpacesAsync));
        var archiving = vm.ArchiveSpaceAsync(context.Space("third"));
        await context.ReadStarted();
        context.Picker.SelectedItem = context.Space("other");
        context.FailReadsOf("other");
        context.Release();
        await archiving;

        await context.Settled(SpaceIds.Default, TaskListKind.Inbox, ["captured"]);
        context.AssertCurrentSpace(SpaceIds.Default);
        await context.AssertAddsTo(SpaceIds.Default);
    });

    [Fact]
    public Task A_space_lost_in_a_restore_under_a_pick_that_fails_leaves_an_existing_space_current() => Run(async context =>
    {
        var vm = context.Vm;
        var folder = Directory.CreateTempSubdirectory("openza-restore-source-");
        var source = Path.Combine(folder.FullName, "source.db");
        var other = new SqliteTaskStore(source);
        await other.InitializeAsync();
        await other.UpsertSpaceAsync(new SpaceItem { Id = "other", Name = "Other" });
        await other.UpsertTaskAsync(new TaskItem { Id = "restored", Title = "Restored" });
        await vm.SelectSpaceAsync(context.Space("third"));
        context.HoldCall(nameof(ITaskStore.InitializeAsync));
        var restoring = vm.RestoreDatabaseAsync(source);
        await context.ReadStarted();
        context.Picker.SelectedItem = context.Space("other");
        context.FailReadsOf("other");
        context.Release();
        Assert.True(await restoring);

        await context.Settled(SpaceIds.Default, TaskListKind.Inbox, ["restored"]);
        context.AssertCurrentSpace(SpaceIds.Default);
        await context.AssertAddsTo(SpaceIds.Default);
        // Left in the temp folder if SQLite still holds the file.
        try { folder.Delete(recursive: true); }
        catch (IOException) { }
    });

    [Fact]
    public Task A_sidebar_click_during_startup_changes_nothing()
    {
        return Run(async context =>
        {
            context.Window.UpdateLayout();
            var row = context.Sidebar.ContainerFromItem(context.List(TaskListKind.Waiting))!;
            var point = row.TranslatePoint(new Point(40, row.Bounds.Height / 2), context.Window)!.Value;
            await context.ReadStarted();
            context.Window.MouseDown(point, MouseButton.Left);
            context.Window.MouseUp(point, MouseButton.Left);
            context.Release();
            await context.Started();

            await context.Settled(SpaceIds.Default, TaskListKind.Inbox, ["captured"]);
            Assert.Equal(SpaceIds.Default, context.Preferences.Load().SelectedSpaceId);
        }, context =>
        {
            context.Hold();
            return Task.CompletedTask;
        });
    }

    [Fact]
    public Task Add_pressed_while_another_space_loads_adds_to_the_space_shown() => Run(async context =>
    {
        var vm = context.Vm;
        await SeedConnectedTasksAsync(context);
        // Opening the pane reads the list again, which replaces its rows. Wait for that before looking.
        var seeded = vm.FilteredConnectedTasks.Single();
        context.Window.FindControl<Button>("ConnectedTasksCommand")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => context.Window.FindControl<Border>("ConnectedPane")!.IsVisible && !vm.IsBusy &&
            vm.FilteredConnectedTasks.Count == 1 && !ReferenceEquals(vm.FilteredConnectedTasks[0], seeded));
        context.Window.UpdateLayout();
        context.Hold();
        context.Picker.SelectedItem = context.Space("other");
        await context.ReadStarted();
        // The connected tasks on screen are still this space's, and Add is pressed on one.
        context.Window.UpdateLayout();
        var add = context.Window.FindControl<Border>("ConnectedPane")!.GetVisualDescendants().OfType<Button>().Single(button =>
            button.DataContext is ConnectedTaskViewModel item && Equals(button.Content, item.PrimaryActionText));
        Assert.Equal("mine", ((ConnectedTaskViewModel)add.DataContext!).Source.Id);
        add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        context.Release();
        await Task.Delay(200);
        await Until(() => !vm.IsListPending && !vm.IsBusy);

        var added = Assert.Single(await context.Store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Open }),
            task => task.Title == "From Default");
        Assert.Equal(SpaceIds.Default, added.SpaceId);
    });

    [Fact]
    public Task A_change_of_space_reads_connected_tasks_that_were_never_read()
    {
        var fail = true;
        return Run(async context =>
        {
            await context.Started();
            Assert.Empty(context.Vm.FilteredConnectedTasks);
            fail = false;
            context.Picker.SelectedItem = context.Space("other");

            await context.Settled("other", TaskListKind.Inbox, ["elsewhere"]);
            Assert.Equal(["From Other"], context.Vm.FilteredConnectedTasks.Select(item => item.Source.Title));
        }, async context =>
        {
            await SeedConnectedItemsAsync(context);
            context.Proxy.Intercept = (method, _) => fail && method.Name == nameof(ITaskStore.GetProviderSourceItemsAsync)
                ? Task.FromException<IReadOnlyList<ProviderSourceItem>>(new IOException("not yet")) : null;
        });
    }

    private sealed partial class Context
    {
        public async Task Started()
        {
            await Until(() => Vm.StatusMessage.Length > 0 && Vm.SelectedNavigation is not null && !Vm.IsBusy && !Vm.IsFinishingStartup);
            Window.UpdateLayout();
        }

        /// <summary>Lets one store call run, and holds back its result until Release.</summary>
        public void HoldCall(string name)
        {
            var entered = _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Proxy.Intercept = (method, args) => method.Name != name ? null : method.Invoke(Proxy.Inner, args) switch
            {
                Task<IReadOnlyList<SpaceItem>> spaces => Held(spaces),
                Task<TaskItem?> task => Held(task),
                Task<bool> flag => Held(flag),
                Task plain => Held(Done(plain)),
                var other => other,
            };

            async Task<T> Held<T>(Task<T> call)
            {
                entered.TrySetResult();
                await release.Task;
                return await call;
            }
            static async Task<bool> Done(Task call)
            {
                await call;
                return true;
            }
        }

        /// <summary>Makes every later list read for one space fail, on top of whatever is held.</summary>
        public void FailReadsOf(string spaceId)
        {
            var held = Proxy.Intercept!;
            Proxy.Intercept = (method, args) =>
                method.Name == nameof(ITaskStore.GetTaskListRefreshSnapshotAsync) && ((TaskQuery)args![0]!).SpaceId == spaceId
                    ? Task.FromException<TaskListRefreshSnapshot>(new IOException("disk unavailable"))
                    : held(method, args);
        }

        public async Task AssertAddsTo(string spaceId)
        {
            await Vm.CreateTaskAsync(new("Added after", string.Empty, null, 0, 2, null, string.Empty, false));
            Assert.Equal(spaceId, Assert.Single(await Store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Open }),
                task => task.Title == "Added after").SpaceId);
        }

        public void AssertCurrentSpace(string? spaceId) => Assert.Equal(spaceId, typeof(MainWindowViewModel)
            .GetField("_currentSpaceId", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Vm));
    }
}
