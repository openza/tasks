using Avalonia.Input;
using Avalonia.Headless;
using Avalonia;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Reflection;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.Services;
using Openza.Tasks.Desktop.Services;
using Openza.Tasks.Desktop.Shell;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Tests;

[Collection(nameof(EditorTestCollection))]
public sealed partial class DesktopListSwitchingTests(EditorTestSession fixture)
{
    [Theory]
    [InlineData("list")]
    [InlineData("empty list")]
    [InlineData("recently deleted")]
    [InlineData("calendar")]
    [InlineData("project")]
    [InlineData("no project")]
    [InlineData("space")]
    public Task A_list_changes_only_when_its_rows_have_been_read(string destination) => Run(async context =>
    {
        var vm = context.Vm;
        Func<Task> open = destination switch
        {
            "list" => () => vm.SelectNavigationAsync(context.List(TaskListKind.NextActions)),
            "empty list" => () => vm.SelectNavigationAsync(context.List(TaskListKind.Waiting)),
            "recently deleted" => () => vm.SelectNavigationAsync(context.List(TaskListKind.Deleted)),
            "calendar" => () => vm.SelectNavigationAsync(context.List(TaskListKind.Calendar)),
            "project" => () => vm.SelectProjectAsync(vm.ProjectItems.Single()),
            "no project" => () => vm.SelectProjectPaneRowAsync(vm.ProjectPaneRows[1]),
            _ => () => vm.SelectSpaceAsync(vm.SpaceItems.Single(item => item.SpaceId == "other")),
        };

        await context.AssertChangesTogether(open);
        // And back again, so the destination is also left the same way.
        await context.AssertChangesTogether(() => destination == "space"
            ? vm.SelectSpaceAsync(vm.SpaceItems.Single(item => item.SpaceId == SpaceIds.Default))
            : vm.SelectNavigationAsync(context.List(TaskListKind.Inbox)));
    });

    [Fact]
    public Task Going_to_a_project_and_back_changes_everything_together() => Run(async context =>
    {
        var vm = context.Vm;
        await vm.SelectNavigationAsync(context.List(TaskListKind.NextActions));
        await context.AssertChangesTogether(() => vm.GoToTaskProjectAsync(vm.Tasks.First(row => row.HasOpenTaskProject)));
        Assert.True(vm.CanReturnFromProject);
        await context.AssertChangesTogether(vm.ReturnFromTaskProjectAsync);
        Assert.False(vm.CanReturnFromProject);
        Assert.Equal("Next Actions", vm.PageTitle);
    });

    [Fact]
    public Task Choosing_three_lists_quickly_ends_on_the_last_without_showing_the_others() => Run(async context =>
    {
        var vm = context.Vm;
        var headings = context.RecordHeadings();
        context.Hold();
        var first = vm.SelectNavigationAsync(context.List(TaskListKind.NextActions));
        await context.ReadStarted();
        var second = vm.SelectNavigationAsync(context.List(TaskListKind.Waiting));
        var third = vm.SelectNavigationAsync(context.List(TaskListKind.Today));
        Assert.Equal(TaskListKind.Today, vm.SelectedSidebarNavigation?.Kind);
        Assert.Equal("Inbox", vm.PageTitle);
        context.Release();
        await Task.WhenAll(first, second, third);

        Assert.Equal("Today", vm.PageTitle);
        Assert.Equal(["Today"], headings.Distinct());
        Assert.False(vm.IsListPending);
    });

    [Fact]
    public Task Quick_picks_in_the_sidebar_keep_the_highlight_and_end_on_the_last() => Run(async context =>
    {
        var vm = context.Vm;
        var navigation = context.Window.FindControl<ListBox>("NavigationList")!;
        var headings = context.RecordHeadings();
        context.Hold();
        navigation.SelectedItem = context.List(TaskListKind.NextActions);
        await context.ReadStarted();
        navigation.SelectedItem = context.List(TaskListKind.Waiting);
        navigation.SelectedItem = context.List(TaskListKind.Today);
        Assert.Same(context.List(TaskListKind.Today), navigation.SelectedItem);
        context.Release();
        await Until(() => vm.PageTitle == "Today" && !vm.IsListPending && !vm.IsBusy);

        Assert.Same(context.List(TaskListKind.Today), navigation.SelectedItem);
        Assert.Equal(["Today"], headings.Distinct());

        // Going back to the list still on screen while another loads stays there.
        headings.Clear();
        context.Hold();
        navigation.SelectedItem = context.List(TaskListKind.Inbox);
        await context.ReadStarted();
        navigation.SelectedItem = context.List(TaskListKind.Today);
        context.Release();
        await Task.Delay(100);
        await Until(() => !vm.IsListPending && !vm.IsBusy);
        Assert.Equal("Today", vm.PageTitle);
        Assert.Same(context.List(TaskListKind.Today), navigation.SelectedItem);
        Assert.DoesNotContain("Inbox", headings);
    });

    [Fact]
    public Task A_project_or_space_chosen_while_a_list_loads_is_opened_next() => Run(async context =>
    {
        var vm = context.Vm;
        await vm.SelectNavigationAsync(context.List(TaskListKind.Open));
        context.Window.UpdateLayout();
        context.Hold();
        context.Window.FindControl<ListBox>("NavigationList")!.SelectedItem = context.List(TaskListKind.NextActions);
        await context.ReadStarted();
        context.Window.FindControl<ListBox>("ProjectList")!.SelectedItem = vm.ProjectItems.Single();
        context.Release();
        await Until(() => vm.PageTitle == "Alpha" && !vm.IsListPending && !vm.IsBusy);

        context.Hold();
        context.Window.FindControl<ListBox>("NavigationList")!.SelectedItem = context.List(TaskListKind.Inbox);
        await context.ReadStarted();
        var picker = context.Window.FindControl<ComboBox>("SpacePicker")!;
        picker.SelectedItem = vm.SpaceItems.Single(item => item.SpaceId == "other");
        context.Release();
        await Until(() => vm.Tasks.Count == 1 && vm.Tasks[0].Task.Id == "elsewhere" && !vm.IsListPending && !vm.IsBusy);
        Assert.Equal("other", vm.SelectedSpace?.SpaceId);
        Assert.Equal("Inbox", vm.PageTitle);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task A_failed_read_keeps_the_old_list_and_moves_the_highlight_back(bool space) => Run(async context =>
    {
        var vm = context.Vm;
        var before = context.Shown();
        var highlight = vm.SelectedSidebarNavigation;
        var spaceBefore = vm.SelectedSpace;
        context.Proxy.Intercept = (method, _) => method.Name == nameof(ITaskStore.GetTaskListRefreshSnapshotAsync)
            ? Task.FromException<TaskListRefreshSnapshot>(new IOException("disk unavailable")) : null;

        if (space) await vm.SelectSpaceAsync(vm.SpaceItems.Single(item => item.SpaceId == "other"));
        else await vm.SelectNavigationAsync(context.List(TaskListKind.Waiting));
        // The window reads the old space again when the picker moves back.
        await Until(() => !vm.IsListPending && !vm.IsBusy);

        Assert.Equal(before, context.Shown());
        Assert.Same(highlight, vm.SelectedSidebarNavigation);
        Assert.Same(spaceBefore, vm.SelectedSpace);
        Assert.False(vm.IsListPending);
        Assert.Contains("disk unavailable", vm.StatusMessage);
        Assert.True(vm.IsStatusMessagePersistent);
    });

    [Fact]
    public Task Sort_and_filters_change_with_the_rows_and_stay_with_their_own_list() => Run(async context =>
    {
        var vm = context.Vm;
        var next = context.List(TaskListKind.NextActions);
        await vm.SelectNavigationAsync(next);
        vm.SortIndex = 3;
        vm.PriorityFilterIndex = 1;
        await vm.ApplyListOptionsAsync();
        await vm.SelectNavigationAsync(context.List(TaskListKind.Inbox));
        Assert.Equal((0, 0), (vm.SortIndex, vm.PriorityFilterIndex));

        context.Hold();
        var opening = vm.SelectNavigationAsync(next);
        await context.ReadStarted();
        Assert.Equal((0, 0), (vm.SortIndex, vm.PriorityFilterIndex));
        // A change made now belongs to the list on screen, which is still Inbox.
        vm.SortIndex = 1;
        context.Release();
        await opening;

        Assert.Equal((3, 1), (vm.SortIndex, vm.PriorityFilterIndex));
        var key = new Openza.Tasks.Desktop.ViewModels.Navigation.TaskViewContext(vm.SelectedSpace?.SpaceId, TaskListKind.NextActions).PreferencesKey;
        Assert.Equal(3, context.Preferences.Load().TaskViewSettings[key].SortIndex);
    });

    [Fact]
    public Task Row_buttons_and_empty_message_follow_the_shown_list() => Run(async context =>
    {
        var vm = context.Vm;
        bool Visible(string name) => context.Window.GetVisualDescendants().OfType<Button>().Any(button =>
            button.IsEffectivelyVisible && (AutomationProperties.GetName(button) ?? button.Content as string)?.StartsWith(name, StringComparison.Ordinal) == true);
        bool Says(string text) => context.Window.GetVisualDescendants().OfType<TextBlock>()
            .Any(block => block.IsEffectivelyVisible && block.Text == text);
        var heading = context.Window.FindControl<TextBlock>("TaskPageTitle")!;

        async Task<bool> Held(TaskListKind kind, Action whileHeld)
        {
            context.Hold();
            var opening = vm.SelectNavigationAsync(context.List(kind));
            await context.ReadStarted();
            context.Window.UpdateLayout();
            whileHeld();
            context.Release();
            await opening;
            context.Window.UpdateLayout();
            return true;
        }

        await Held(TaskListKind.Deleted, () =>
        {
            Assert.False(Visible("Restore"));
            Assert.False(Visible("Delete permanently"));
            Assert.Equal("Inbox", heading.Text);
        });
        Assert.True(Visible("Restore"));
        Assert.Equal("Recently deleted", heading.Text);

        await Held(TaskListKind.Waiting, () =>
        {
            Assert.True(Visible("Restore"));
            Assert.False(Says("Nothing waiting"));
        });
        Assert.False(Visible("Restore"));
        Assert.True(Says("Nothing waiting"));

        await Held(TaskListKind.Inbox, () =>
        {
            Assert.True(Says("Nothing waiting"));
            Assert.False(Says("Inbox is clear"));
        });
        Assert.False(Says("Nothing waiting"));
        Assert.Equal("Inbox", heading.Text);
    });

    [Fact]
    public Task The_progress_line_shows_only_for_a_slow_read() => Run(async context =>
    {
        var vm = context.Vm;
        var line = context.Window.FindControl<ProgressBar>("ListProgressBar")!;
        var shown = false;
        line.PropertyChanged += (_, e) => { if (e.Property == Avalonia.Visual.IsVisibleProperty && line.IsVisible) shown = true; };
        await vm.SelectNavigationAsync(context.List(TaskListKind.NextActions));
        Assert.False(shown);

        context.Hold();
        var opening = vm.SelectNavigationAsync(context.List(TaskListKind.Inbox));
        await context.ReadStarted();
        Assert.False(line.IsVisible);
        await Until(() => line.IsVisible);
        context.Release();
        await opening;
        Assert.False(line.IsVisible);
    });

    [Fact]
    public Task No_empty_message_shows_before_the_first_read() => Run(async context =>
    {
        var vm = new MainWindowViewModel(context.Store, new InMemoryCredentialStore(), preferencesStore: context.Preferences);
        Assert.False(vm.ShowEmptyState);
        context.Hold();
        var starting = vm.InitializeAsync();
        await context.ReadStarted();
        Assert.False(vm.ShowEmptyState);
        context.Release();
        await starting;
        Assert.False(vm.ShowEmptyState);
    });

    [Fact]
    public Task Changing_list_replaces_the_rows_in_one_step() => Run(async context =>
    {
        var vm = context.Vm;
        var rows = new List<NotifyCollectionChangedAction>();
        var entries = new List<NotifyCollectionChangedAction>();
        vm.Tasks.CollectionChanged += (_, e) => rows.Add(e.Action);
        vm.TaskEntries.CollectionChanged += (_, e) => entries.Add(e.Action);

        await vm.SelectNavigationAsync(context.List(TaskListKind.Open));
        Assert.Equal(NotifyCollectionChangedAction.Reset, Assert.Single(rows));
        // The entries already there take the new list's rows; only the extra ones arrive, in one notice.
        Assert.Equal(NotifyCollectionChangedAction.Add, Assert.Single(entries));
        Assert.Equal(vm.Tasks.Select(row => row.Task.Id).Order(),
            vm.TaskEntries.Where(entry => entry.IsTask).Select(entry => entry.Task!.Task.Id).Order());
        // A refresh finds nothing to change, so every kept entry shows what a new one would.
        rows.Clear();
        entries.Clear();
        await vm.ApplySearchAsync();
        Assert.Empty(rows);
        Assert.Empty(entries);

        await vm.SelectNavigationAsync(context.List(TaskListKind.Inbox));
        Assert.Equal(NotifyCollectionChangedAction.Reset, Assert.Single(rows));
        Assert.Equal(NotifyCollectionChangedAction.Remove, Assert.Single(entries));
        Assert.Equal(vm.Tasks.Select(row => row.Task.Id).Order(),
            vm.TaskEntries.Where(entry => entry.IsTask).Select(entry => entry.Task!.Task.Id).Order());

        rows.Clear();
        entries.Clear();
        await vm.ApplySearchAsync();
        Assert.Empty(rows);
        Assert.Empty(entries);
    });

    [Fact]
    public Task Calendar_items_are_built_only_for_Calendar_and_follow_changes_made_elsewhere() => Run(async context =>
    {
        var vm = context.Vm;
        var calendar = vm.CalendarDay;
        // The window opened on Inbox, which has a task planned today elsewhere in the space.
        Assert.Empty(calendar.BlockPickerTasks);
        Assert.Empty(calendar.FilteredTodayTasks);
        Assert.Empty(calendar.Blocks);

        await vm.SelectNavigationAsync(context.List(TaskListKind.Calendar));
        Assert.Contains(calendar.BlockPickerTasks, row => row.Task.Id == "next");
        Assert.Contains(calendar.FilteredTodayTasks, row => row.Task.Id == "next");

        await vm.SelectNavigationAsync(context.List(TaskListKind.Inbox));
        var today = DateOnly.FromDateTime(DateTime.Today);
        await context.Store.UpsertTaskAsync(new TaskItem
        {
            Id = "block", Title = "Planned block", PlannedOn = today,
            ScheduledStart = new DateTimeOffset(DateTime.Today.AddHours(10)),
            ScheduledEnd = new DateTimeOffset(DateTime.Today.AddHours(11)),
        });
        await context.Store.CompleteTaskAsync("next");

        await vm.SelectNavigationAsync(context.List(TaskListKind.Calendar));
        Assert.Contains(calendar.FilteredTodayTasks, row => row.Task.Id == "block");
        Assert.DoesNotContain(calendar.FilteredTodayTasks, row => row.Task.Id == "next");
        Assert.DoesNotContain(calendar.BlockPickerTasks, row => row.Task.Id == "next");
        Assert.Contains(calendar.Blocks, block => block.Task.Id == "block");

        // And while Calendar itself is on screen.
        await context.Store.UpsertTaskAsync(new TaskItem { Id = "late", Title = "Added outside", PlannedOn = today });
        await vm.ApplySearchAsync();
        Assert.Contains(calendar.FilteredTodayTasks, row => row.Task.Id == "late");
    });

    [Fact]
    public Task Row_buttons_are_built_when_a_row_is_pointed_at_or_focused() => Run(async context =>
    {
        var window = context.Window;
        var list = window.FindControl<ListBox>("TaskList")!;
        await context.Vm.SelectNavigationAsync(context.List(TaskListKind.Open));
        window.UpdateLayout();
        Button[] Actions() => list.GetVisualDescendants().OfType<Button>().Where(button => button.Classes.Contains("row-action")).ToArray();
        Control Named(string name) => list.GetVisualDescendants().OfType<Control>().First(control => AutomationProperties.GetName(control) == name);
        Assert.Empty(Actions());

        // Something inside a row takes the focus.
        Named("Complete Captured").Focus();
        window.UpdateLayout();
        Assert.Equal(2, Actions().Length);
        var more = (Button)Named("More actions for Captured");
        Assert.True(more.Focus(NavigationMethod.Tab));
        Assert.Same(more, window.FocusManager!.GetFocusedElement());

        // The row itself takes the focus, as when arrowing through the list.
        Named("Complete Next one").FindAncestorOfType<ListBoxItem>()!.Focus();
        window.UpdateLayout();
        Assert.Equal(4, Actions().Length);
        Assert.Contains(Actions(), button => AutomationProperties.GetName(button) == "More actions for Next one");

        // Pointer.
        var other = Named("Complete No project");
        window.MouseMove(other.TranslatePoint(new Point(60, 10), window)!.Value);
        window.UpdateLayout();
        Assert.Equal(6, Actions().Length);
    });

    [Fact]
    public Task A_finished_row_stays_a_moment_after_its_completion_is_saved() => Run(async context =>
    {
        var vm = context.Vm;
        await vm.SelectNavigationAsync(context.List(TaskListKind.Open));
        bool Listed(string id) => vm.TaskEntries.Any(entry => entry.Task?.Task.Id == id);
        var captured = vm.Tasks.Single(task => task.Task.Id == "captured").Task;
        var loose = vm.Tasks.Single(task => task.Task.Id == "loose").Task;

        Assert.True(await vm.ToggleTaskCompletionAsync(captured));
        // Saved at once; the row stays, showing its filled ring.
        Assert.True((await context.Store.GetTaskAsync("captured"))!.IsCompleted);
        Assert.True(vm.TaskEntries.Single(entry => entry.Task?.Task.Id == "captured").Task!.Task.IsCompleted);

        // A second quick finish is saved too, and both rows leave together.
        Assert.True(await vm.ToggleTaskCompletionAsync(loose));
        Assert.True((await context.Store.GetTaskAsync("loose"))!.IsCompleted);
        Assert.True(Listed("captured") && Listed("loose"));
        await Until(() => !Listed("captured") && !Listed("loose"));
        Assert.True(vm.ShowUndoTaskBulkAction || vm.StatusMessage == "Task completed");
    });

    [Fact]
    public Task A_finished_row_can_be_reopened_while_it_stays() => Run(async context =>
    {
        var vm = context.Vm;
        await vm.SelectNavigationAsync(context.List(TaskListKind.Open));
        var captured = vm.Tasks.Single(task => task.Task.Id == "captured").Task;
        Assert.True(await vm.ToggleTaskCompletionAsync(captured));
        var lingering = vm.TaskEntries.Single(entry => entry.Task?.Task.Id == "captured").Task!.Task;
        Assert.True(await vm.ToggleTaskCompletionAsync(lingering));
        Assert.False((await context.Store.GetTaskAsync("captured"))!.IsCompleted);
        await Task.Delay(MainWindowViewModel.CompletionLingerDelay + TimeSpan.FromMilliseconds(300));
        Assert.Contains(vm.TaskEntries, entry => entry.Task?.Task.Id == "captured" && !entry.Task.Task.IsCompleted);
    });

    [Fact]
    public Task Arrow_keys_move_the_highlight_and_switch_the_open_task_only_when_one_is_open() => Run(async context =>
    {
        var window = context.Window;
        var vm = context.Vm;
        var list = window.FindControl<ListBox>("TaskList")!;
        await vm.SelectNavigationAsync(context.List(TaskListKind.Open));
        window.UpdateLayout();
        Assert.False(vm.HasSelectedTask);
        var firstRow = list.Items.Cast<object>().ToList().FindIndex(item => item is TaskListEntryViewModel { Task: not null });
        list.ScrollIntoView(firstRow);
        window.UpdateLayout();
        list.ContainerFromIndex(firstRow)!.Focus();

        // Nothing open: Down only moves the highlight.
        window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
        await Until(() => list.SelectedItem is TaskListEntryViewModel { Task: not null });
        await Task.Delay(150);
        Assert.False(vm.HasSelectedTask);

        // Enter opens the highlighted task.
        var highlighted = ((TaskListEntryViewModel)list.SelectedItem!).Task!.Task.Id;
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        await Until(() => vm.SelectedTask?.Task.Id == highlighted);

        // A task open: Down switches the open task.
        await Task.Delay(100);
        window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
        await Until(() => vm.SelectedTask is { } open && open.Task.Id != highlighted);
    });

    private Task Run(Func<Context, Task> action, Func<Context, Task>? beforeShow = null, bool realStore = false) => fixture.Session.Dispatch(async () =>
    {
        var directory = Directory.CreateTempSubdirectory("openza-list-switching-");
        try
        {
            var sqlite = new SqliteTaskStore(Path.Combine(directory.FullName, "tasks.db"));
            await sqlite.InitializeAsync();
            await sqlite.UpsertSpaceAsync(new SpaceItem { Id = "other", Name = "Other" });
            await sqlite.UpsertSpaceAsync(new SpaceItem { Id = "third", Name = "Third" });
            await sqlite.UpsertProjectAsync(new ProjectItem { Id = "alpha", Name = "Alpha" });
            var today = DateOnly.FromDateTime(DateTime.Today);
            await sqlite.UpsertTaskAsync(new TaskItem { Id = "captured", Title = "Captured" });
            await sqlite.UpsertTaskAsync(new TaskItem { Id = "next", Title = "Next one", ProjectId = "alpha", Status = TaskItemStatus.Next, PlannedOn = today });
            await sqlite.UpsertTaskAsync(new TaskItem { Id = "loose", Title = "No project", Status = TaskItemStatus.Next });
            await sqlite.UpsertTaskAsync(new TaskItem { Id = "gone", Title = "Deleted one" });
            await sqlite.UpsertTaskAsync(new TaskItem { Id = "elsewhere", Title = "Elsewhere", SpaceId = "other" });
            // Deleted through the service on the real store, so that it lands in Recently deleted.
            await new TaskApplicationService(sqlite).DeleteTaskAsync("gone");
            var store = DispatchProxy.Create<ITaskStore, DesktopStartupRefreshTests.ThreadCheckingStore>();
            var proxy = (DesktopStartupRefreshTests.ThreadCheckingStore)store;
            proxy.Inner = sqlite;
            var preferences = new DesktopPreferencesStore(Path.Combine(directory.FullName, "settings.json"));
            await preferences.SaveAsync(new()
            {
                AutomaticSyncEnabled = false, AutomaticRestorePointsEnabled = false, ShowGetStarted = false,
                SelectedSpaceId = SpaceIds.Default, HasSelectedSpace = true,
            });
            var backups = new BackupService(Path.Combine(directory.FullName, "tasks.db"), Path.Combine(directory.FullName, "backups"));
            // Some of what the store does, such as making the next round of a repeat, needs the real one.
            var vm = new MainWindowViewModel(realStore ? sqlite : store, new InMemoryCredentialStore(), preferencesStore: preferences,
                backupService: backups);
            var window = new MainWindow(vm)
            {
                Width = 1600, Height = 900, WindowState = WindowState.Normal,
                RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Light,
            };
            try
            {
                var context = new Context(window, vm, store, proxy, preferences);
                if (beforeShow is not null) await beforeShow(context);
                window.Show();
                // With something arranged before startup, the test waits for startup itself.
                if (beforeShow is null) await context.Started();
                await action(context);
            }
            finally { window.Close(); await Task.Delay(100); }
        }
        finally { TestDirectory.Delete(directory.FullName); }
        return true;
    }, CancellationToken.None);

    private static async Task Until(Func<bool> condition)
    {
        var end = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < end) await Task.Delay(10);
        Assert.True(condition(), "Expected state was not reached.");
    }

    private sealed partial class Context(MainWindow window, MainWindowViewModel vm, ITaskStore store,
        DesktopStartupRefreshTests.ThreadCheckingStore proxy, DesktopPreferencesStore preferences)
    {
        private TaskCompletionSource _entered = null!;
        private TaskCompletionSource _release = null!;

        public MainWindow Window => window;
        public MainWindowViewModel Vm => vm;
        public ITaskStore Store => store;
        public DesktopStartupRefreshTests.ThreadCheckingStore Proxy => proxy;
        public DesktopPreferencesStore Preferences => preferences;

        public NavigationItemViewModel List(TaskListKind kind) => vm.NavigationItems.Single(item => item.Kind == kind);

        /// <summary>Holds back every read of a task list until Release.</summary>
        public void Hold()
        {
            var entered = _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            proxy.Intercept = (method, args) => method.Name == nameof(ITaskStore.GetTaskListRefreshSnapshotAsync)
                ? Pause((TaskQuery)args![0]!) : null;

            async Task<TaskListRefreshSnapshot> Pause(TaskQuery query)
            {
                entered.TrySetResult();
                await release.Task;
                return await proxy.Inner.GetTaskListRefreshSnapshotAsync(query);
            }
        }

        public Task ReadStarted() => _entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        public void Release() => _release.TrySetResult();

        /// <summary>Everything that has to belong to one list.</summary>
        public string Shown() => string.Join(" | ",
            vm.PageTitle, vm.PageSubtitle, string.Join(",", vm.Tasks.Select(row => row.Task.Id)),
            $"entries={string.Join(",", vm.TaskEntries.Select(entry => entry.Task?.Task.Id ?? entry.GroupKey))}",
            $"deleted={vm.IsRecentlyDeletedView}", $"empty={vm.ShowEmptyState}", vm.EmptyStateTitle, vm.EmptyStateMessage,
            vm.SortSummary, vm.GroupSummary, vm.FilterSummary, $"back={vm.CanReturnFromProject}",
            $"calendar={vm.IsCalendarListView}", $"noProject={vm.IsNoProjectView}", vm.SelectedProject?.Title);

        public List<string> RecordHeadings()
        {
            var headings = new List<string>();
            vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.PageTitle)) headings.Add(vm.PageTitle); };
            return headings;
        }

        public async Task AssertChangesTogether(Func<Task> open)
        {
            var before = Shown();
            var seen = new List<string>();
            PropertyChangedEventHandler record = (_, _) => seen.Add(Shown());
            vm.PropertyChanged += record;
            try
            {
                Hold();
                var opening = open();
                await ReadStarted();
                Assert.True(vm.IsListPending);
                Assert.Equal(before, Shown());
                Release();
                await opening;
            }
            finally { vm.PropertyChanged -= record; }
            var after = Shown();
            Assert.NotEqual(before, after);
            // No notice may be answered with part of one list and part of the other.
            Assert.All(seen, state => Assert.True(state == before || state == after,
                $"Mixed state:{Environment.NewLine}{state}{Environment.NewLine}before: {before}{Environment.NewLine}after: {after}"));
            Assert.False(vm.IsListPending);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        }
    }
}
