using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Desktop.Dialogs;
using Openza.Tasks.Desktop.Shell;
using Openza.Tasks.Desktop.ViewModels;
using Openza.Tasks.Desktop.Views;

namespace Openza.Tasks.Tests;

public sealed partial class DesktopControlBehaviorTests
{
    [Fact]
    public Task Sidebar_shows_status_rings_only_for_the_four_status_lists() => Run(async context =>
    {
        var navigation = context.Window.FindControl<ListBox>("NavigationList")!;
        await Until(() => navigation.GetVisualDescendants().OfType<ListBoxItem>().Count() == context.Vm.NavigationItems.Count);
        var expected = new Dictionary<TaskListKind, TaskItemStatus>
        {
            [TaskListKind.Inbox] = TaskItemStatus.Inbox,
            [TaskListKind.NextActions] = TaskItemStatus.Next,
            [TaskListKind.Waiting] = TaskItemStatus.Waiting,
            [TaskListKind.Someday] = TaskItemStatus.Someday,
        };
        foreach (var container in navigation.GetVisualDescendants().OfType<ListBoxItem>())
        {
            var item = Assert.IsType<NavigationItemViewModel>(container.DataContext);
            var mark = container.GetVisualDescendants().OfType<StatusMark>().Single();
            var icon = container.GetVisualDescendants().OfType<FluentIcons.Avalonia.FluentIcon>().Single();
            if (expected.TryGetValue(item.Kind, out var status))
            {
                Assert.True(mark.IsEffectivelyVisible, item.Title);
                Assert.False(icon.IsVisible, item.Title);
                Assert.Equal(status, mark.Status);
                Assert.Equal(container.Foreground, mark.Foreground);
            }
            else
            {
                Assert.False(mark.IsVisible, item.Title);
                Assert.True(icon.IsEffectivelyVisible, item.Title);
            }
        }
    });

    [Fact]
    public Task Sidebar_groups_statuses_dates_and_the_rest_and_counts_only_five_lists() => Run(async context =>
    {
        var vm = context.Vm;
        Assert.Equal(
            ["Inbox", "Next Actions", "Waiting For", "Someday", "Today", "Calendar", "Overdue", "Projects", "Completed", "Recently deleted"],
            vm.NavigationItems.Select(item => item.Title));
        Assert.Equal([TaskListKind.Today, TaskListKind.Open],
            vm.NavigationItems.Where(item => item.StartsGroup).Select(item => item.Kind));
        Assert.Equal([TaskListKind.Inbox, TaskListKind.NextActions, TaskListKind.Waiting, TaskListKind.Today, TaskListKind.Overdue],
            vm.NavigationItems.Where(item => item.ShowsCount).Select(item => item.Kind));

        var navigation = context.Window.FindControl<ListBox>("NavigationList")!;
        await Until(() => navigation.GetVisualDescendants().OfType<ListBoxItem>().Count() == vm.NavigationItems.Count);
        foreach (var item in vm.NavigationItems)
        {
            item.Count = 3;
            Assert.Equal(item.ShowsCount, item.HasCount);
        }
        // Every row is a list. A group's line sits inside its first row, so nothing else can be chosen.
        Assert.All(navigation.GetVisualDescendants().OfType<ListBoxItem>(),
            container => Assert.IsType<NavigationItemViewModel>(container.DataContext));
        var lines = navigation.GetVisualDescendants().OfType<Border>()
            .Where(border => border.Classes.Contains("nav-group-line") && border.IsEffectivelyVisible).ToList();
        Assert.Equal(2, lines.Count);

        var someday = vm.NavigationItems.Single(item => item.Kind == TaskListKind.Someday);
        navigation.SelectedItem = someday;
        await Until(() => vm.SelectedNavigation == someday && !vm.IsBusy);
        var container = navigation.ContainerFromItem(someday)!;
        container.Focus(NavigationMethod.Directional);
        context.Window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
        await Until(() => vm.SelectedNavigation?.Kind == TaskListKind.Today && !vm.IsBusy);
    });

    [Fact]
    public Task Space_picker_shows_only_with_two_spaces_and_the_title_then_names_the_space() => Run(async context =>
    {
        var vm = context.Vm;
        var area = context.Window.FindControl<Panel>("SpacePickerArea")!;
        var name = context.Window.FindControl<TextBlock>("TaskPageSpaceName")!;
        Assert.Equal(1, vm.SpaceItems.Count(item => item.Space is not null));
        Assert.False(area.IsVisible);
        Assert.False(name.IsVisible);

        await vm.CreateSpaceAsync("Side projects");
        await Until(() => vm.HasSeveralSpaces && !vm.IsBusy);
        Assert.True(area.IsVisible);
        Assert.True(name.IsEffectivelyVisible);
        Assert.Equal(vm.SpaceItems.Single(item => item.SpaceId == vm.SelectedSpace!.SpaceId).Title, name.Text);
        Assert.NotEqual("All spaces", name.Text);

        // The picker stays at the bottom, below the lists.
        var picker = context.Window.FindControl<ComboBox>("SpacePicker")!;
        var navigation = context.Window.FindControl<ListBox>("NavigationList")!;
        context.Window.UpdateLayout();
        Assert.True(picker.TranslatePoint(new Point(0, 0), context.Window)!.Value.Y >
            navigation.TranslatePoint(new Point(0, 0), context.Window)!.Value.Y);
    });

    [Fact]
    public Task Inactive_sidebar_keeps_the_count_colour_on_the_chosen_list() => Run(async context =>
    {
        var vm = context.Vm;
        var navigation = context.Window.FindControl<ListBox>("NavigationList")!;
        await Until(() => !vm.IsBusy);
        context.Window.UpdateLayout();
        var row = (ListBoxItem)navigation.ContainerFromItem(vm.SelectedNavigation!)!;
        var count = row.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Classes.Contains("nav-count"));
        Assert.True(context.Window.TryFindResource("OpenzaSidebarCountBrush", context.Window.ActualThemeVariant, out var countBrush));
        Assert.True(context.Window.TryFindResource("OpenzaSidebarSelectedTextBrush", context.Window.ActualThemeVariant, out var selectedText));
        Assert.Equal(selectedText, count.Foreground);

        navigation.Classes.Add("navigation-inactive");
        context.Window.UpdateLayout();
        Assert.Equal(countBrush, count.Foreground);
    });

    [Fact]
    public Task Every_sidebar_list_still_opens_including_recently_deleted() => Run(async context =>
    {
        var vm = context.Vm;
        var navigation = context.Window.FindControl<ListBox>("NavigationList")!;
        foreach (var item in vm.NavigationItems.Reverse())
        {
            navigation.SelectedItem = item;
            await Until(() => vm.SelectedNavigation == item && !vm.IsBusy);
            Assert.Equal(item.PageTitle, vm.PageTitle);
        }
        Assert.Equal(TaskListKind.Inbox, vm.SelectedNavigation!.Kind);
    });

    [Fact]
    public Task Project_jump_sort_and_group_keep_suspended_filters_saved() => Run(async context =>
    {
        var vm = context.Vm;
        var source = vm.NavigationItems.Single(item => item.Kind == TaskListKind.NextActions);
        var navigation = context.Window.FindControl<ListBox>("NavigationList")!;
        navigation.SelectedItem = source;
        await Until(() => vm.SelectedNavigation == source && !vm.IsBusy);
        var label = vm.LabelFilterOptions.Single(option => option.LabelId is not null);
        var key = new Openza.Tasks.Desktop.ViewModels.Navigation.TaskViewContext(
            vm.SelectedSpace?.SpaceId, TaskListKind.Open, vm.ProjectItems.Single().Project.Id).PreferencesKey;
        await context.Preferences.UpdateAsync(preferences =>
        {
            preferences.TaskViewSettings[key] = new() { PriorityFilterIndex = 1, RepeatFilterIndex = 2, LabelFilterId = label.LabelId };
            return preferences;
        });
        context.Window.UpdateLayout();
        var list = context.Window.FindControl<ListBox>("TaskList")!;
        var link = list.GetVisualDescendants().OfType<Button>().First(button =>
            button.IsEffectivelyVisible && AutomationProperties.GetName(button) == "Go to project Release");
        var back = context.Window.FindControl<Button>("ProjectBackButton")!;
        link.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => back.IsFocused && !vm.IsBusy);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        Assert.Equal(0, vm.PriorityFilterIndex);
        Assert.Equal(0, vm.RepeatFilterIndex);
        Assert.Null(vm.SelectedLabelFilter?.LabelId);

        vm.SortIndex = 3;
        vm.GroupIndex = 4;
        await vm.ApplyListOptionsAsync();
        var saved = context.Preferences.Load().TaskViewSettings[key];

        Assert.Equal(3, saved.SortIndex);
        Assert.Equal(4, saved.GroupIndex);
        Assert.Equal(1, saved.PriorityFilterIndex);
        Assert.Equal(2, saved.RepeatFilterIndex);
        Assert.Equal(label.LabelId, saved.LabelFilterId);
    });

    [Fact]
    public Task Project_back_keeps_the_editor_open_when_a_saved_edit_removes_its_row() => Run(async context =>
    {
        var vm = context.Vm;
        var list = context.Window.FindControl<ListBox>("TaskList")!;
        vm.SearchText = "Control test 0";
        await vm.ApplySearchAsync();
        list.SelectedItem = vm.TaskEntries.Single(entry => entry.IsTask);
        await Until(() => vm.SelectedTask?.Task.Id == "task-0");
        vm.DetailTitle = "Renamed task";

        var back = context.Window.FindControl<Button>("ProjectBackButton")!;
        context.Window.FindEditorControl<Button>("DetailGoToProjectButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => back.IsFocused && !vm.IsBusy);
        // Back is focused just before the jump finishes; until it has, a click on Back is ignored.
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => !back.IsVisible && !vm.IsBusy);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

        Assert.Equal("Control test 0", vm.SearchText);
        Assert.Empty(vm.Tasks);
        Assert.Equal("task-0", vm.SelectedTask?.Task.Id);
        Assert.Equal("Renamed task", vm.DetailTitle);
        Assert.True(context.Window.FindControl<Border>("DetailsPane")!.IsVisible);
    });

    [Fact]
    public Task Project_back_does_not_select_a_group_header_when_no_task_was_selected() => Run(async context =>
    {
        var vm = context.Vm;
        var list = context.Window.FindControl<ListBox>("TaskList")!;
        vm.GroupIndex = 2;
        await vm.ApplyListOptionsAsync();
        Assert.True(vm.TaskEntries[0].IsHeader);
        Assert.Null(list.SelectedItem);
        Assert.Null(vm.SelectedTask);
        context.Window.UpdateLayout();
        var link = list.GetVisualDescendants().OfType<Button>().First(button =>
            AutomationProperties.GetName(button) == "Go to project Release");
        // Grouped by project, rows hide their own project link (the heading names it), so click it directly.
        Assert.False(link.IsEffectivelyVisible);
        var back = context.Window.FindControl<Button>("ProjectBackButton")!;
        link.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => back.IsFocused && !vm.IsBusy);
        back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => !back.IsVisible && !vm.IsBusy);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

        Assert.True(vm.TaskEntries[0].IsHeader);
        Assert.Null(list.SelectedItem);
        Assert.Null(vm.SelectedTask);
    });

    [Theory]
    [InlineData(TaskListKind.NextActions)]
    [InlineData(TaskListKind.Open)]
    public Task Task_project_link_selects_its_row_and_back_restores_list_state(TaskListKind sourceKind) => Run(async context =>
    {
        var original = (await context.Store.GetTaskAsync("task-0"))!;
        for (var i = 0; i < 25; i++)
        {
            await context.Store.UpsertTaskAsync(original with
            {
                Id = $"project-jump-{i:D2}",
                Title = $"Control test extra {i:D2}",
            });
        }

        // Wide enough that the list keeps row project links with the projects list and an open task beside it.
        context.Window.Width = 1600;
        await Until(() => context.Window.ClientSize.Width == 1600);
        var navigation = context.Window.FindControl<ListBox>("NavigationList")!;
        var projects = context.Window.FindControl<ListBox>("ProjectList")!;
        var projectsNav = context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Open);
        var source = context.Vm.NavigationItems.Single(item => item.Kind == sourceKind);
        await context.Vm.ApplySearchAsync();
        navigation.SelectedItem = source;
        await Until(() => context.Vm.SelectedNavigation == source && !context.Vm.IsBusy &&
            context.Vm.Tasks.Any(item => item.Task.Id == "project-jump-24"));
        context.Vm.ProjectSearchText = "unmatched project";
        await context.Vm.ApplyProjectFilterAsync();
        var originalProjectRow = sourceKind == TaskListKind.Open ? context.Vm.ProjectPaneRows[0] : null;
        Assert.Same(originalProjectRow, projects.SelectedItem);
        context.Vm.SearchText = "Control test";
        context.Vm.PriorityFilterIndex = 1;
        context.Vm.GroupIndex = 0;
        await context.Vm.ApplyListOptionsAsync();

        var list = context.Window.FindControl<ListBox>("TaskList")!;
        list.SelectedItem = context.Vm.TaskEntries.Single(item => item.Task?.Task.Id == original.Id);
        await Until(() => context.Vm.SelectedTask?.Task.Id == original.Id && ListOptionsIdle(context.Window) && !context.Vm.IsBusy);
        context.Window.UpdateLayout();
        var scroll = Assert.IsType<ScrollViewer>(list.Scroll);
        scroll.Offset = new Vector(0, 450);
        context.Window.UpdateLayout();
        var offset = scroll.Offset;
        Assert.True(offset.Y > 0);
        Button VisibleProjectLink() => list.GetVisualDescendants().OfType<Button>().First(button =>
            button.IsEffectivelyVisible && AutomationProperties.GetName(button) == "Go to project Release" &&
            button.TranslatePoint(default, list) is { Y: > 10 } origin && origin.Y < list.Bounds.Height - 25 &&
            button.DataContext is TaskListEntryViewModel { Task.Task.Id: var id } && id != original.Id);
        var link = VisibleProjectLink();
        var target = Assert.IsType<TaskListEntryViewModel>(link.DataContext).Task!.Task.Id;
        double? TargetViewportY() => context.Vm.TaskEntries.FirstOrDefault(item => item.Task?.Task.Id == target) is { } entry
            ? list.ContainerFromItem(entry)?.TranslatePoint(default, scroll)?.Y : null;
        var viewportY = TargetViewportY()!.Value;
        Assert.True(link.Focusable);
        link.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        var back = context.Window.FindControl<Button>("ProjectBackButton")!;
        await UntilAsync(() => Task.FromResult(back.IsVisible && back.IsFocused && ListOptionsIdle(context.Window) && !context.Vm.IsBusy &&
            (list.SelectedItem as TaskListEntryViewModel)?.Task?.Task.Id == target),
            () => $"Jump from {context.Vm.SelectedNavigation?.Title} to {context.Vm.SelectedProject?.Title}; " +
                $"target {target}, detail {context.Vm.SelectedTask?.Task.Id}, row {(list.SelectedItem as TaskListEntryViewModel)?.Task?.Task.Id}, " +
                $"Back {back.IsVisible}, status {context.Vm.StatusMessage}");
        Assert.Equal(target, context.Vm.SelectedTask?.Task.Id);
        Assert.Equal("project", context.Vm.SelectedProject?.Project.Id);
        Assert.Same(projectsNav, navigation.SelectedItem);
        Assert.Same(context.Vm.SelectedProject, projects.SelectedItem);
        Assert.Empty(context.Vm.SearchText);
        Assert.Equal(0, context.Vm.PriorityFilterIndex);
        Assert.Equal("unmatched project", context.Vm.ProjectSearchText);

        back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UntilAsync(() => Task.FromResult(!back.IsVisible && ListOptionsIdle(context.Window) && !context.Vm.IsBusy &&
            (list.SelectedItem as TaskListEntryViewModel)?.Task?.Task.Id == original.Id &&
            TargetViewportY() is { } y && Math.Abs(y - viewportY) < 1),
            () => $"Back to {context.Vm.SelectedNavigation?.Title}; detail {context.Vm.SelectedTask?.Task.Id}, " +
                $"row {(list.SelectedItem as TaskListEntryViewModel)?.Task?.Task.Id}, viewport Y {TargetViewportY()} vs. {viewportY}, status {context.Vm.StatusMessage}");
        Assert.Same(source, context.Vm.SelectedNavigation);
        Assert.Same(source, navigation.SelectedItem);
        Assert.Same(originalProjectRow, projects.SelectedItem);
        Assert.Equal(source.PageTitle, context.Vm.PageTitle);
        Assert.Equal(original.Id, context.Vm.SelectedTask?.Task.Id);
        Assert.Equal("Control test", context.Vm.SearchText);
        Assert.Equal(1, context.Vm.PriorityFilterIndex);
        Assert.Equal(0, context.Vm.GroupIndex);
        Assert.InRange(TargetViewportY()!.Value, viewportY - 1, viewportY + 1);
        Assert.Empty(context.Vm.ProjectItems);

        context.Window.UpdateLayout();
        var row = VisibleProjectLink().FindAncestorOfType<ListBoxItem>()!;
        var position = row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), context.Window)!.Value;
        var openedMenu = false;
        list.AddHandler(InputElement.ContextRequestedEvent, (_, args) => openedMenu = args.Handled, handledEventsToo: true);
        context.Window.MouseDown(position, MouseButton.Right);
        context.Window.MouseUp(position, MouseButton.Right);
        await Until(() => openedMenu);
        Assert.Equal(original.Id, context.Vm.SelectedTask?.Task.Id);
    });

    [Fact]
    public Task Changing_list_shows_the_new_tasks_in_the_rows_already_on_screen() => Run(async context =>
    {
        var vm = context.Vm;
        var original = (await context.Store.GetTaskAsync("task-0"))!;
        for (var i = 1; i <= 6; i++)
            await context.Store.UpsertTaskAsync(original with { Id = $"waiting-{i}", Title = $"Waiting {i}", Status = TaskItemStatus.Waiting });
        await vm.SelectNavigationAsync(vm.NavigationItems.Single(item => item.Kind == TaskListKind.NextActions));
        var list = context.Window.FindControl<TaskListBox>("TaskList")!;
        context.Window.UpdateLayout();
        list.Selection.Select(0);
        list.Selection.Select(1);
        await Until(() => list.SelectedTaskCount == 2);
        SelectableTextBlock Title(Control row) =>
            row.GetVisualDescendants().OfType<SelectableTextBlock>().Single(text => text.Classes.Contains("task-title"));
        var before = list.GetRealizedContainers().Select(Title).ToArray();

        await vm.SelectNavigationAsync(vm.NavigationItems.Single(item => item.Kind == TaskListKind.Waiting));
        context.Window.UpdateLayout();

        // Building rows is the slow part of a change of list, so the ones on screen are kept and bound again.
        var after = list.GetRealizedContainers().ToArray();
        Assert.Equal(6, after.Length);
        Assert.All(before, title => Assert.Contains(title, after.Select(Title)));
        Assert.Equal(Enumerable.Range(1, 6).Select(i => $"Waiting {i}"), after
            .OrderBy(row => list.IndexFromContainer(row)).Select(row => Title(row).Text));
        Assert.Equal(0, list.SelectedTaskCount);
        Assert.All(after, row => Assert.False(((ListBoxItem)row).IsSelected));
        Assert.All(after, row => Assert.StartsWith("Waiting ", AutomationProperties.GetName(row)));

        // Grouped, a row that showed a task can show a heading and back.
        vm.GroupIndex = 1;
        await vm.ApplyListOptionsAsync();
        await vm.SelectNavigationAsync(vm.NavigationItems.Single(item => item.Kind == TaskListKind.NextActions));
        context.Window.UpdateLayout();
        var first = list.GetRealizedContainers().OrderBy(row => list.IndexFromContainer(row)).First();
        var entry = Assert.IsType<TaskListEntryViewModel>(first.DataContext);
        Assert.Equal(vm.TaskEntries[0], entry);
        Assert.Equal(entry.IsHeader, first.GetVisualDescendants().OfType<Button>().Single(button => button.Classes.Contains("group-heading")).IsVisible);
        Assert.Equal(entry.IsTask, first.GetVisualDescendants().OfType<Border>().Single(border => border.Classes.Contains("task-row")).IsVisible);
    });

    [Fact]
    public Task Another_list_opens_at_the_top_and_a_refresh_keeps_the_place() => Run(async context =>
    {
        var vm = context.Vm;
        var original = (await context.Store.GetTaskAsync("task-0"))!;
        for (var i = 1; i <= 40; i++)
        {
            await context.Store.UpsertTaskAsync(original with { Id = $"next-{i:D2}", Title = $"Next {i:D2}" });
            await context.Store.UpsertTaskAsync(original with { Id = $"waiting-{i:D2}", Title = $"Waiting {i:D2}", Status = TaskItemStatus.Waiting });
        }
        await vm.SelectNavigationAsync(vm.NavigationItems.Single(item => item.Kind == TaskListKind.NextActions));
        var list = context.Window.FindControl<TaskListBox>("TaskList")!;
        context.Window.UpdateLayout();
        var scroll = Assert.IsType<ScrollViewer>(list.Scroll);
        scroll.Offset = new Vector(0, 400);
        context.Window.UpdateLayout();

        await vm.ApplySearchAsync();
        context.Window.UpdateLayout();
        Assert.Equal(400, scroll.Offset.Y, precision: 1);

        await vm.SelectNavigationAsync(vm.NavigationItems.Single(item => item.Kind == TaskListKind.Waiting));
        context.Window.UpdateLayout();
        Assert.Equal(0, scroll.Offset.Y);

        // A task left open in a list is brought into view when that list opens again.
        var target = vm.TaskEntries.Single(entry => entry.Task?.Task.Id == "waiting-35");
        list.SelectedItem = target;
        await Until(() => vm.SelectedTask?.Task.Id == "waiting-35" && !vm.IsBusy);
        await vm.SelectNavigationAsync(vm.NavigationItems.Single(item => item.Kind == TaskListKind.NextActions));
        await vm.SelectNavigationAsync(vm.NavigationItems.Single(item => item.Kind == TaskListKind.Waiting));
        await Until(() => vm.SelectedTask?.Task.Id == "waiting-35" && !vm.IsBusy);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        context.Window.UpdateLayout();
        var row = list.ContainerFromItem(vm.TaskEntries.Single(entry => entry.Task?.Task.Id == "waiting-35"));
        Assert.NotNull(row);
        // Its row is highlighted again, and nothing else is.
        Assert.True(((ListBoxItem)row!).IsSelected);
        Assert.Equal(1, list.SelectedTaskCount);
        Assert.Equal("waiting-35", vm.SelectedTask?.Task.Id);
        var top = row!.TranslatePoint(default, scroll)!.Value.Y;
        Assert.InRange(top, 0, scroll.Viewport.Height - row.Bounds.Height);
    });

    [Fact]
    public Task Project_back_keeps_the_viewport_in_a_grouped_filtered_list() => Run(async context =>
    {
        var vm = context.Vm;
        var original = (await context.Store.GetTaskAsync("task-0"))!;
        for (var i = 1; i <= 35; i++)
        {
            await context.Store.UpsertTaskAsync(original with
            {
                Id = $"trial-{i:D2}",
                Title = $"Trial {i:D2}",
                Labels = i % 5 == 0 ? [] : original.Labels,
            });
        }

        await vm.SelectNavigationAsync(vm.NavigationItems.Single(item => item.Kind == TaskListKind.NextActions));
        vm.SortIndex = 3;
        vm.GroupIndex = 4;
        vm.PriorityFilterIndex = 1;
        vm.SelectedLabelFilter = vm.LabelFilterOptions.Single(option => option.LabelId is not null);
        await vm.ApplyListOptionsAsync();

        var list = context.Window.FindControl<ListBox>("TaskList")!;
        var target = vm.TaskEntries.Single(entry => entry.Task?.Task.Id == "trial-22");
        list.SelectedItem = target;
        await Until(() => vm.SelectedTask?.Task.Id == "trial-22");
        context.Window.UpdateLayout();
        var scroll = Assert.IsType<ScrollViewer>(list.Scroll);
        list.ScrollIntoView(target);
        context.Window.UpdateLayout();
        scroll.Offset -= new Vector(0, 10);
        context.Window.UpdateLayout();

        (string? Id, double Y) FirstFullyVisibleTask() => list.GetRealizedContainers()
            .Select(row => (Row: row, Y: row.TranslatePoint(default, scroll)?.Y ?? -1))
            .Where(row => row.Row.DataContext is TaskListEntryViewModel { IsTask: true } &&
                row.Y >= 0 && row.Y + row.Row.Bounds.Height <= scroll.Viewport.Height)
            .OrderBy(row => row.Y)
            .Select(row => (((TaskListEntryViewModel)row.Row.DataContext!).Task!.Task.Id, row.Y))
            .First();

        var before = FirstFullyVisibleTask();
        var link = list.ContainerFromItem(target)!.GetVisualDescendants().OfType<Button>()
            .Single(button => AutomationProperties.GetName(button) == "Go to project Release");
        link.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var back = context.Window.FindControl<Button>("ProjectBackButton")!;
        await Until(() => back.IsFocused && !vm.IsBusy);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        list.SelectedItem = vm.TaskEntries.Single(entry => entry.Task?.Task.Id == "trial-16");
        await UntilAsync(() => Task.FromResult(vm.SelectedTask?.Task.Id == "trial-16" && !vm.IsBusy),
            () => $"Project row {(list.SelectedItem as TaskListEntryViewModel)?.Task?.Task.Id}, " +
                $"editor {vm.SelectedTask?.Task.Id}, busy {vm.IsBusy}, status {vm.StatusMessage}");
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

        back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => !back.IsVisible && !vm.IsBusy);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        context.Window.UpdateLayout();

        Assert.Equal("trial-22", vm.SelectedTask?.Task.Id);
        var after = FirstFullyVisibleTask();
        Assert.Equal(before.Id, after.Id);
        Assert.Equal(before.Y, after.Y, precision: 2);
    });

    [Fact]
    public Task Detail_project_link_is_available_only_for_open_tasks_with_projects() => Run(async context =>
    {
        var existing = (await context.Store.GetTaskAsync("task-0"))!;
        await context.Store.UpsertTaskAsync(existing with { Id = "no-project", ProjectId = null });
        await context.Store.UpsertTaskAsync(existing with { Id = "completed", CompletionState = TaskCompletionState.Completed });
        await context.Vm.ApplySearchAsync();

        var list = context.Window.FindControl<ListBox>("TaskList")!;
        var link = context.Window.FindEditorControl<Button>("DetailGoToProjectButton")!;
        async Task Select(string id)
        {
            list.SelectedItem = context.Vm.TaskEntries.Single(item => item.Task?.Task.Id == id);
            await Until(() => context.Vm.SelectedTask?.Task.Id == id);
        }

        await Select("no-project");
        Assert.False(link.IsVisible);
        Assert.False(context.Vm.SelectedTask!.ShowProjectLink);
        await Select(existing.Id);
        Assert.True(link.IsVisible);
        Assert.True(link.Focusable);
        Assert.Equal("Go to project Release", AutomationProperties.GetName(link));
        link.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var back = context.Window.FindControl<Button>("ProjectBackButton")!;
        await Until(() => back.IsFocused && !context.Vm.IsBusy);
        Assert.Equal(existing.Id, context.Vm.SelectedTask?.Task.Id);

        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Completed));
        await Select("completed");
        Assert.False(link.IsVisible);
        Assert.False(context.Vm.SelectedTask!.ShowProjectLink);
        Assert.False(context.Vm.CanReturnFromProject);
    });

    [Fact]
    public Task Calendar_day_switch_keeps_list_available_and_opens_the_today_panel_on_request() => Run(async context =>
    {
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Calendar));
        var dayView = context.Window.FindControl<Control>("CalendarDayView")!;
        var filterGrid = context.Window.FindControl<Control>("TaskFilterGrid")!;
        var taskList = context.Window.FindControl<Control>("TaskListContent")!;
        Assert.True(context.Window.FindControl<Control>("CalendarListViewButton")!.IsVisible);
        Assert.False(dayView.IsVisible);

        context.Window.FindControl<Control>("CalendarDayViewButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => context.Vm.IsCalendarDayView);
        Assert.True(dayView.IsVisible);
        Assert.False(filterGrid.IsVisible);
        Assert.False(taskList.IsVisible);
        Assert.False(context.Vm.CalendarDay.IsTodayPanelOpen);

        context.Window.UpdateLayout();
        var todayButton = Assert.Single(dayView.GetVisualDescendants().OfType<Button>(),
            button => AutomationProperties.GetName(button) == "Go to today");
        Assert.Equal("Go to today", AutomationProperties.GetName(todayButton));
        Assert.Equal("Go to today", ToolTip.GetTip(todayButton));

        var todayPanelButton = context.Window.FindControl<Control>("CalendarTodayPanelButton")!;
        Assert.Equal("Today's tasks", AutomationProperties.GetName(todayPanelButton));
        Assert.Equal("Today's tasks", ToolTip.GetTip(todayPanelButton));
        todayPanelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.True(context.Vm.CalendarDay.IsTodayPanelOpen);
        Assert.Contains(dayView.GetVisualDescendants().OfType<TextBlock>(),
            text => text.IsVisible && text.Text == "Today's tasks");
        context.Window.FindControl<Control>("CalendarListViewButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.False(context.Vm.IsCalendarDayView);
        Assert.True(filterGrid.IsVisible);
        Assert.True(taskList.IsVisible);
        Assert.False(dayView.IsVisible);
    });

    [Fact]
    public Task Calendar_day_header_uses_block_subtitle_without_changing_the_filtered_list_count() => Run(async context =>
    {
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Calendar));
        context.Vm.SearchText = "yesterday-only-filter";
        await context.Vm.ApplySearchAsync();
        var listSubtitle = context.Vm.PageSubtitle;

        context.Vm.SetCalendarDayView(true);

        Assert.Equal("Scheduled time blocks", context.Vm.PageSubtitle);
        context.Vm.SetCalendarDayView(false);
        Assert.Equal(listSubtitle, context.Vm.PageSubtitle);
    });

    [Fact]
    public Task Calendar_day_and_today_panel_include_tasks_from_all_spaces() => Run(async context =>
    {
        var existing = (await context.Store.GetTaskAsync("task-0"))!;
        await context.Vm.CreateSpaceAsync("Calendar second space");
        var secondSpaceId = context.Vm.SpaceItems.Single(item => item.Title == "Calendar second space").SpaceId!;
        var now = DateTimeOffset.Now;
        var today = DateOnly.FromDateTime(now.LocalDateTime);
        var inDefaultSpace = existing with
        {
            Id = "calendar-default-space",
            Title = "Calendar default-space task",
            ProjectId = null,
            ParentId = null,
            PlannedOn = today,
            ScheduledStart = now.AddMinutes(15),
            ScheduledEnd = now.AddMinutes(45),
            CompletionState = TaskCompletionState.Open,
        };
        var inSecondSpace = inDefaultSpace with
        {
            Id = "calendar-second-space",
            Title = "Calendar second-space task",
            SpaceId = secondSpaceId,
        };
        await context.Store.UpsertTaskAsync(inDefaultSpace);
        await context.Store.UpsertTaskAsync(inSecondSpace);

        await context.Vm.SelectSpaceAsync(context.Vm.SpaceItems.Single(item => item.SpaceId is null));
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Calendar));
        context.Vm.SetCalendarDayView(true);

        Assert.Contains(context.Vm.Tasks, item => item.Task.Id == inDefaultSpace.Id);
        Assert.Contains(context.Vm.Tasks, item => item.Task.Id == inSecondSpace.Id);
        Assert.Contains(context.Vm.CalendarDay.Blocks, block => block.Task.Id == inDefaultSpace.Id);
        Assert.Contains(context.Vm.CalendarDay.Blocks, block => block.Task.Id == inSecondSpace.Id);
        Assert.Contains(context.Vm.CalendarDay.FilteredTodayTasks, item => item.Task.Id == inDefaultSpace.Id);
        Assert.Contains(context.Vm.CalendarDay.FilteredTodayTasks, item => item.Task.Id == inSecondSpace.Id);
    });

    [Fact]
    public Task Calendar_block_schedule_updates_and_removal_preserve_task_status_and_dates() => Run(async context =>
    {
        var existing = (await context.Store.GetTaskAsync("task-0"))!;
        var dayStart = DateTime.Today.AddHours(8);
        var initialStart = new DateTimeOffset(dayStart, TimeZoneInfo.Local.GetUtcOffset(dayStart));
        var task = existing with
        {
            Id = "calendar-schedule-edit-task",
            Title = "Calendar schedule edit",
            ProjectId = null,
            ParentId = null,
            PlannedOn = DateOnly.FromDateTime(DateTime.Today),
            ScheduledStart = initialStart,
            ScheduledEnd = initialStart.AddMinutes(60),
            DurationMinutes = 60,
            CompletionState = TaskCompletionState.Open,
            WorkflowStatus = TaskWorkflowStatus.Waiting,
        };
        await context.Store.UpsertTaskAsync(task);
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Calendar));
        var item = Assert.Single(context.Vm.CalendarDay.BlockPickerTasks, candidate => candidate.Task.Id == task.Id);
        var start = initialStart.AddHours(2);
        var end = start.AddMinutes(75);

        await context.Vm.SetCalendarTaskScheduleAsync(item, start, end);

        var scheduled = (await context.Store.GetTaskAsync(task.Id))!;
        Assert.Equal(start.ToUnixTimeMilliseconds(), scheduled.ScheduledStart!.Value.ToUnixTimeMilliseconds());
        Assert.Equal(end.ToUnixTimeMilliseconds(), scheduled.ScheduledEnd!.Value.ToUnixTimeMilliseconds());
        Assert.Equal(task.WorkflowStatus, scheduled.WorkflowStatus);
        Assert.Equal(task.CompletionState, scheduled.CompletionState);
        Assert.Equal(task.PlannedOn, scheduled.PlannedOn);
        Assert.Equal(75, scheduled.DurationMinutes);

        item = Assert.Single(context.Vm.CalendarDay.BlockPickerTasks, candidate => candidate.Task.Id == task.Id);
        await context.Vm.SetCalendarTaskScheduleAsync(item, start.AddHours(1), null);

        var startOnly = (await context.Store.GetTaskAsync(task.Id))!;
        Assert.Equal(start.AddHours(1).ToUnixTimeMilliseconds(), startOnly.ScheduledStart!.Value.ToUnixTimeMilliseconds());
        Assert.Null(startOnly.ScheduledEnd);
        Assert.Null(startOnly.DurationMinutes);
        Assert.Equal(task.PlannedOn, startOnly.PlannedOn);

        item = Assert.Single(context.Vm.CalendarDay.BlockPickerTasks, candidate => candidate.Task.Id == task.Id);
        await context.Vm.SetCalendarTaskScheduleAsync(item, null, null);

        var removed = (await context.Store.GetTaskAsync(task.Id))!;
        Assert.Null(removed.ScheduledStart);
        Assert.Null(removed.ScheduledEnd);
        Assert.Null(removed.DurationMinutes);
        Assert.Equal(task.WorkflowStatus, removed.WorkflowStatus);
        Assert.Equal(task.CompletionState, removed.CompletionState);
        Assert.Equal(task.PlannedOn, removed.PlannedOn);
    });

    [Fact]
    public Task Rejected_detail_draft_blocks_calendar_schedule_reload() => Run(async context =>
    {
        var existing = (await context.Store.GetTaskAsync("task-0"))!;
        var task = existing with
        {
            Id = "calendar-invalid-detail-draft",
            Title = "Stored title",
            Notes = "Stored notes",
            PlannedOn = DateOnly.FromDateTime(DateTime.Today),
            DeadlineOn = DateOnly.FromDateTime(DateTime.Today.AddDays(5)),
            ScheduledStart = null,
            ScheduledEnd = null,
        };
        await context.Store.UpsertTaskAsync(task);
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Calendar));
        var item = Assert.Single(context.Vm.CalendarDay.BlockPickerTasks, candidate => candidate.Task.Id == task.Id);
        await context.Vm.SelectTaskAsync(item);
        var draftDate = DateTimeOffset.Now.AddDays(2);
        var draftDeadline = DateTimeOffset.Now.AddDays(8);
        context.Vm.DetailNotes = "Uncommitted notes";
        context.Vm.DetailDate = draftDate;
        context.Vm.DetailDeadline = draftDeadline;
        context.Vm.DetailTitle = "   ";

        Assert.False(await context.Vm.SaveSelectedAsync());

        await context.Vm.SetCalendarTaskScheduleAsync(item, DateTimeOffset.Now.AddHours(2), DateTimeOffset.Now.AddHours(3));

        var persisted = (await context.Store.GetTaskAsync(task.Id))!;
        Assert.Null(persisted.ScheduledStart);
        Assert.Null(persisted.ScheduledEnd);
        Assert.Equal(task.Title, persisted.Title);
        Assert.Equal(task.Notes, persisted.Notes);
        Assert.Equal(task.PlannedOn, persisted.PlannedOn);
        Assert.Equal(task.DeadlineOn, persisted.DeadlineOn);
        Assert.Equal("   ", context.Vm.DetailTitle);
        Assert.Equal("Uncommitted notes", context.Vm.DetailNotes);
        Assert.Equal(draftDate, context.Vm.DetailDate);
        Assert.Equal(draftDeadline, context.Vm.DetailDeadline);
    });

    [Theory]
    [InlineData(520d)]
    [InlineData(640d)]
    public Task Calendar_add_block_button_opens_bounded_picker(double height) => Run(async context =>
    {
        var existing = (await context.Store.GetTaskAsync("task-0"))!;
        var task = existing with
        {
            Id = "calendar-picker-layout-task",
            Title = "Calendar picker layout",
            ProjectId = null,
            ParentId = null,
            ScheduledStart = null,
            ScheduledEnd = null,
            CompletionState = TaskCompletionState.Open,
        };
        await context.Store.UpsertTaskAsync(task);
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Calendar));
        context.Window.FindControl<Control>("CalendarDayViewButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => context.Vm.IsCalendarDayView);
        context.Window.UpdateLayout();
        var dayView = context.Window.FindControl<CalendarDayView>("CalendarDayView")!;
        var addButton = dayView.FindControl<Button>("CalendarAddBlockButton")!;
        Assert.True(addButton.IsVisible);
        Assert.Equal("Add a time block", AutomationProperties.GetName(addButton));
        addButton.Focus();
        addButton.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });

        await Until(() => context.Window.OwnedWindows.OfType<CalendarBlockPickerWindow>().Any());
        var dialog = context.Window.OwnedWindows.OfType<CalendarBlockPickerWindow>().Single();
        dialog.Height = height;
        dialog.Width = 520;
        dialog.UpdateLayout();

        var taskList = dialog.FindControl<ListBox>("TaskList")!;
        var taskPickerGrid = dialog.FindControl<Grid>("TaskPickerGrid")!;
        var duration = dialog.FindControl<NumericUpDown>("DurationPicker")!;
        Assert.Equal(60m, duration.Value);
        Assert.True(taskList.Bounds.Height > 0);
        Assert.True(taskList.Bounds.Bottom <= taskPickerGrid.Bounds.Height + 1);
        Assert.Contains(task.Title, ((CalendarBlockPickerViewModel)dialog.DataContext!).FilteredTasks.Select(item => item.Title));

        dialog.Close();
    });

    [Fact]
    public Task Calendar_picker_request_guard_is_shared_until_the_handler_finishes() => Run(async _ =>
    {
        var calendarDay = new CalendarDayViewModel(TimeZoneInfo.Utc);
        var now = new DateTimeOffset(2026, 2, 3, 11, 15, 20, TimeSpan.Zero);
        var selectedDay = DateOnly.FromDateTime(now.UtcDateTime);
        calendarDay.SetNow(now);
        calendarDay.SetSelectedDate(selectedDay);
        var dayView = new CalendarDayView { DataContext = calendarDay };
        var window = new Window { Width = 1440, Height = 900, Content = dayView };
        window.Show();
        window.UpdateLayout();
        try
        {
            var firstRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var requestedStarts = new List<DateTimeOffset>();
            dayView.BlockPickerRequested += start =>
            {
                requestedStarts.Add(start);
                return requestedStarts.Count == 1 ? firstRequest.Task : Task.CompletedTask;
            };

            dayView.FindControl<Button>("CalendarAddBlockButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => requestedStarts.Count == 1);
            Assert.Equal(new DateTimeOffset(selectedDay.ToDateTime(new TimeOnly(11, 15)), TimeSpan.Zero), requestedStarts[0]);

            var timeline = dayView.FindControl<Canvas>("TimelineCanvas")!;
            var pointer = new Pointer(70, PointerType.Mouse, isPrimary: true);
            var clickTop = (10 * 60 + 37) * CalendarDayViewModel.HourHeight / 60;
            Point GetClickPoint() => timeline.TranslatePoint(new Point(30, clickTop), window)!.Value;
            RaisePointerPressed(timeline, window, pointer, GetClickPoint());
            Assert.Single(requestedStarts);

            firstRequest.SetResult();
            await UntilAsync(() =>
            {
                if (requestedStarts.Count == 1) RaisePointerPressed(timeline, window, pointer, GetClickPoint());
                return Task.FromResult(requestedStarts.Count == 2);
            });
            Assert.Equal(new DateTimeOffset(selectedDay.ToDateTime(new TimeOnly(10, 30)), TimeSpan.Zero), requestedStarts[1]);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task Calendar_picker_request_reports_handler_failures_and_resets_guard() => Run(async _ =>
    {
        var dayView = new CalendarDayView { DataContext = new CalendarDayViewModel() };
        var window = new Window { Width = 1440, Height = 900, Content = dayView };
        window.Show();
        window.UpdateLayout();
        try
        {
            var requestCount = 0;
            var reportedExceptions = new List<Exception>();
            dayView.BlockPickerRequested += async _ =>
            {
                requestCount++;
                await Task.Yield();
                if (requestCount == 1) throw new InvalidOperationException("picker failed");
            };
            dayView.BlockPickerRequestFailed += reportedExceptions.Add;

            var addButton = dayView.FindControl<Button>("CalendarAddBlockButton")!;
            addButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => reportedExceptions.Count == 1);
            Assert.Equal("picker failed", reportedExceptions[0].Message);

            addButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => requestCount == 2);
            Assert.Single(reportedExceptions);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task Calendar_picker_warns_before_replacing_an_existing_interval() => Run(async context =>
    {
        var existing = (await context.Store.GetTaskAsync("task-0"))!;
        var start = DateTimeOffset.Now.AddHours(2);
        var task = existing with
        {
            Id = "calendar-picker-replacement-task",
            Title = "Already scheduled picker task",
            ProjectId = null,
            ParentId = null,
            ScheduledStart = start,
            ScheduledEnd = start.AddHours(1),
            WorkflowStatus = TaskWorkflowStatus.Next,
            CompletionState = TaskCompletionState.Open,
        };
        await context.Store.UpsertTaskAsync(task);
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Calendar));
        context.Window.FindControl<Control>("CalendarDayViewButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => context.Vm.IsCalendarDayView);
        context.Window.FindControl<CalendarDayView>("CalendarDayView")!.FindControl<Button>("CalendarAddBlockButton")!
            .RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });

        await Until(() => context.Window.OwnedWindows.OfType<CalendarBlockPickerWindow>().Any());
        var dialog = context.Window.OwnedWindows.OfType<CalendarBlockPickerWindow>().Single();
        var picker = (CalendarBlockPickerViewModel)dialog.DataContext!;
        Assert.Contains(picker.FilteredTasks, item => item.Task.Id == task.Id);
        dialog.FindControl<ListBox>("TaskList")!.SelectedItem = Assert.Single(picker.FilteredTasks, item => item.Task.Id == task.Id);
        dialog.UpdateLayout();

        Assert.Contains("Existing interval:", dialog.FindControl<TextBlock>("ExistingScheduleText")!.Text);
        Assert.Contains("will replace that interval", dialog.FindControl<TextBlock>("ReplacementNoticeText")!.Text);
        Assert.Equal("Replace scheduled interval", dialog.FindControl<Button>("AddBlockButton")!.Content);
        Assert.True(dialog.FindControl<Button>("AddBlockButton")!.IsEnabled);
        dialog.Close();
    });

    [Fact]
    public Task Calendar_timeline_blocks_remain_hit_testable_for_short_block_tooltips() => Run(async context =>
    {
        var existing = (await context.Store.GetTaskAsync("task-0"))!;
        var start = DateTimeOffset.Now.AddMinutes(15);
        var task = existing with
        {
            Id = "calendar-tooltip-task",
            Title = "Calendar tooltip task",
            ParentId = null,
            PlannedOn = DateOnly.FromDateTime(start.LocalDateTime),
            ScheduledStart = start,
            ScheduledEnd = start.AddMinutes(15),
        };
        await context.Store.UpsertTaskAsync(task);
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Calendar));
        context.Vm.SetCalendarDayView(true);
        context.Window.UpdateLayout();

        var dayView = context.Window.FindControl<Control>("CalendarDayView")!;
        var block = Assert.Single(dayView.GetVisualDescendants().OfType<Border>(),
            child => ToolTip.GetTip(child) is string tip && tip.Contains(task.Title, StringComparison.Ordinal));
        var canvas = block.GetVisualAncestors().OfType<Canvas>().First();
        Assert.True(canvas.IsHitTestVisible);
        Assert.Contains(start.ToLocalTime().ToString("HH:mm"), Assert.IsType<string>(ToolTip.GetTip(block)));
    });

    [Fact]
    public Task Calendar_end_of_day_resize_handle_stays_inside_the_timeline() => Run(async context =>
    {
        var existing = (await context.Store.GetTaskAsync("task-0"))!;
        var day = new DateOnly(2026, 6, 17);
        var startLocal = day.ToDateTime(new TimeOnly(23, 45));
        var endLocal = day.AddDays(1).ToDateTime(TimeOnly.MinValue);
        var start = new DateTimeOffset(startLocal, TimeZoneInfo.Local.GetUtcOffset(startLocal));
        var end = new DateTimeOffset(endLocal, TimeZoneInfo.Local.GetUtcOffset(endLocal));
        var task = existing with
        {
            Id = "calendar-end-of-day-resize-task",
            Title = "Calendar end of day resize task",
            ParentId = null,
            PlannedOn = day,
            ScheduledStart = start,
            ScheduledEnd = end,
        };
        await context.Store.UpsertTaskAsync(task);
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Calendar));
        context.Vm.CalendarDay.SetSelectedDate(day);
        context.Vm.SetCalendarDayView(true);
        context.Window.UpdateLayout();

        var dayView = context.Window.FindControl<CalendarDayView>("CalendarDayView")!;
        var canvas = dayView.FindControl<Canvas>("TimelineCanvas")!;
        var block = Assert.Single(dayView.GetVisualDescendants().OfType<Border>(), border =>
            border.DataContext is CalendarDayBlockViewModel blockViewModel && blockViewModel.Task.Id == task.Id &&
            ToolTip.GetTip(border) is string tip && tip.Contains(task.Title, StringComparison.Ordinal));
        var blockViewModel = (CalendarDayBlockViewModel)block.DataContext!;
        var resizeHandle = Assert.Single(block.GetVisualDescendants().OfType<Border>(), border =>
            border.Classes.Contains("calendar-block-resize-handle"));

        Assert.True(blockViewModel.CanResizeEnd);
        Assert.Equal(16, block.Bounds.Height);
        Assert.True(resizeHandle.IsVisible);
        Assert.True(resizeHandle.Bounds.Height > 0);
        Assert.True(Canvas.GetTop(block) + block.Bounds.Height <= canvas.Bounds.Height + 1);
    });

    [Fact]
    public Task Calendar_short_end_of_day_block_hit_tests_its_rendered_grip_and_body() => Run(async context =>
    {
        var existing = (await context.Store.GetTaskAsync("task-0"))!;
        var day = new DateOnly(2026, 6, 17);
        var startLocal = day.ToDateTime(new TimeOnly(23, 50));
        var endLocal = day.AddDays(1).ToDateTime(TimeOnly.MinValue);
        var start = new DateTimeOffset(startLocal, TimeZoneInfo.Local.GetUtcOffset(startLocal));
        var end = new DateTimeOffset(endLocal, TimeZoneInfo.Local.GetUtcOffset(endLocal));
        var task = existing with
        {
            Id = "calendar-short-end-of-day-resize-task",
            Title = "Calendar short end of day resize task",
            ParentId = null,
            PlannedOn = day,
            ScheduledStart = start,
            ScheduledEnd = end,
        };
        await context.Store.UpsertTaskAsync(task);
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Calendar));
        context.Vm.CalendarDay.SetSelectedDate(day);
        context.Vm.SetCalendarDayView(true);
        context.Window.UpdateLayout();

        var dayView = context.Window.FindControl<CalendarDayView>("CalendarDayView")!;
        Border FindBlock() => Assert.Single(dayView.GetVisualDescendants().OfType<Border>(), border =>
            border.Classes.Contains("calendar-day-block") &&
            border.DataContext is CalendarDayBlockViewModel block && block.Task.Id == task.Id);
        var block = FindBlock();
        var resizeHandle = Assert.Single(block.GetVisualDescendants().OfType<Border>(), border =>
            border.Classes.Contains("calendar-block-resize-handle"));
        var resizeHandleOrigin = resizeHandle.TranslatePoint(default, block)!.Value;
        Assert.True(block.Bounds.Height < 12);
        Assert.True(resizeHandle.IsVisible);
        Assert.InRange(resizeHandleOrigin.Y, 0, block.Bounds.Height);
        Assert.True(resizeHandleOrigin.Y + resizeHandle.Bounds.Height <= block.Bounds.Height);
        var resizeGesture = typeof(CalendarDayView).GetField(
            "_resizeGesture", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var pointer = new Pointer(2, PointerType.Mouse, isPrimary: true);

        void AssertResizeGestureAt(Point localPosition, bool expected)
        {
            var point = block.TranslatePoint(localPosition, context.Window)!.Value;
            var pressed = RaisePointerPressed(block, context.Window, pointer, point);
            Assert.True(pressed.Handled);
            Assert.Equal(expected, resizeGesture.GetValue(dayView));
            RaisePointerCaptureLost(block, pointer);
        }

        var gripPoint = new Point(
            resizeHandleOrigin.X + resizeHandle.Bounds.Width / 2,
            resizeHandleOrigin.Y + resizeHandle.Bounds.Height / 2);
        AssertResizeGestureAt(gripPoint, expected: true);
        AssertResizeGestureAt(new Point(block.Bounds.Width / 2, resizeHandleOrigin.Y / 2), expected: false);
        AssertResizeGestureAt(new Point(resizeHandleOrigin.X / 2, gripPoint.Y), expected: false);
    });

    private static async Task WaitForCalendarSearchDebounceAsync(Context context)
    {
        var searchTimer = (DispatcherTimer)context.Window.GetType().GetField(
            "_taskSearchTimer",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(context.Window)!;
        await Task.Delay(searchTimer.Interval + TimeSpan.FromMilliseconds(50));
        await UntilAsync(() => Task.FromResult(!searchTimer.IsEnabled && !context.Vm.IsBusy));
        Dispatcher.UIThread.RunJobs();
        context.Window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        var dayView = context.Window.FindControl<CalendarDayView>("CalendarDayView")!;
        Assert.False(searchTimer.IsEnabled);
        Assert.False(context.Vm.IsBusy);
        Assert.False((bool)typeof(CalendarDayView).GetField(
            "_timelineRenderQueued",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(dayView)!);
        Assert.False((bool)typeof(CalendarDayView).GetField(
            "_clockVisualUpdateQueued",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(dayView)!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Calendar_minute_refresh_does_not_cancel_an_active_block_gesture(bool resize) => Run(async context =>
    {
        var existing = (await context.Store.GetTaskAsync("task-0"))!;
        var day = DateOnly.FromDateTime(DateTime.Today);
        var startLocal = day.ToDateTime(new TimeOnly(11, 30));
        var endLocal = day.ToDateTime(new TimeOnly(13, 0));
        var start = new DateTimeOffset(startLocal, TimeZoneInfo.Local.GetUtcOffset(startLocal));
        var end = new DateTimeOffset(endLocal, TimeZoneInfo.Local.GetUtcOffset(endLocal));
        var task = existing with
        {
            Id = "calendar-minute-refresh-gesture-task",
            Title = "Calendar minute refresh gesture task",
            ParentId = null,
            PlannedOn = day,
            ScheduledStart = start,
            ScheduledEnd = end,
        };
        await context.Store.UpsertTaskAsync(task);
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Calendar));
        context.Vm.CalendarDay.SetSelectedDate(day);
        context.Vm.SetCalendarDayView(true);
        await Task.Delay(50);
        Dispatcher.UIThread.RunJobs();
        context.Window.UpdateLayout();
        context.Vm.DismissStatusMessage();
        context.Window.UpdateLayout();
        await WaitForCalendarSearchDebounceAsync(context);

        var dayView = context.Window.FindControl<CalendarDayView>("CalendarDayView")!;
        var scrollViewer = dayView.FindControl<ScrollViewer>("TimelineScrollViewer")!;
        var canvas = dayView.FindControl<Canvas>("TimelineCanvas")!;
        var statusOverlay = context.Window.FindControl<Border>("StatusOverlay")!;
        var block = Assert.Single(dayView.GetVisualDescendants().OfType<Border>(), border =>
            border.Classes.Contains("calendar-day-block") &&
            border.DataContext is CalendarDayBlockViewModel blockViewModel && blockViewModel.Task.Id == task.Id);
        block.BringIntoView();
        context.Window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        await UntilAsync(() => Task.FromResult(
            Canvas.GetTop(block) >= scrollViewer.Offset.Y &&
            Canvas.GetTop(block) + block.Bounds.Height <= scrollViewer.Offset.Y + scrollViewer.Viewport.Height),
            () => $"Block did not enter the viewport: top={Canvas.GetTop(block)}, height={block.Bounds.Height}, offset={scrollViewer.Offset.Y}, viewport={scrollViewer.Viewport}.");
        var pointer = new Pointer(3, PointerType.Mouse, isPrimary: true);
        var pressLocal = new Point(block.Bounds.Width / 2, resize ? block.Bounds.Height - 4 : block.Bounds.Height / 2);
        var pressPoint = block.TranslatePoint(pressLocal, context.Window)!.Value;
        var movedPoint = new Point(pressPoint.X, pressPoint.Y + 30);
        var startTop = Canvas.GetTop(block);
        var startHeight = block.Bounds.Height;
        var canvasOrigin = canvas.TranslatePoint(default, context.Window)!.Value;
        var viewport = scrollViewer.Viewport;
        var scrollOffset = scrollViewer.Offset;
        Assert.False(statusOverlay.IsVisible);
        var captureLostCount = 0;
        var activeBlockBorder = typeof(CalendarDayView).GetField(
            "_activeBlockBorder",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        block.PointerCaptureLost += (_, _) => captureLostCount++;

        Assert.True(RaisePointerPressed(block, context.Window, pointer, pressPoint).Handled);
        RaisePointerMoved(block, context.Window, pointer, movedPoint);
        context.Vm.CalendarDay.SetNow(context.Vm.CalendarDay.Now.AddMinutes(1));
        Dispatcher.UIThread.RunJobs();
        context.Window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        Assert.False(statusOverlay.IsVisible);
        Assert.Equal(viewport, scrollViewer.Viewport);
        Assert.Equal(scrollOffset, scrollViewer.Offset);
        Assert.Equal(canvasOrigin, canvas.TranslatePoint(default, context.Window)!.Value);
        Assert.Contains(block, canvas.Children);
        Assert.Equal(0, captureLostCount);
        Assert.Same(block, activeBlockBorder.GetValue(dayView));
        Assert.False((bool)typeof(CalendarDayView).GetField(
            "_clockVisualUpdateQueued",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(dayView)!);

        RaisePointerMoved(block, context.Window, pointer, movedPoint);
        if (resize)
        {
            Assert.Equal(startHeight + 32, block.Height, 3);
        }
        else
        {
            Assert.Equal(startTop + 32, Canvas.GetTop(block), 3);
        }
        RaisePointerReleasedAt(block, context.Window, pointer, movedPoint);
        Assert.Null(activeBlockBorder.GetValue(dayView));

        var expectedStart = resize ? start : start.AddMinutes(30);
        var expectedEnd = end.AddMinutes(30);
        TaskItem? lastSaved = null;
        await UntilAsync(async () =>
        {
            lastSaved = await context.Store.GetTaskAsync(task.Id);
            return lastSaved?.ScheduledStart?.ToUnixTimeMilliseconds() == expectedStart.ToUnixTimeMilliseconds() &&
                lastSaved.ScheduledEnd?.ToUnixTimeMilliseconds() == expectedEnd.ToUnixTimeMilliseconds();
        }, () => $"Expected {expectedStart:o}–{expectedEnd:o}, got {lastSaved?.ScheduledStart:o}–{lastSaved?.ScheduledEnd:o}; active={activeBlockBorder.GetValue(dayView) is not null}, attached={canvas.Children.Contains(block)}, captureLost={captureLostCount}, status={context.Vm.StatusMessage}.");
    });

    [Fact]
    public Task Calendar_viewport_resize_cancels_active_block_resize_without_saving() => Run(async context =>
    {
        var existing = (await context.Store.GetTaskAsync("task-0"))!;
        var day = DateOnly.FromDateTime(DateTime.Today);
        var startLocal = day.ToDateTime(new TimeOnly(22, 0));
        var start = new DateTimeOffset(startLocal, TimeZoneInfo.Local.GetUtcOffset(startLocal));
        var end = start.AddHours(1);
        var task = existing with
        {
            Id = "calendar-viewport-resize-task",
            Title = "Calendar viewport resize task",
            ParentId = null,
            PlannedOn = day,
            ScheduledStart = start,
            ScheduledEnd = end,
        };
        await context.Store.UpsertTaskAsync(task);
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Calendar));
        context.Vm.CalendarDay.SetSelectedDate(day);
        context.Vm.SetCalendarDayView(true);
        await Task.Delay(50);
        Dispatcher.UIThread.RunJobs();
        context.Window.UpdateLayout();

        var dayView = context.Window.FindControl<CalendarDayView>("CalendarDayView")!;
        var canvas = dayView.FindControl<Canvas>("TimelineCanvas")!;
        var scrollViewer = dayView.FindControl<ScrollViewer>("TimelineScrollViewer")!;
        scrollViewer.Offset = new Vector(0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);
        context.Window.UpdateLayout();

        var block = Assert.Single(dayView.GetVisualDescendants().OfType<Border>(), border =>
            border.Classes.Contains("calendar-day-block") &&
            border.DataContext is CalendarDayBlockViewModel blockViewModel && blockViewModel.Task.Id == task.Id);
        var pointer = new Pointer(6, PointerType.Mouse, isPrimary: true);
        var startHeight = block.Height;
        var pressPoint = block.TranslatePoint(
            new Point(block.Bounds.Width / 2, block.Bounds.Height - 4), context.Window)!.Value;
        var movedPoint = new Point(pressPoint.X, pressPoint.Y + 20);
        (DateTimeOffset? Start, DateTimeOffset? End)? requestedSchedule = null;
        var activeBorder = typeof(CalendarDayView).GetField(
            "_activeBlockBorder",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        dayView.BlockScheduleChangeRequested += (_, requestedStart, requestedEnd) =>
        {
            requestedSchedule = (requestedStart, requestedEnd);
            return Task.CompletedTask;
        };

        Assert.True(RaisePointerPressed(block, context.Window, pointer, pressPoint).Handled);
        RaisePointerMoved(block, context.Window, pointer, movedPoint);
        context.Window.UpdateLayout();
        Assert.True(block.Height > startHeight);

        var initialWidth = canvas.Bounds.Width;
        var initialViewportHeight = scrollViewer.Viewport.Height;
        var initialOffset = scrollViewer.Offset.Y;
        canvas.Width = initialWidth - 50;
        context.Window.Height += 100;
        context.Window.UpdateLayout();

        Assert.True(canvas.Bounds.Width < initialWidth);
        Assert.True(scrollViewer.Viewport.Height > initialViewportHeight);
        Assert.True(scrollViewer.Offset.Y < initialOffset);
        var activeGestureAfterReflow = activeBorder.GetValue(dayView);

        RaisePointerReleasedAt(block, context.Window, pointer, movedPoint);
        Dispatcher.UIThread.RunJobs();

        Assert.True(requestedSchedule is null, $"Unexpected schedule request after viewport resize: {requestedSchedule}");
        Assert.Null(activeGestureAfterReflow);
        var saved = await context.Store.GetTaskAsync(task.Id);
        Assert.Equal(start.ToUnixTimeMilliseconds(), saved?.ScheduledStart?.ToUnixTimeMilliseconds());
        Assert.Equal(end.ToUnixTimeMilliseconds(), saved?.ScheduledEnd?.ToUnixTimeMilliseconds());
    });

    [Fact]
    public Task Calendar_stationary_release_after_minute_refresh_keeps_action_flyout_open() => Run(async context =>
    {
        var existing = (await context.Store.GetTaskAsync("task-0"))!;
        var day = DateOnly.FromDateTime(DateTime.Today);
        var startLocal = day.ToDateTime(new TimeOnly(11, 30));
        var start = new DateTimeOffset(startLocal, TimeZoneInfo.Local.GetUtcOffset(startLocal));
        var end = start.AddMinutes(60);
        var task = existing with
        {
            Id = "calendar-stationary-refresh-flyout-task",
            Title = "Calendar stationary refresh flyout task",
            ParentId = null,
            PlannedOn = day,
            ScheduledStart = start,
            ScheduledEnd = end,
        };
        await context.Store.UpsertTaskAsync(task);
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Calendar));
        context.Vm.CalendarDay.SetSelectedDate(day);
        context.Vm.SetCalendarDayView(true);
        await Task.Delay(50);
        Dispatcher.UIThread.RunJobs();
        context.Window.UpdateLayout();
        context.Vm.CalendarDay.SetNow(end.AddMinutes(-2));
        Dispatcher.UIThread.RunJobs();
        context.Window.UpdateLayout();
        await WaitForCalendarSearchDebounceAsync(context);

        var dayView = context.Window.FindControl<CalendarDayView>("CalendarDayView")!;
        var canvas = dayView.FindControl<Canvas>("TimelineCanvas")!;
        var block = Assert.Single(dayView.GetVisualDescendants().OfType<Border>(), border =>
            border.Classes.Contains("calendar-day-block") &&
            border.DataContext is CalendarDayBlockViewModel blockViewModel && blockViewModel.Task.Id == task.Id);
        var pointer = new Pointer(5, PointerType.Mouse, isPrimary: true);
        var point = block.TranslatePoint(new Point(block.Bounds.Width / 2, block.Bounds.Height / 2), context.Window)!.Value;
        var activeBorder = typeof(CalendarDayView).GetField(
            "_activeBlockBorder",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var activeFlyout = typeof(CalendarDayView).GetField(
            "_activeBlockFlyout",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var nowLine = Assert.Single(canvas.Children.OfType<Border>(), border => border.Classes.Contains("calendar-now-rule"));
        var initialNowTop = Canvas.GetTop(nowLine);
        var state = Assert.Single(block.GetVisualDescendants().OfType<TextBlock>(), text =>
            text.Classes.Contains("calendar-block-state"));
        var captureLostCount = 0;
        var timelineSizeChangedCount = 0;
        block.PointerCaptureLost += (_, _) => captureLostCount++;
        canvas.SizeChanged += (_, _) => timelineSizeChangedCount++;
        Assert.Equal(1, block.Opacity);
        Assert.False(state.IsVisible);

        Assert.True(RaisePointerPressed(block, context.Window, pointer, point).Handled);
        context.Vm.CalendarDay.SetNow(end.AddMinutes(-1));
        Dispatcher.UIThread.RunJobs();
        context.Window.UpdateLayout();

        Assert.True(ReferenceEquals(block, activeBorder.GetValue(dayView)),
            $"Gesture canceled after {timelineSizeChangedCount} timeline size changes and {captureLostCount} capture losses; block attached={canvas.Children.Contains(block)}.");
        Assert.Equal(0, timelineSizeChangedCount);
        Assert.Equal(0, captureLostCount);
        Assert.Contains(block, canvas.Children);
        Assert.Same(nowLine, Assert.Single(canvas.Children.OfType<Border>(), border => border.Classes.Contains("calendar-now-rule")));
        Assert.True(Canvas.GetTop(nowLine) > initialNowTop);
        Assert.Equal(1, block.Opacity);
        Assert.False(state.IsVisible);

        RaisePointerReleasedAt(block, context.Window, pointer, point);
        Dispatcher.UIThread.RunJobs();
        context.Window.UpdateLayout();

        var flyout = Assert.IsType<Flyout>(activeFlyout.GetValue(dayView));
        Assert.True(flyout.IsOpen);
        Assert.Contains(block, canvas.Children);
        Assert.Same(nowLine, Assert.Single(canvas.Children.OfType<Border>(), border => border.Classes.Contains("calendar-now-rule")));
    });

    [Fact]
    public Task Calendar_clock_refresh_updates_block_state_in_place() => Run(async context =>
    {
        var existing = (await context.Store.GetTaskAsync("task-0"))!;
        var day = DateOnly.FromDateTime(DateTime.Today);
        var startLocal = day.ToDateTime(new TimeOnly(11, 30));
        var start = new DateTimeOffset(startLocal, TimeZoneInfo.Local.GetUtcOffset(startLocal));
        var end = start.AddMinutes(60);
        var task = existing with
        {
            Id = "calendar-clock-state-task",
            Title = "Calendar clock state task",
            ParentId = null,
            PlannedOn = day,
            ScheduledStart = start,
            ScheduledEnd = end,
        };
        await context.Store.UpsertTaskAsync(task);
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Calendar));
        context.Vm.CalendarDay.SetSelectedDate(day);
        context.Vm.SetCalendarDayView(true);
        await Task.Delay(50);
        Dispatcher.UIThread.RunJobs();
        context.Window.UpdateLayout();
        await WaitForCalendarSearchDebounceAsync(context);
        context.Vm.CalendarDay.SetNow(end.AddMinutes(-1));
        Dispatcher.UIThread.RunJobs();
        context.Window.UpdateLayout();

        var dayView = context.Window.FindControl<CalendarDayView>("CalendarDayView")!;
        var canvas = dayView.FindControl<Canvas>("TimelineCanvas")!;
        var block = Assert.Single(dayView.GetVisualDescendants().OfType<Border>(), border =>
            border.Classes.Contains("calendar-day-block") &&
            border.DataContext is CalendarDayBlockViewModel blockViewModel && blockViewModel.Task.Id == task.Id);
        var state = Assert.Single(block.GetVisualDescendants().OfType<TextBlock>(), text =>
            text.Classes.Contains("calendar-block-state"));
        var nowLine = Assert.Single(canvas.Children.OfType<Border>(), border => border.Classes.Contains("calendar-now-rule"));
        var initialNowTop = Canvas.GetTop(nowLine);
        Assert.Equal(1, block.Opacity);
        Assert.False(state.IsVisible);

        context.Vm.CalendarDay.SetNow(end);
        Dispatcher.UIThread.RunJobs();
        context.Window.UpdateLayout();

        Assert.Contains(block, canvas.Children);
        Assert.Same(nowLine, Assert.Single(canvas.Children.OfType<Border>(), border => border.Classes.Contains("calendar-now-rule")));
        Assert.True(Canvas.GetTop(nowLine) > initialNowTop);
        Assert.Equal(0.55, block.Opacity);
        Assert.Equal("Not done", state.Text);
        Assert.True(state.IsVisible);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    public Task Calendar_unchanged_sync_refresh_preserves_active_block_gesture(bool resize, int wheelCount = 0) => Run(async context =>
    {
        var existing = (await context.Store.GetTaskAsync("task-0"))!;
        var day = DateOnly.FromDateTime(DateTime.Today);
        var startLocal = day.ToDateTime(new TimeOnly(11, 30));
        var start = new DateTimeOffset(startLocal, TimeZoneInfo.Local.GetUtcOffset(startLocal));
        var end = start.AddMinutes(90);
        var task = existing with
        {
            Id = "calendar-unchanged-sync-refresh-task",
            Title = "Calendar unchanged sync refresh task",
            ParentId = null,
            PlannedOn = day,
            ScheduledStart = start,
            ScheduledEnd = end,
        };
        await context.Store.UpsertTaskAsync(task);
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Calendar));
        context.Vm.CalendarDay.SetSelectedDate(day);
        context.Vm.SetCalendarDayView(true);
        await Task.Delay(50);
        Dispatcher.UIThread.RunJobs();
        context.Window.UpdateLayout();
        context.Vm.DismissStatusMessage();
        await WaitForCalendarSearchDebounceAsync(context);

        var dayView = context.Window.FindControl<CalendarDayView>("CalendarDayView")!;
        var canvas = dayView.FindControl<Canvas>("TimelineCanvas")!;
        var scrollViewer = dayView.FindControl<ScrollViewer>("TimelineScrollViewer")!;
        scrollViewer.Offset = new Vector(scrollViewer.Offset.X, 300);
        Dispatcher.UIThread.RunJobs();
        context.Window.UpdateLayout();
        var statusOverlay = context.Window.FindControl<Border>("StatusOverlay")!;
        var block = Assert.Single(dayView.GetVisualDescendants().OfType<Border>(), border =>
            border.Classes.Contains("calendar-day-block") &&
            border.DataContext is CalendarDayBlockViewModel blockViewModel && blockViewModel.Task.Id == task.Id);
        var pointer = new Pointer(8, PointerType.Mouse, isPrimary: true);
        var pressPoint = block.TranslatePoint(
            new Point(block.Bounds.Width / 2, resize ? block.Bounds.Height - 4 : block.Bounds.Height / 2),
            context.Window)!.Value;
        var movedPoint = new Point(pressPoint.X, pressPoint.Y + 30);
        var startTop = Canvas.GetTop(block);
        var startHeight = block.Bounds.Height;
        var canvasOrigin = canvas.TranslatePoint(default, context.Window)!.Value;
        var canvasSize = canvas.Bounds.Size;
        var scrollOffset = scrollViewer.Offset;
        Assert.Equal(300, scrollOffset.Y, 3);
        var captureLostCount = 0;
        var timelineSizeChangedCount = 0;
        var scrollChanges = new List<ScrollChangedEventArgs>();
        var activeBlockBorder = typeof(CalendarDayView).GetField(
            "_activeBlockBorder",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        block.PointerCaptureLost += (_, _) => captureLostCount++;
        canvas.SizeChanged += (_, _) => timelineSizeChangedCount++;
        scrollViewer.ScrollChanged += (_, e) => scrollChanges.Add(e);

        Assert.True(RaisePointerPressed(block, context.Window, pointer, pressPoint).Handled);
        RaisePointerMoved(block, context.Window, pointer, movedPoint);
        Assert.Same(block, activeBlockBorder.GetValue(dayView));

        var syncTask = context.Vm.RunTodoistSyncAsync();
        await UntilAsync(() => Task.FromResult(
            context.Vm.IsSyncing && context.Vm.IsSyncPhaseRunning && context.Vm.SyncNotice.StartsWith("Personal Cloud", StringComparison.Ordinal)));
        var wheelOffsetDelta = 0d;
        var wheelOffsetChanges = new List<double>();
        for (var wheel = 0; wheel < wheelCount; wheel++)
        {
            var offsetBeforeWheel = scrollViewer.Offset.Y;
            RaisePointerWheelChanged(block, context.Window, pointer, movedPoint, new Vector(0, -1));
            var offsetDelta = scrollViewer.Offset.Y - offsetBeforeWheel;
            wheelOffsetChanges.Add(offsetDelta);
            wheelOffsetDelta += offsetDelta;
        }
        if (wheelCount != 0)
        {
            Assert.True(wheelOffsetDelta != 0, $"Wheel offsets: {string.Join(", ", wheelOffsetChanges)}.");
        }
        context.Window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        Assert.True(statusOverlay.IsVisible);
        var statusCanvasOrigin = canvas.TranslatePoint(default, context.Window)!.Value;
        var statusCanvasSize = canvas.Bounds.Size;
        var statusScrollOffset = scrollViewer.Offset;
        var scrollChangedOffsetDelta = scrollChanges.Sum(change => change.OffsetDelta.Y);
        if (wheelCount != 0)
        {
            Assert.NotEqual(0, scrollChangedOffsetDelta);
            Assert.Equal(wheelOffsetDelta, scrollChangedOffsetDelta, 3);
        }
        Assert.Equal(canvasSize, statusCanvasSize);
        Assert.Equal(scrollOffset.Y + scrollChangedOffsetDelta, statusScrollOffset.Y);
        Assert.Equal(-scrollChangedOffsetDelta, statusCanvasOrigin.Y - canvasOrigin.Y);
        Assert.Equal(0, timelineSizeChangedCount);
        Assert.Same(block, activeBlockBorder.GetValue(dayView));

        await syncTask;
        Dispatcher.UIThread.RunJobs();
        context.Window.UpdateLayout();

        Assert.Contains("Personal Cloud sync failed: This desktop is not paired with Personal Cloud.", context.Vm.LastSyncResult);
        Assert.Same(block, activeBlockBorder.GetValue(dayView));
        Assert.Contains(block, canvas.Children);
        Assert.Equal(0, captureLostCount);
        Assert.Equal(0, timelineSizeChangedCount);
        var additionalExplicitScrollDelta = 0d;
        if (wheelCount == 2)
        {
            var scrollChangeStart = scrollChanges.Count;
            var offsetBeforeExplicitScroll = scrollViewer.Offset.Y;
            scrollViewer.Offset = new Vector(
                scrollViewer.Offset.X,
                scrollViewer.Offset.Y - Math.Sign(wheelOffsetDelta) * 48);
            Dispatcher.UIThread.RunJobs();
            context.Window.UpdateLayout();
            additionalExplicitScrollDelta = scrollViewer.Offset.Y - offsetBeforeExplicitScroll;
            Assert.NotEqual(0, additionalExplicitScrollDelta);
            var explicitScrollChanges = scrollChanges.Skip(scrollChangeStart).ToArray();
            Assert.Equal(additionalExplicitScrollDelta, explicitScrollChanges.Sum(change => change.OffsetDelta.Y), 3);
            Assert.All(explicitScrollChanges, change =>
            {
                Assert.Equal(0, change.ViewportDelta.Y);
                Assert.Equal(0, change.ExtentDelta.Y);
            });
        }
        var followupMovedPoint = new Point(movedPoint.X, movedPoint.Y - 16);
        RaisePointerMoved(block, context.Window, pointer, followupMovedPoint);
        var expectedPixels = Math.Round((wheelOffsetDelta + additionalExplicitScrollDelta + 14) / 16,
            MidpointRounding.AwayFromZero) * 16;
        if (resize)
        {
            Assert.Equal(startHeight + expectedPixels, block.Height, 3);
        }
        else
        {
            Assert.Equal(startTop + expectedPixels, Canvas.GetTop(block), 3);
        }
        RaisePointerReleasedAt(block, context.Window, pointer, followupMovedPoint);
        Assert.Null(activeBlockBorder.GetValue(dayView));

        var expectedMinutes = (int)(expectedPixels / 16) * 15;
        var expectedStart = resize ? start : start.AddMinutes(expectedMinutes);
        var expectedEnd = end.AddMinutes(expectedMinutes);
        TaskItem? lastSaved = null;
        await UntilAsync(async () =>
        {
            lastSaved = await context.Store.GetTaskAsync(task.Id);
            return lastSaved?.ScheduledStart?.ToUnixTimeMilliseconds() == expectedStart.ToUnixTimeMilliseconds() &&
                lastSaved.ScheduledEnd?.ToUnixTimeMilliseconds() == expectedEnd.ToUnixTimeMilliseconds();
        }, () => $"Expected {expectedStart:o}–{expectedEnd:o}, got {lastSaved?.ScheduledStart:o}–{lastSaved?.ScheduledEnd:o}; current block top={Canvas.GetTop(block)}, height={block.Height}, attached={canvas.Children.Contains(block)}, busy={context.Vm.IsBusy}, syncing={context.Vm.IsSyncing}, status={context.Vm.StatusMessage}.");
    }, new UnpairedPersonalCloudSetupService());

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Calendar_zero_net_coalesced_wheel_reflow_preserves_active_block_gesture(bool resize) => Run(async context =>
    {
        var existing = (await context.Store.GetTaskAsync("task-0"))!;
        var day = DateOnly.FromDateTime(DateTime.Today.AddDays(1));
        var startLocal = day.ToDateTime(new TimeOnly(20, 0));
        var start = new DateTimeOffset(startLocal, TimeZoneInfo.Local.GetUtcOffset(startLocal));
        var end = start.AddMinutes(90);
        var task = existing with
        {
            Id = "calendar-zero-net-wheel-reflow-task",
            Title = "Calendar zero-net wheel reflow task",
            ParentId = null,
            PlannedOn = day,
            ScheduledStart = start,
            ScheduledEnd = end,
        };
        await context.Store.UpsertTaskAsync(task);
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Calendar));
        context.Vm.CalendarDay.SetSelectedDate(day);
        context.Vm.SetCalendarDayView(true);
        await Task.Delay(50);
        Dispatcher.UIThread.RunJobs();
        context.Window.UpdateLayout();
        context.Vm.DismissStatusMessage();
        await WaitForCalendarSearchDebounceAsync(context);

        var dayView = context.Window.FindControl<CalendarDayView>("CalendarDayView")!;
        var canvas = dayView.FindControl<Canvas>("TimelineCanvas")!;
        var scrollViewer = dayView.FindControl<ScrollViewer>("TimelineScrollViewer")!;
        var statusOverlay = context.Window.FindControl<Border>("StatusOverlay")!;
        Assert.False(statusOverlay.IsVisible);
        const double wheelDeltaPerInput = 50;
        const int wheelInputCount = 2;
        var totalWheelDelta = wheelDeltaPerInput * wheelInputCount;
        var initialMaxOffset = scrollViewer.Extent.Height - scrollViewer.Viewport.Height;
        Assert.True(initialMaxOffset > totalWheelDelta);
        scrollViewer.Offset = new Vector(scrollViewer.Offset.X, initialMaxOffset - totalWheelDelta);
        Dispatcher.UIThread.RunJobs();
        context.Window.UpdateLayout();

        var initialOffset = scrollViewer.Offset.Y;
        var initialViewport = scrollViewer.Viewport;
        var initialExtent = scrollViewer.Extent;
        var initialWindowHeight = context.Window.Height;
        var maxOffset = scrollViewer.Extent.Height - scrollViewer.Viewport.Height;
        Assert.Equal(maxOffset - totalWheelDelta, initialOffset, 3);
        var block = Assert.Single(dayView.GetVisualDescendants().OfType<Border>(), border =>
            border.Classes.Contains("calendar-day-block") &&
            border.DataContext is CalendarDayBlockViewModel blockViewModel && blockViewModel.Task.Id == task.Id);
        Assert.True(Canvas.GetTop(block) >= initialOffset);
        Assert.True(Canvas.GetTop(block) + block.Bounds.Height <= initialOffset + initialViewport.Height);

        var pointer = new Pointer(81, PointerType.Mouse, isPrimary: true);
        var pressPoint = block.TranslatePoint(
            new Point(block.Bounds.Width / 2, resize ? block.Bounds.Height - 4 : block.Bounds.Height / 2),
            context.Window)!.Value;
        var movedPoint = new Point(pressPoint.X, pressPoint.Y + 30);
        var startTop = Canvas.GetTop(block);
        var startHeight = block.Bounds.Height;
        var scrollChanges = new List<ScrollChangedEventArgs>();
        var captureLostCount = 0;
        var timelineSizeChangedCount = 0;
        var activeBlockBorder = typeof(CalendarDayView).GetField(
            "_activeBlockBorder",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        scrollViewer.ScrollChanged += (_, e) => scrollChanges.Add(e);
        block.PointerCaptureLost += (_, _) => captureLostCount++;
        canvas.SizeChanged += (_, _) => timelineSizeChangedCount++;

        Assert.True(RaisePointerPressed(block, context.Window, pointer, pressPoint).Handled);
        RaisePointerMoved(block, context.Window, pointer, movedPoint);
        Assert.Same(block, activeBlockBorder.GetValue(dayView));

        context.Window.Height = initialWindowHeight + totalWheelDelta;
        Assert.Equal(initialViewport.Height, scrollViewer.Viewport.Height, 3);
        var wheelOffsetChanges = new List<double>();
        for (var wheel = 0; wheel < wheelInputCount; wheel++)
        {
            var offsetBeforeWheel = scrollViewer.Offset.Y;
            RaisePointerWheelChanged(block, context.Window, pointer, movedPoint, new Vector(0, -1));
            wheelOffsetChanges.Add(scrollViewer.Offset.Y - offsetBeforeWheel);
        }
        Assert.All(wheelOffsetChanges, offsetDelta => Assert.Equal(wheelDeltaPerInput, offsetDelta, 3));
        var wheelOffsetDelta = wheelOffsetChanges.Sum();
        Assert.Equal(totalWheelDelta, wheelOffsetDelta, 3);
        Assert.Equal(maxOffset, scrollViewer.Offset.Y, 3);

        context.Window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(initialViewport.Height + wheelOffsetDelta, scrollViewer.Viewport.Height, 3);
        Assert.Equal(initialExtent.Height, scrollViewer.Extent.Height, 3);
        Assert.Equal(initialOffset, scrollViewer.Offset.Y, 3);
        Assert.Equal(2, scrollChanges.Count);
        Assert.Equal(0, scrollChanges.Sum(change => change.OffsetDelta.Y), 3);
        Assert.Equal(wheelOffsetDelta, scrollChanges.Sum(change => change.ViewportDelta.Y), 3);
        Assert.Equal(0, scrollChanges.Sum(change => change.ExtentDelta.Y), 3);
        Assert.Equal(wheelOffsetDelta, scrollChanges[0].OffsetDelta.Y, 3);
        Assert.Equal(0, scrollChanges[0].ViewportDelta.Y, 3);
        Assert.Equal(-wheelOffsetDelta, scrollChanges[1].OffsetDelta.Y, 3);
        Assert.Equal(wheelOffsetDelta, scrollChanges[1].ViewportDelta.Y, 3);
        Assert.All(scrollChanges, change => Assert.Equal(0, change.ExtentDelta.Y, 3));
        Assert.Equal(0, captureLostCount);
        Assert.Equal(0, timelineSizeChangedCount);
        Assert.Same(block, activeBlockBorder.GetValue(dayView));

        var followupMovedPoint = new Point(movedPoint.X, movedPoint.Y - 16);
        RaisePointerMoved(block, context.Window, pointer, followupMovedPoint);
        var expectedPixels = Math.Round((wheelOffsetDelta + 14) / 16, MidpointRounding.AwayFromZero) * 16;
        if (resize)
        {
            Assert.Equal(startHeight + expectedPixels, block.Height, 3);
        }
        else
        {
            Assert.Equal(startTop + expectedPixels, Canvas.GetTop(block), 3);
        }
        RaisePointerReleasedAt(block, context.Window, pointer, followupMovedPoint);
        Assert.Null(activeBlockBorder.GetValue(dayView));

        var expectedMinutes = (int)(expectedPixels / 16) * 15;
        var expectedStart = resize ? start : start.AddMinutes(expectedMinutes);
        var expectedEnd = end.AddMinutes(expectedMinutes);
        await UntilAsync(async () =>
        {
            var saved = await context.Store.GetTaskAsync(task.Id);
            return saved?.ScheduledStart?.ToUnixTimeMilliseconds() == expectedStart.ToUnixTimeMilliseconds() &&
                saved.ScheduledEnd?.ToUnixTimeMilliseconds() == expectedEnd.ToUnixTimeMilliseconds();
        });
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Calendar_simulated_coalesced_scroll_delivery_preserves_pending_wheel_gesture(bool resize) => Run(async context =>
    {
        var existing = (await context.Store.GetTaskAsync("task-0"))!;
        var day = DateOnly.FromDateTime(DateTime.Today.AddDays(1));
        var startLocal = day.ToDateTime(new TimeOnly(19, 0));
        var start = new DateTimeOffset(startLocal, TimeZoneInfo.Local.GetUtcOffset(startLocal));
        var end = start.AddMinutes(90);
        var task = existing with
        {
            Id = "calendar-simulated-coalesced-scroll-task",
            Title = "Calendar simulated coalesced scroll task",
            ParentId = null,
            PlannedOn = day,
            ScheduledStart = start,
            ScheduledEnd = end,
        };
        await context.Store.UpsertTaskAsync(task);
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Calendar));
        context.Vm.CalendarDay.SetSelectedDate(day);
        context.Vm.SetCalendarDayView(true);
        await Task.Delay(50);
        Dispatcher.UIThread.RunJobs();
        context.Window.UpdateLayout();
        context.Vm.DismissStatusMessage();
        await WaitForCalendarSearchDebounceAsync(context);

        var dayView = context.Window.FindControl<CalendarDayView>("CalendarDayView")!;
        var canvas = dayView.FindControl<Canvas>("TimelineCanvas")!;
        var scrollViewer = dayView.FindControl<ScrollViewer>("TimelineScrollViewer")!;
        scrollViewer.Offset = new Vector(scrollViewer.Offset.X, 700);
        Dispatcher.UIThread.RunJobs();
        context.Window.UpdateLayout();
        var initialOffset = scrollViewer.Offset.Y;
        Assert.Equal(700, initialOffset, 3);

        var block = Assert.Single(dayView.GetVisualDescendants().OfType<Border>(), border =>
            border.Classes.Contains("calendar-day-block") &&
            border.DataContext is CalendarDayBlockViewModel blockViewModel && blockViewModel.Task.Id == task.Id);
        var pointer = new Pointer(82, PointerType.Mouse, isPrimary: true);
        var pressPoint = block.TranslatePoint(
            new Point(block.Bounds.Width / 2, resize ? block.Bounds.Height - 4 : block.Bounds.Height / 2),
            context.Window)!.Value;
        var movedPoint = new Point(pressPoint.X, pressPoint.Y + 30);
        var startTop = Canvas.GetTop(block);
        var startHeight = block.Bounds.Height;
        var scrollChanges = new List<ScrollChangedEventArgs>();
        scrollViewer.ScrollChanged += (_, e) => scrollChanges.Add(e);

        Assert.True(RaisePointerPressed(block, context.Window, pointer, pressPoint).Handled);
        RaisePointerMoved(block, context.Window, pointer, movedPoint);
        Assert.Same(block, typeof(CalendarDayView).GetField(
            "_activeBlockBorder",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(dayView));

        var offsetBeforeWheel = scrollViewer.Offset.Y;
        RaisePointerWheelChanged(block, context.Window, pointer, movedPoint, new Vector(0, -1));
        var wheelOffsetDelta = scrollViewer.Offset.Y - offsetBeforeWheel;
        Assert.Equal(50, wheelOffsetDelta, 3);
        Assert.Empty(scrollChanges);
        scrollViewer.Offset = new Vector(scrollViewer.Offset.X, initialOffset);

        // Simulated coalesced delivery: the routed wheel is real; injected events replace native scroll/reflow notifications.
        scrollViewer.RaiseEvent(new ScrollChangedEventArgs(
            ScrollViewer.ScrollChangedEvent,
            new Vector(0, 0),
            new Vector(0, 0),
            new Vector(0, wheelOffsetDelta)));
        var simulatedChange = Assert.Single(scrollChanges);
        Assert.Equal(0, simulatedChange.OffsetDelta.Y, 3);
        Assert.Equal(wheelOffsetDelta, simulatedChange.ViewportDelta.Y, 3);
        Assert.Equal(0, simulatedChange.ExtentDelta.Y, 3);

        const double explicitScrollOffsetDelta = 16;
        scrollViewer.RaiseEvent(new ScrollChangedEventArgs(
            ScrollViewer.ScrollChangedEvent,
            new Vector(0, 0),
            new Vector(0, explicitScrollOffsetDelta),
            new Vector(0, 0)));
        Assert.Equal(2, scrollChanges.Count);
        Assert.Equal(explicitScrollOffsetDelta, scrollChanges[1].OffsetDelta.Y, 3);
        Assert.Equal(0, scrollChanges[1].ViewportDelta.Y, 3);

        var followupMovedPoint = new Point(movedPoint.X, movedPoint.Y - 16);
        RaisePointerMoved(block, context.Window, pointer, followupMovedPoint);
        var expectedPixels = Math.Round((wheelOffsetDelta + explicitScrollOffsetDelta + 14) / 16,
            MidpointRounding.AwayFromZero) * 16;
        if (resize)
        {
            Assert.Equal(startHeight + expectedPixels, block.Height, 3);
        }
        else
        {
            Assert.Equal(startTop + expectedPixels, Canvas.GetTop(block), 3);
        }
        RaisePointerReleasedAt(block, context.Window, pointer, followupMovedPoint);

        var expectedMinutes = (int)(expectedPixels / 16) * 15;
        var expectedStart = resize ? start : start.AddMinutes(expectedMinutes);
        var expectedEnd = end.AddMinutes(expectedMinutes);
        await UntilAsync(async () =>
        {
            var saved = await context.Store.GetTaskAsync(task.Id);
            return saved?.ScheduledStart?.ToUnixTimeMilliseconds() == expectedStart.ToUnixTimeMilliseconds() &&
                saved.ScheduledEnd?.ToUnixTimeMilliseconds() == expectedEnd.ToUnixTimeMilliseconds();
        });
    });

    [Fact]
    public Task Calendar_switching_to_list_cancels_an_active_block_gesture() => Run(async context =>
    {
        var existing = (await context.Store.GetTaskAsync("task-0"))!;
        var day = DateOnly.FromDateTime(DateTime.Today);
        var startLocal = day.ToDateTime(new TimeOnly(11, 30));
        var start = new DateTimeOffset(startLocal, TimeZoneInfo.Local.GetUtcOffset(startLocal));
        var task = existing with
        {
            Id = "calendar-list-switch-gesture-task",
            Title = "Calendar list switch gesture task",
            ParentId = null,
            PlannedOn = day,
            ScheduledStart = start,
            ScheduledEnd = start.AddMinutes(90),
        };
        await context.Store.UpsertTaskAsync(task);
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Calendar));
        context.Vm.CalendarDay.SetSelectedDate(day);
        context.Vm.SetCalendarDayView(true);
        await Task.Delay(50);
        Dispatcher.UIThread.RunJobs();
        context.Window.UpdateLayout();

        var dayView = context.Window.FindControl<CalendarDayView>("CalendarDayView")!;
        var block = Assert.Single(dayView.GetVisualDescendants().OfType<Border>(), border =>
            border.Classes.Contains("calendar-day-block") &&
            border.DataContext is CalendarDayBlockViewModel blockViewModel && blockViewModel.Task.Id == task.Id);
        var pointer = new Pointer(10, PointerType.Mouse, isPrimary: true);
        var pressPoint = block.TranslatePoint(new Point(block.Bounds.Width / 2, block.Bounds.Height / 2), context.Window)!.Value;
        var movedPoint = new Point(pressPoint.X, pressPoint.Y + 30);
        var activeBlockBorder = typeof(CalendarDayView).GetField("_activeBlockBorder", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

        Assert.True(RaisePointerPressed(block, context.Window, pointer, pressPoint).Handled);
        RaisePointerMoved(block, context.Window, pointer, movedPoint);
        Assert.Same(block, activeBlockBorder.GetValue(dayView));

        var listButton = context.Window.FindControl<Control>("CalendarListViewButton")!;
        Assert.True(listButton.Focus());
        listButton.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        await Until(() => !context.Vm.IsCalendarDayView);
        Assert.False(dayView.IsVisible);
        Assert.Null(activeBlockBorder.GetValue(dayView));

        RaisePointerReleasedAt(block, context.Window, pointer, movedPoint);
        await Task.Delay(50);
        var saved = await context.Store.GetTaskAsync(task.Id);
        Assert.Equal(start.ToUnixTimeMilliseconds(), saved!.ScheduledStart!.Value.ToUnixTimeMilliseconds());
        Assert.Equal(task.ScheduledEnd!.Value.ToUnixTimeMilliseconds(), saved.ScheduledEnd!.Value.ToUnixTimeMilliseconds());
    });

    [Fact]
    public Task Calendar_task_view_context_change_cancels_an_active_block_gesture() => Run(async context =>
    {
        var existing = (await context.Store.GetTaskAsync("task-0"))!;
        var day = DateOnly.FromDateTime(DateTime.Today);
        var startLocal = day.ToDateTime(new TimeOnly(11, 30));
        var start = new DateTimeOffset(startLocal, TimeZoneInfo.Local.GetUtcOffset(startLocal));
        var task = existing with
        {
            Id = "calendar-context-change-gesture-task",
            Title = "Calendar context-change gesture task",
            ParentId = null,
            PlannedOn = day,
            ScheduledStart = start,
            ScheduledEnd = start.AddMinutes(90),
        };
        await context.Store.UpsertTaskAsync(task);
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Calendar));
        context.Vm.CalendarDay.SetSelectedDate(day);
        context.Vm.SetCalendarDayView(true);
        await Task.Delay(50);
        Dispatcher.UIThread.RunJobs();
        context.Window.UpdateLayout();

        var dayView = context.Window.FindControl<CalendarDayView>("CalendarDayView")!;
        var block = Assert.Single(dayView.GetVisualDescendants().OfType<Border>(), border =>
            border.Classes.Contains("calendar-day-block") &&
            border.DataContext is CalendarDayBlockViewModel blockViewModel && blockViewModel.Task.Id == task.Id);
        var item = ((CalendarDayBlockViewModel)block.DataContext!).Item;
        var pointer = new Pointer(11, PointerType.Mouse, isPrimary: true);
        var pressPoint = block.TranslatePoint(new Point(block.Bounds.Width / 2, block.Bounds.Height / 2), context.Window)!.Value;
        var movedPoint = new Point(pressPoint.X, pressPoint.Y + 30);
        var activeBlockBorder = typeof(CalendarDayView).GetField("_activeBlockBorder", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

        Assert.True(RaisePointerPressed(block, context.Window, pointer, pressPoint).Handled);
        RaisePointerMoved(block, context.Window, pointer, movedPoint);
        context.Vm.CalendarDay.SetDayTasks(
            [item],
            new Openza.Tasks.Desktop.ViewModels.Navigation.TaskViewContext("another-space", TaskListKind.Calendar));
        Assert.Null(activeBlockBorder.GetValue(dayView));

        RaisePointerReleasedAt(block, context.Window, pointer, movedPoint);
        await Task.Delay(50);
        var saved = await context.Store.GetTaskAsync(task.Id);
        Assert.Equal(start.ToUnixTimeMilliseconds(), saved!.ScheduledStart!.Value.ToUnixTimeMilliseconds());
        Assert.Equal(task.ScheduledEnd!.Value.ToUnixTimeMilliseconds(), saved.ScheduledEnd!.Value.ToUnixTimeMilliseconds());
    });

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(-1)]
    public Task Calendar_explicit_scroll_during_resize_remains_part_of_pointer_delta(int wheelCount) => Run(async context =>
    {
        var existing = (await context.Store.GetTaskAsync("task-0"))!;
        var atScrollBoundary = wheelCount < 0;
        var day = DateOnly.FromDateTime(DateTime.Today);
        var startLocal = day.ToDateTime(atScrollBoundary ? new TimeOnly(21, 0) : new TimeOnly(11, 30));
        var start = new DateTimeOffset(startLocal, TimeZoneInfo.Local.GetUtcOffset(startLocal));
        var end = start.AddMinutes(90);
        var task = existing with
        {
            Id = "calendar-explicit-scroll-resize-task",
            Title = "Calendar explicit scroll resize task",
            ParentId = null,
            PlannedOn = day,
            ScheduledStart = start,
            ScheduledEnd = end,
        };
        await context.Store.UpsertTaskAsync(task);
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Calendar));
        context.Vm.CalendarDay.SetSelectedDate(day);
        context.Vm.SetCalendarDayView(true);
        await Task.Delay(50);
        Dispatcher.UIThread.RunJobs();
        context.Window.UpdateLayout();
        await WaitForCalendarSearchDebounceAsync(context);

        var dayView = context.Window.FindControl<CalendarDayView>("CalendarDayView")!;
        var scrollViewer = dayView.FindControl<ScrollViewer>("TimelineScrollViewer")!;
        var scrollableHeight = Math.Max(0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);
        scrollViewer.Offset = new Vector(0, atScrollBoundary ? Math.Max(0, scrollableHeight - 20) : 300);
        Dispatcher.UIThread.RunJobs();
        context.Window.UpdateLayout();
        var block = Assert.Single(dayView.GetVisualDescendants().OfType<Border>(), border =>
            border.Classes.Contains("calendar-day-block") &&
            border.DataContext is CalendarDayBlockViewModel blockViewModel && blockViewModel.Task.Id == task.Id);
        var pointer = new Pointer(9, PointerType.Mouse, isPrimary: true);
        var pressPoint = block.TranslatePoint(
            new Point(block.Bounds.Width / 2, block.Bounds.Height - 4),
            context.Window)!.Value;
        var movedPoint = new Point(pressPoint.X, pressPoint.Y + 30);
        var activeBlockBorder = typeof(CalendarDayView).GetField(
            "_activeBlockBorder",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var scrollChanges = new List<ScrollChangedEventArgs>();
        scrollViewer.ScrollChanged += (_, e) => scrollChanges.Add(e);

        Assert.True(RaisePointerPressed(block, context.Window, pointer, pressPoint).Handled);
        RaisePointerMoved(block, context.Window, pointer, movedPoint);
        var initialOffset = scrollViewer.Offset;
        var wheelOffsetDelta = 0d;
        var wheelEvents = atScrollBoundary ? 2 : wheelCount;
        for (var wheel = 0; wheel < wheelEvents; wheel++)
        {
            var offsetBeforeWheel = scrollViewer.Offset.Y;
            RaisePointerWheelChanged(block, context.Window, pointer, movedPoint, new Vector(0, -1));
            wheelOffsetDelta += scrollViewer.Offset.Y - offsetBeforeWheel;
        }
        var programmaticOffsetDelta = atScrollBoundary ? 0 : 48;
        if (programmaticOffsetDelta != 0)
        {
            scrollViewer.Offset = new Vector(initialOffset.X, scrollViewer.Offset.Y + programmaticOffsetDelta);
        }
        Dispatcher.UIThread.RunJobs();
        context.Window.UpdateLayout();

        if (wheelCount == 0)
        {
            var explicitScroll = Assert.Single(scrollChanges, change => change.OffsetDelta.Y != 0);
            Assert.Equal(48, explicitScroll.OffsetDelta.Y);
            Assert.Equal(0, explicitScroll.ViewportDelta.Y);
            Assert.Equal(0, explicitScroll.ExtentDelta.Y);
        }
        else
        {
            Assert.Equal(wheelOffsetDelta + programmaticOffsetDelta, scrollChanges.Sum(change => change.OffsetDelta.Y), 3);
            Assert.All(scrollChanges, change =>
            {
                Assert.Equal(0, change.ViewportDelta.Y);
                Assert.Equal(0, change.ExtentDelta.Y);
            });
        }
        if (atScrollBoundary)
        {
            var maxOffset = scrollViewer.Extent.Height - scrollViewer.Viewport.Height;
            Assert.Equal(20, wheelOffsetDelta, 3);
            Assert.Equal(maxOffset, scrollViewer.Offset.Y, 3);
        }
        Assert.Same(block, activeBlockBorder.GetValue(dayView));

        RaisePointerMoved(block, context.Window, pointer, movedPoint);
        RaisePointerReleasedAt(block, context.Window, pointer, movedPoint);

        var expectedMinutes = (int)Math.Round(
            (30 + wheelOffsetDelta + programmaticOffsetDelta) / 16,
            MidpointRounding.AwayFromZero) * 15;
        var expectedEnd = end.AddMinutes(expectedMinutes);
        await UntilAsync(async () =>
        {
            var saved = await context.Store.GetTaskAsync(task.Id);
            return saved?.ScheduledStart?.ToUnixTimeMilliseconds() == start.ToUnixTimeMilliseconds() &&
                saved.ScheduledEnd?.ToUnixTimeMilliseconds() == expectedEnd.ToUnixTimeMilliseconds();
        });
    });

    private sealed class UnpairedPersonalCloudSetupService : IPersonalCloudSetupService
    {
        public bool IsConfigured => true;
        public PersonalCloudConnectionProfile? CurrentConnection { get; set; } = new()
        {
            ServiceOrigin = new Uri("https://cloud.example/"),
            InstanceId = "calendar-sync-test",
            DeviceId = "calendar-sync-test",
            ArtifactVersion = "1.0.0",
            ConnectedAt = DateTimeOffset.UtcNow,
        };

        public Task OpenAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<PersonalCloudProvisioningResult> ConnectAsync(
            CancellationToken cancellationToken = default,
            IProgress<PersonalCloudSetupProgress>? progress = null) =>
            Task.FromException<PersonalCloudProvisioningResult>(new NotSupportedException());

        public Task<PersonalCloudConnectionProfile> PairExistingAsync(
            Uri serviceOrigin,
            string grant,
            string deviceName,
            bool providerBridge,
            CancellationToken cancellationToken = default) =>
            Task.FromException<PersonalCloudConnectionProfile>(new NotSupportedException());

        public async Task<PersonalCloudSyncResult> SyncAsync(CancellationToken cancellationToken = default)
        {
            await Task.Delay(250, cancellationToken);
            CurrentConnection = null;
            throw new IOException("This desktop is not paired with Personal Cloud.");
        }

        public Task<CloudflareD1Export> ExportAsync(CancellationToken cancellationToken = default) =>
            Task.FromException<CloudflareD1Export>(new NotSupportedException());

        public Task<PersonalCloudUpgradeResult> UpgradeAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new PersonalCloudUpgradeResult("1.0.0"));

        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task RemoveAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    [Fact]
    public Task Calendar_schedule_refresh_cancels_an_active_block_gesture() => Run(async context =>
    {
        var existing = (await context.Store.GetTaskAsync("task-0"))!;
        var day = DateOnly.FromDateTime(DateTime.Today);
        var startLocal = day.ToDateTime(new TimeOnly(11, 30));
        var start = new DateTimeOffset(startLocal, TimeZoneInfo.Local.GetUtcOffset(startLocal));
        var task = existing with
        {
            Id = "calendar-schedule-refresh-gesture-task",
            Title = "Calendar schedule refresh gesture task",
            ParentId = null,
            PlannedOn = day,
            ScheduledStart = start,
            ScheduledEnd = start.AddMinutes(90),
        };
        await context.Store.UpsertTaskAsync(task);
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Calendar));
        context.Vm.CalendarDay.SetSelectedDate(day);
        context.Vm.SetCalendarDayView(true);
        await Task.Delay(50);
        Dispatcher.UIThread.RunJobs();
        context.Window.UpdateLayout();

        var dayView = context.Window.FindControl<CalendarDayView>("CalendarDayView")!;
        var canvas = dayView.FindControl<Canvas>("TimelineCanvas")!;
        var block = Assert.Single(dayView.GetVisualDescendants().OfType<Border>(), border =>
            border.Classes.Contains("calendar-day-block") &&
            border.DataContext is CalendarDayBlockViewModel blockViewModel && blockViewModel.Task.Id == task.Id);
        var pointer = new Pointer(4, PointerType.Mouse, isPrimary: true);
        var pressPoint = block.TranslatePoint(new Point(block.Bounds.Width / 2, block.Bounds.Height / 2), context.Window)!.Value;
        var movedPoint = new Point(pressPoint.X, pressPoint.Y + 30);
        var activeBlockBorder = typeof(CalendarDayView).GetField(
            "_activeBlockBorder",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

        Assert.True(RaisePointerPressed(block, context.Window, pointer, pressPoint).Handled);
        RaisePointerMoved(block, context.Window, pointer, movedPoint);
        Assert.Same(block, activeBlockBorder.GetValue(dayView));

        var refreshedStart = start.AddHours(2);
        var refreshedEnd = refreshedStart.AddMinutes(90);
        await context.Store.UpsertTaskAsync(task with { ScheduledStart = refreshedStart, ScheduledEnd = refreshedEnd });
        await context.Vm.ApplySearchAsync();
        await Task.Delay(50);
        Dispatcher.UIThread.RunJobs();

        Assert.Contains(context.Vm.CalendarDay.Blocks, refreshedBlock =>
            refreshedBlock.Task.Id == task.Id && refreshedBlock.Start == refreshedStart && refreshedBlock.End == refreshedEnd);
        Assert.Null(activeBlockBorder.GetValue(dayView));
        Assert.DoesNotContain(block, canvas.Children);
        RaisePointerMoved(block, context.Window, pointer, movedPoint);
        RaisePointerReleasedAt(block, context.Window, pointer, movedPoint);

        await UntilAsync(async () =>
        {
            var saved = await context.Store.GetTaskAsync(task.Id);
            return saved?.ScheduledStart?.ToUnixTimeMilliseconds() == refreshedStart.ToUnixTimeMilliseconds() &&
                saved.ScheduledEnd?.ToUnixTimeMilliseconds() == refreshedEnd.ToUnixTimeMilliseconds();
        });
        Assert.DoesNotContain(block, canvas.Children);
    });

    [Fact]
    public Task Calendar_previous_day_change_cancels_an_active_block_gesture() => Run(async context =>
    {
        var existing = (await context.Store.GetTaskAsync("task-0"))!;
        var day = DateOnly.FromDateTime(DateTime.Today);
        var startLocal = day.ToDateTime(new TimeOnly(11, 30));
        var start = new DateTimeOffset(startLocal, TimeZoneInfo.Local.GetUtcOffset(startLocal));
        var task = existing with
        {
            Id = "calendar-date-change-gesture-task",
            Title = "Calendar date-change gesture task",
            ParentId = null,
            PlannedOn = day,
            ScheduledStart = start,
            ScheduledEnd = start.AddMinutes(90),
        };
        await context.Store.UpsertTaskAsync(task);
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Calendar));
        context.Vm.CalendarDay.SetSelectedDate(day);
        context.Vm.SetCalendarDayView(true);
        await Task.Delay(50);
        Dispatcher.UIThread.RunJobs();
        context.Window.UpdateLayout();

        var dayView = context.Window.FindControl<CalendarDayView>("CalendarDayView")!;
        var block = Assert.Single(dayView.GetVisualDescendants().OfType<Border>(), border =>
            border.Classes.Contains("calendar-day-block") &&
            border.DataContext is CalendarDayBlockViewModel blockViewModel && blockViewModel.Task.Id == task.Id);
        var pointer = new Pointer(5, PointerType.Mouse, isPrimary: true);
        var pressPoint = block.TranslatePoint(new Point(block.Bounds.Width / 2, block.Bounds.Height / 2), context.Window)!.Value;
        var movedPoint = new Point(pressPoint.X, pressPoint.Y + 30);
        var canvas = dayView.FindControl<Canvas>("TimelineCanvas")!;
        var activeBlockBorder = typeof(CalendarDayView).GetField(
            "_activeBlockBorder",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

        Assert.True(RaisePointerPressed(block, context.Window, pointer, pressPoint).Handled);
        RaisePointerMoved(block, context.Window, pointer, movedPoint);
        Assert.Same(block, activeBlockBorder.GetValue(dayView));
        var previousDayButton = Assert.Single(dayView.GetVisualDescendants().OfType<Button>(), button =>
            AutomationProperties.GetName(button) == "Previous day");
        previousDayButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(day.AddDays(-1), context.Vm.CalendarDay.SelectedDate);
        Assert.Null(activeBlockBorder.GetValue(dayView));
        Dispatcher.UIThread.RunJobs();
        Assert.DoesNotContain(block, canvas.Children);

        RaisePointerMoved(block, context.Window, pointer, movedPoint);
        RaisePointerReleasedAt(block, context.Window, pointer, movedPoint);

        await UntilAsync(async () =>
        {
            var saved = await context.Store.GetTaskAsync(task.Id);
            return saved?.ScheduledStart?.ToUnixTimeMilliseconds() == start.ToUnixTimeMilliseconds() &&
                saved.ScheduledEnd?.ToUnixTimeMilliseconds() == task.ScheduledEnd?.ToUnixTimeMilliseconds();
        });
    });

    [Fact]
    public Task Saving_a_today_task_hidden_by_list_filters_keeps_its_editor_open() => Run(async context =>
    {
        var existing = (await context.Store.GetTaskAsync("task-0"))!;
        var now = DateTimeOffset.Now;
        var task = existing with
        {
            Id = "calendar-filtered-today-task",
            Title = "Filtered Today task",
            ParentId = null,
            PlannedOn = DateOnly.FromDateTime(now.LocalDateTime),
            ScheduledStart = now.AddMinutes(30),
            ScheduledEnd = now.AddHours(1),
        };
        await context.Store.UpsertTaskAsync(task);
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Calendar));
        context.Vm.SetCalendarDayView(true);
        context.Vm.SearchText = "not this task";
        await context.Vm.ApplySearchAsync();

        var todayTask = Assert.Single(context.Vm.CalendarDay.FilteredTodayTasks, item => item.Task.Id == task.Id);
        await context.Vm.SelectTaskAsync(todayTask);
        context.Vm.DetailTitle = "Saved from Today";
        Assert.True(await context.Vm.SaveSelectedAsync());

        Assert.Equal(task.Id, context.Vm.SelectedTask?.Task.Id);
        Assert.Equal("Saved from Today", context.Vm.DetailTitle);
        Assert.Equal("Saved from Today", (await context.Store.GetTaskAsync(task.Id))?.Title);
    });

    [Fact]
    public Task Completing_a_selected_today_task_saves_its_detail_edits_first() => Run(async context =>
    {
        var existing = (await context.Store.GetTaskAsync("task-0"))!;
        var now = DateTimeOffset.Now;
        var task = existing with
        {
            Id = "calendar-completion-edit-task",
            Title = "Before completion",
            ParentId = null,
            PlannedOn = DateOnly.FromDateTime(now.LocalDateTime),
            ScheduledStart = now.AddMinutes(30),
            ScheduledEnd = now.AddHours(1),
            CompletionState = TaskCompletionState.Open,
        };
        await context.Store.UpsertTaskAsync(task);
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Calendar));
        context.Vm.SetCalendarDayView(true);
        context.Vm.ToggleCalendarTodayPanel();
        context.Window.UpdateLayout();
        var todayTask = Assert.Single(context.Vm.CalendarDay.FilteredTodayTasks, item => item.Task.Id == task.Id);
        await context.Vm.SelectTaskAsync(todayTask);
        context.Vm.DetailTitle = "Saved before completion";
        var completion = context.Window.FindControl<CalendarDayView>("CalendarDayView")!.GetVisualDescendants().OfType<CheckBox>()
            .Single(box => AutomationProperties.GetName(box) == "Complete Before completion");

        completion.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UntilAsync(() => Task.FromResult(!context.Vm.CalendarDay.FilteredTodayTasks.Any(item => item.Task.Id == task.Id)),
            () => $"title={context.Vm.DetailTitle}; selected={context.Vm.SelectedTask?.Task.Id}; status={context.Vm.StatusMessage}");

        var saved = (await context.Store.GetTaskAsync(task.Id))!;
        Assert.Equal("Saved before completion", saved.Title);
        Assert.True(saved.IsCompleted);
    });

    [Fact]
    public Task Todoist_linked_title_edit_is_saved_in_desktop_without_personal_cloud() => Run(async context =>
    {
        var existing = (await context.Store.GetTaskAsync("task-0"))!;
        var task = existing with
        {
            Id = "desktop_provider_title_restriction",
            Title = "Synthetic Todoist title",
            ParentId = null,
            SourceIntegrationId = IntegrationIds.Todoist,
            SourceExternalId = "synthetic_desktop_title_source",
            SourceProviderTaskId = "synthetic_desktop_title_provider_task",
        };
        await context.Store.UpsertTaskAsync(task);
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
        await context.Vm.SelectTaskAsync(context.Vm.Tasks.Single(item => item.Task.Id == task.Id));
        context.Vm.DetailTitle = "Synthetic local title";

        Assert.True(await context.Vm.SaveSelectedAsync());
        Assert.Equal("Synthetic local title", (await context.Store.GetTaskAsync(task.Id))!.Title);
        Assert.Equal("Synthetic local title", Assert.Single(await context.Store.GetPendingTaskTitleUpdatesAsync(IntegrationIds.Todoist)).Title);
    });

    [Fact]
    public Task Provider_linked_padded_title_does_not_block_note_only_edit() => Run(async context =>
    {
        var existing = (await context.Store.GetTaskAsync("task-0"))!;
        var task = existing with
        {
            Id = "desktop_provider_padded_title",
            Title = "  Synthetic Todoist title  ",
            ParentId = null,
            SourceIntegrationId = IntegrationIds.Todoist,
            SourceExternalId = "synthetic_padded_title_source",
            SourceProviderTaskId = "synthetic_padded_title_provider_task",
        };
        await context.Store.UpsertTaskAsync(task);
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
        await context.Vm.SelectTaskAsync(context.Vm.Tasks.Single(item => item.Task.Id == task.Id));
        context.Vm.DetailNotes = "Synthetic note edit";

        Assert.True(await context.Vm.SaveSelectedAsync());
        var saved = (await context.Store.GetTaskAsync(task.Id))!;
        Assert.Equal(task.Title, saved.Title);
        Assert.Equal("Synthetic note edit", saved.Notes);
    });

    [Fact]
    public Task Today_completion_checkbox_reverts_when_saving_the_editor_is_rejected() => Run(async context =>
    {
        var existing = (await context.Store.GetTaskAsync("task-0"))!;
        var now = DateTimeOffset.Now;
        var task = existing with
        {
            Id = "calendar-rejected-completion-task",
            Title = "Rejected completion",
            ParentId = null,
            PlannedOn = DateOnly.FromDateTime(now.LocalDateTime),
            ScheduledStart = now.AddMinutes(30),
            ScheduledEnd = now.AddHours(1),
            CompletionState = TaskCompletionState.Open,
        };
        await context.Store.UpsertTaskAsync(task);
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Calendar));
        context.Vm.SetCalendarDayView(true);
        context.Vm.ToggleCalendarTodayPanel();
        context.Window.UpdateLayout();
        var todayTask = Assert.Single(context.Vm.CalendarDay.FilteredTodayTasks, item => item.Task.Id == task.Id);
        await context.Vm.SelectTaskAsync(todayTask);
        context.Vm.DetailTitle = "   ";
        var completion = context.Window.FindControl<CalendarDayView>("CalendarDayView")!.GetVisualDescendants().OfType<CheckBox>()
            .Single(box => AutomationProperties.GetName(box) == "Complete Rejected completion");
        completion.IsChecked = true;

        completion.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => !context.Vm.IsBusy && completion.IsChecked == false);

        Assert.False((await context.Store.GetTaskAsync(task.Id))!.IsCompleted);
    });

    [Fact]
    public Task Calendar_today_task_can_be_opened_with_the_keyboard() => Run(async context =>
    {
        var existing = (await context.Store.GetTaskAsync("task-0"))!;
        var task = existing with
        {
            Id = "keyboard-today-task",
            Title = "Keyboard accessible Today row",
            ParentId = null,
            PlannedOn = DateOnly.FromDateTime(DateTime.Today),
            CompletionState = TaskCompletionState.Open,
        };
        await context.Store.UpsertTaskAsync(task);
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Calendar));
        context.Vm.SetCalendarDayView(true);
        context.Vm.ToggleCalendarTodayPanel();
        context.Window.UpdateLayout();

        var rowButton = context.Window.GetVisualDescendants().OfType<Button>()
            .Single(button => (AutomationProperties.GetName(button) ?? string.Empty).StartsWith(task.Title, StringComparison.Ordinal));
        Assert.Equal(task.Title, ((TaskListItemViewModel)rowButton.DataContext!).Title);
        Assert.Contains(context.Window.GetVisualDescendants().OfType<CheckBox>(), box =>
            AutomationProperties.GetName(box) == $"Complete {task.Title}");
        var search = context.Window.GetVisualDescendants().OfType<TextBox>()
            .Single(box => AutomationProperties.GetName(box) == "Search today's tasks");
        Assert.True(search.Focus());
        // Headless input may refresh row controls; tab to the live task button before Enter.
        var tabLimit = context.Window.GetVisualDescendants().OfType<Control>()
            .Count(control => control.Focusable && control.IsEnabled && control.IsVisible);
        var taskButtonFocused = false;
        for (var tab = 0; tab < tabLimit && !taskButtonFocused; tab++)
        {
            context.Window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            context.Window.KeyReleaseQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            taskButtonFocused = context.Window.FocusManager.GetFocusedElement() is Button focusedButton &&
                focusedButton.GetType() == typeof(Button) &&
                focusedButton.DataContext is TaskListItemViewModel focusedTask && focusedTask.Task.Id == task.Id;
        }
        Assert.True(taskButtonFocused, $"Tab did not focus the Today task row after {tabLimit} keyboard steps.");
        var focusedTaskButton = Assert.IsType<Button>(context.Window.FocusManager.GetFocusedElement());
        Assert.Equal(task.Id, ((TaskListItemViewModel)focusedTaskButton.DataContext!).Task.Id);
        var clickEvents = 0;
        focusedTaskButton.Click += (_, _) => clickEvents++;
        context.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        context.Window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Assert.True(clickEvents > 0,
            $"Enter did not activate the focused Today row. click={clickEvents}; focused={context.Window.FocusManager.GetFocusedElement()?.GetType().Name ?? "<none>"}");
        await Until(() => context.Vm.SelectedTask?.Task.Id == task.Id);
    });

    [Fact]
    public Task Pointer_completion_after_dirty_title_save_completes_in_one_click() => Run(async context =>
    {
        var existing = (await context.Store.GetTaskAsync("task-0"))!;
        var today = DateOnly.FromDateTime(DateTime.Today);
        var task = existing with
        {
            Title = "Focus task",
            ParentId = null,
            PlannedOn = today,
            CompletionState = TaskCompletionState.Open,
        };
        await context.Store.UpsertTaskAsync(task);
        var yesterdayTask = existing with
        {
            Id = "calendar-yesterday",
            Title = "Yesterday only task",
            ParentId = null,
            PlannedOn = today.AddDays(-1),
            CompletionState = TaskCompletionState.Open,
        };
        await context.Store.UpsertTaskAsync(yesterdayTask);
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Calendar));
        context.Vm.SearchText = "Yesterday";
        await context.Vm.ApplySearchAsync();
        Assert.Contains(context.Vm.Tasks, item => item.Task.Id == yesterdayTask.Id);
        Assert.DoesNotContain(context.Vm.Tasks, item => item.Task.Id == task.Id);
        context.Vm.SetCalendarDayView(true);
        context.Vm.ToggleCalendarTodayPanel();
        context.Vm.CalendarDay.TodaySearchText = "Focus";
        context.Window.UpdateLayout();

        var todayTask = Assert.Single(context.Vm.CalendarDay.FilteredTodayTasks, item => item.Task.Id == task.Id);
        await context.Vm.SelectTaskAsync(todayTask);
        await Until(() => context.Vm.SelectedTask?.Task.Id == task.Id && !context.Vm.IsUpdatingDetails && !context.Vm.IsBusy);
        var title = context.Window.GetVisualDescendants().OfType<TextBox>()
            .Single(box => AutomationProperties.GetName(box) == "Task title");
        Assert.True(title.Focus());
        title.Text = "Focus saved after canceled click";

        var completion = context.Window.GetVisualDescendants().OfType<CheckBox>()
            .Single(box => AutomationProperties.GetName(box) == $"Complete {task.Title}" &&
                box.DataContext is TaskListItemViewModel item && item.Task.Id == task.Id);
        var pointer = new Pointer(1, PointerType.Mouse, isPrimary: true);
        RaisePointerPressed(completion, context.Window, pointer);
        Assert.True(completion.Focus());
        Assert.False(title.IsFocused);
        RaisePointerCaptureLost(completion, pointer);
        await UntilAsync(async () =>
        {
            var saved = await context.Store.GetTaskAsync(task.Id);
            return saved?.Title == "Focus saved after canceled click" && !saved.IsCompleted;
        });
        await Until(() => !context.Vm.IsBusy && !context.Vm.IsUpdatingDetails &&
            context.Vm.CalendarDay.FilteredTodayTasks.Any(item => item.Task.Id == task.Id));
        await context.Vm.ApplySearchAsync();
        Assert.Equal(task.Id, context.Vm.SelectedTask?.Task.Id);
        context.Window.UpdateLayout();

        title = context.Window.GetVisualDescendants().OfType<TextBox>()
            .Single(box => AutomationProperties.GetName(box) == "Task title");
        Assert.True(title.IsFocused || title.Focus());
        title.Text = "Focus completed after one click";
        completion = context.Window.GetVisualDescendants().OfType<CheckBox>()
            .Single(box => box is not TaskSelectionCheckBox &&
                box.DataContext is TaskListItemViewModel item && item.Task.Id == task.Id);
        RaisePointerPressed(completion, context.Window, pointer);
        Assert.True(completion.Focus());
        RaisePointerCaptureLost(completion, pointer);
        RaisePointerReleased(completion, context.Window, pointer, handled: true);
        completion.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UntilAsync(async () =>
        {
            var saved = await context.Store.GetTaskAsync(task.Id);
            return saved?.Title == "Focus completed after one click" && saved.IsCompleted;
        });
    });

    [Fact]
    public Task Pointer_completion_canceled_handled_release_saves_deferred_title() => Run(async context =>
    {
        var existing = (await context.Store.GetTaskAsync("task-0"))!;
        var today = DateOnly.FromDateTime(DateTime.Today);
        var task = existing with
        {
            Title = "Focus task",
            ParentId = null,
            PlannedOn = today,
            CompletionState = TaskCompletionState.Open,
        };
        await context.Store.UpsertTaskAsync(task);
        var yesterdayTask = existing with
        {
            Id = "calendar-yesterday",
            Title = "Yesterday only task",
            ParentId = null,
            PlannedOn = today.AddDays(-1),
            CompletionState = TaskCompletionState.Open,
        };
        await context.Store.UpsertTaskAsync(yesterdayTask);
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Calendar));
        context.Vm.SearchText = "Yesterday";
        await context.Vm.ApplySearchAsync();
        context.Vm.SetCalendarDayView(true);
        context.Vm.ToggleCalendarTodayPanel();
        context.Vm.CalendarDay.TodaySearchText = "Focus";
        context.Window.UpdateLayout();

        var todayTask = Assert.Single(context.Vm.CalendarDay.FilteredTodayTasks, item => item.Task.Id == task.Id);
        await context.Vm.SelectTaskAsync(todayTask);
        await Until(() => context.Vm.SelectedTask?.Task.Id == task.Id && !context.Vm.IsUpdatingDetails && !context.Vm.IsBusy);
        var title = context.Window.GetVisualDescendants().OfType<TextBox>()
            .Single(box => AutomationProperties.GetName(box) == "Task title");
        Assert.True(title.Focus());
        title.Text = "Focus saved after handled release";

        var completion = context.Window.GetVisualDescendants().OfType<CheckBox>()
            .Single(box => box is not TaskSelectionCheckBox &&
                box.DataContext is TaskListItemViewModel item && item.Task.Id == task.Id);
        var pointer = new Pointer(1, PointerType.Mouse, isPrimary: true);
        RaisePointerPressed(completion, context.Window, pointer);
        Assert.True(completion.Focus());
        Assert.False(title.IsFocused);
        RaisePointerReleased(context.Window, context.Window, pointer, handled: true);
        await UntilAsync(async () =>
        {
            var saved = await context.Store.GetTaskAsync(task.Id);
            return saved?.Title == "Focus saved after handled release" && !saved.IsCompleted;
        });
        await Until(() => !context.Vm.IsBusy && !context.Vm.IsUpdatingDetails);
    });

    private static PointerPressedEventArgs RaisePointerPressed(InputElement source, Window window, IPointer pointer, Point? rootPosition = null)
    {
        var args = new PointerPressedEventArgs(
            source,
            pointer,
            window,
            rootPosition ?? new Point(),
            1,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
            KeyModifiers.None,
            1)
        {
            RoutedEvent = InputElement.PointerPressedEvent,
        };
        source.RaiseEvent(args);
        return args;
    }

    private static void RaisePointerMoved(InputElement source, Window window, IPointer pointer, Point rootPosition) =>
        source.RaiseEvent(new PointerEventArgs(
            InputElement.PointerMovedEvent,
            source,
            pointer,
            window,
            rootPosition,
            2,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
            KeyModifiers.None)
        {
            RoutedEvent = InputElement.PointerMovedEvent,
        });

    private static void RaisePointerWheelChanged(InputElement source, Window window, IPointer pointer, Point rootPosition, Vector delta) =>
        source.RaiseEvent(new PointerWheelEventArgs(
            source,
            pointer,
            window,
            rootPosition,
            4,
            new PointerPointProperties(),
            KeyModifiers.None,
            delta)
        {
            RoutedEvent = InputElement.PointerWheelChangedEvent,
        });

    private static void RaisePointerReleasedAt(InputElement source, Window window, IPointer pointer, Point rootPosition) =>
        source.RaiseEvent(new PointerReleasedEventArgs(
            source,
            pointer,
            window,
            rootPosition,
            3,
            new PointerPointProperties(),
            KeyModifiers.None,
            MouseButton.Left)
        {
            RoutedEvent = InputElement.PointerReleasedEvent,
        });

    private static void RaisePointerCaptureLost(InputElement source, IPointer pointer) =>
        source.RaiseEvent(new PointerCaptureLostEventArgs(source, pointer)
        {
            RoutedEvent = InputElement.PointerCaptureLostEvent,
        });

    private static void RaisePointerReleased(InputElement source, MainWindow window, IPointer pointer, bool handled) =>
        source.RaiseEvent(new PointerReleasedEventArgs(
            source,
            pointer,
            window,
            new Point(),
            2,
            new PointerPointProperties(),
            KeyModifiers.None,
            MouseButton.Left)
        {
            RoutedEvent = InputElement.PointerReleasedEvent,
            Handled = handled,
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task Create_and_open_preserves_saved_filters_through_shell_events_and_restart(bool completed, bool changeView) => Run(async context =>
    {
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.NextActions));
        var key = $"{context.Vm.SelectedSpace?.SpaceId ?? "all"}|{(completed ? "completed" : "tasks")}|all";
        var label = context.Vm.LabelFilterOptions.First(item => item.LabelId is not null);
        await context.Preferences.UpdateAsync(preferences =>
        {
            preferences.TaskViewSettings[key] = new() { PriorityFilterIndex = 1, RepeatFilterIndex = 2, LabelFilterId = label.LabelId };
            return preferences;
        });
        if (!changeView)
        {
            await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item =>
                item.Kind == (completed ? TaskListKind.Completed : TaskListKind.Open)));
        }
        await Until(() => ListOptionsIdle(context.Window) && !context.Vm.IsBusy);
        var flyout = OpenListOptions(context.Window);

        await context.Vm.CreateTaskAsync(new("Reveal outside current list", "", null, completed ? 4 : 0, 2, null, "", true));
        await Until(() => ListOptionsIdle(context.Window) && !context.Vm.IsBusy);
        Assert.Equal("Reveal outside current list", context.Vm.SelectedTask!.Task.Title);
        Assert.Equal(0, context.Vm.PriorityFilterIndex);
        Assert.Equal(0, context.Vm.RepeatFilterIndex);
        var saved = context.Preferences.Load().TaskViewSettings[key];
        Assert.Equal(1, saved.PriorityFilterIndex);
        Assert.Equal(2, saved.RepeatFilterIndex);
        Assert.Equal(label.LabelId, saved.LabelFilterId);
        flyout.Hide();
        await Until(() => ListOptionsIdle(context.Window) && !context.Vm.IsBusy);
        Assert.Equal(1, context.Preferences.Load().TaskViewSettings[key].PriorityFilterIndex);
        context.Window.Close();
        await Until(() => !context.Window.IsVisible);
        Assert.Equal(1, context.Preferences.Load().TaskViewSettings[key].PriorityFilterIndex);

        var restarted = new MainWindowViewModel(context.Store, new InMemoryCredentialStore(), preferencesStore: context.Preferences);
        var window = new MainWindow(restarted) { Width = 1440, Height = 900 };
        try
        {
            window.Show();
            await Until(() => restarted.StatusMessage.StartsWith("Local data") && !restarted.IsBusy && ListOptionsIdle(window));
            Assert.Equal(1, restarted.PriorityFilterIndex);
            Assert.Equal(2, restarted.RepeatFilterIndex);
            Assert.Equal(label.LabelId, restarted.SelectedLabelFilter?.LabelId);
            var picker = OpenListOptions(window);
            MenuItem Choice(string menu, int index) =>
                picker.Items.OfType<MenuItem>().Single(item => (string?)item.Header == menu).Items.OfType<MenuItem>().ElementAt(index);
            // Ordinary rapid user selections still coalesce and persist after the reveal.
            Choice("Show only priority", 2).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Choice("Repeating tasks", 1).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Choice("Show only label", 0).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await Until(() => ListOptionsIdle(window) && !restarted.IsBusy);
            var updated = context.Preferences.Load().TaskViewSettings[key];
            Assert.Equal(2, updated.PriorityFilterIndex);
            Assert.Equal(1, updated.RepeatFilterIndex);
            Assert.Null(updated.LabelFilterId);
            var nextRestart = new MainWindowViewModel(context.Store, new InMemoryCredentialStore(), preferencesStore: context.Preferences);
            await nextRestart.InitializeAsync();
            Assert.Equal(2, nextRestart.PriorityFilterIndex);
            Assert.Equal(1, nextRestart.RepeatFilterIndex);
            Assert.Null(nextRestart.SelectedLabelFilter?.LabelId);
            picker.Hide();
            await Until(() => ListOptionsIdle(window) && !restarted.IsBusy);
            Assert.Equal(2, context.Preferences.Load().TaskViewSettings[key].PriorityFilterIndex);
            Assert.Equal(1, context.Preferences.Load().TaskViewSettings[key].RepeatFilterIndex);
        }
        finally { window.Close(); }
    });

    private static bool ListOptionsIdle(MainWindow window) =>
        new[] { "_applyingListOptions", "_changingNavigation" }.All(field =>
            !(bool)typeof(MainWindow).GetField(field, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(window)!);

    [Fact]
    public Task Getting_started_commands_sync_feedback_and_narrow_project_toggle_are_reachable() => Run(async context =>
    {
        await context.Preferences.UpdateAsync(value => value with { ShowGetStarted = true });
        await context.Vm.CreateSpaceAsync("Empty workspace");
        await context.Vm.SelectSpaceAsync(context.Vm.EditableSpaceItems.Single(item => item.Title == "Empty workspace"));
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Inbox));
        context.Window.UpdateLayout();
        var banner = context.Window.FindControl<Border>("GetStartedPanel")!;
        Assert.True(banner.IsVisible);
        Click(banner, "Sync");
        await Until(() => context.Vm.SyncNotice == "Connect an app in Settings before syncing." && !context.Vm.IsSyncing);
        Click(banner, "Add task");
        await Until(() => context.Window.OwnedWindows.OfType<AddTaskWindow>().Any());
        Click(context.Window.OwnedWindows.OfType<AddTaskWindow>().Single(), "Cancel");
        Click(banner, "Dismiss");
        await Until(() => !banner.IsVisible);
        Assert.False(context.Preferences.Load().ShowGetStarted);
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
        context.Window.Width = 920; await Task.Delay(100); context.Window.UpdateLayout();
        var projects = context.Window.FindControl<Border>("ProjectsPane")!;
        var command = context.Window.FindControl<Button>("ProjectsCommand")!;
        Assert.True(command.IsVisible, $"Window={context.Window.Bounds}; Workbench={context.Window.FindControl<Grid>("WorkbenchGrid")!.Bounds}; navigation={context.Vm.SelectedNavigation?.Kind}; selected={context.Vm.SelectedTask?.Task.Id}");
        var before = projects.IsVisible;
        command.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.NotEqual(before, projects.IsVisible);
        command.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Assert.Equal(before, projects.IsVisible);
        context.Window.FindControl<Button>("SyncNavigationButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => context.Window.FindControl<ScrollViewer>("SyncWorkspace")!.IsVisible);
        context.Window.UpdateLayout(); context.Vm.ReportStatus(""); Click(context.Window.FindControl<ScrollViewer>("SyncWorkspace")!, "Sync now");
        await Until(() => context.Vm.SyncNotice == "Connect an app in Settings before syncing." && !context.Vm.IsSyncing);
    });

    [Fact]
    public Task Shell_launchers_search_empty_state_and_compact_space_selection_work() => Run(async context =>
    {
        context.Window.GetVisualDescendants().OfType<Button>().First(button => AutomationProperties.GetName(button) == "Add task")
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => context.Window.OwnedWindows.OfType<AddTaskWindow>().Any());
        Click(context.Window.OwnedWindows.OfType<AddTaskWindow>().Single(), "Cancel");
        context.Window.GetVisualDescendants().OfType<Button>().Single(button => AutomationProperties.GetName(button) == "Search tasks and projects")
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => context.Window.OwnedWindows.OfType<GlobalSearchWindow>().Any());
        context.Window.OwnedWindows.OfType<GlobalSearchWindow>().Single().Close();
        var search = context.Window.FindControl<TextBox>("SearchBox")!;
        search.Text = "missing title";
        search.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        await Until(() => context.Vm.Tasks.Count == 0 && !context.Vm.IsBusy);
        context.Window.UpdateLayout();
        Click(context.Window, context.Vm.EmptyStateActionText);
        await Until(() => context.Vm.Tasks.Count == 4 && !context.Vm.IsBusy);
        Assert.Equal("", search.Text);
        await context.Vm.CreateSpaceAsync("Compact destination");
        context.Window.FindControl<Button>("NavigationCollapseButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var trigger = context.Window.FindControl<Button>("CompactSpacePickerButton")!;
        trigger.Flyout!.ShowAt(trigger); context.Window.UpdateLayout();
        var content = (ItemsControl)((Flyout)trigger.Flyout).Content!;
        content.GetVisualDescendants().OfType<Button>().Single(button => button.DataContext is SpaceNavigationItemViewModel { Title: "Compact destination" })
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => context.Vm.SelectedSpace?.Title == "Compact destination" && !context.Vm.IsBusy);
        Assert.False(trigger.Flyout.IsOpen);
        context.Window.FindControl<Button>("SyncNavigationButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => context.Window.FindControl<ScrollViewer>("SyncWorkspace")!.IsVisible);
        Assert.Equal("Sync", context.Preferences.Load().LastView);
    });

    [Fact]
    public Task Projects_defaults_to_all_open_tasks_and_supports_mouse_and_keyboard_selection() => Run(async context =>
    {
        await context.Store.UpsertTaskAsync(new TaskItem { Id = "unfiled", Title = "Unfiled", WorkflowStatus = TaskWorkflowStatus.None });
        await context.Store.UpsertTaskAsync(new TaskItem { Id = "finished", Title = "Finished", ProjectId = "project" });
        await context.Store.CompleteTaskAsync("finished");
        var navigation = context.Window.FindControl<ListBox>("NavigationList")!;
        var projects = context.Window.FindControl<ListBox>("ProjectList")!;
        navigation.SelectedItem = context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Inbox);
        await Until(() => context.Vm.PageTitle == "Inbox" && !context.Vm.IsBusy);
        navigation.SelectedItem = context.Vm.NavigationItems.Single(item => item.Title == "Projects");
        await Until(() => context.Vm.PageTitle == "All tasks" && context.Vm.Tasks.Count == 5 && !context.Vm.IsBusy);
        context.Window.UpdateLayout();
        var allTasks = (ListBoxItem)projects.ContainerFromIndex(0)!;
        var noProject = (ListBoxItem)projects.ContainerFromIndex(1)!;
        var project = (ListBoxItem)projects.ContainerFromIndex(2)!;
        Assert.Equal("All tasks", AutomationProperties.GetName(allTasks));
        Assert.Equal("No project, 1 open task", AutomationProperties.GetName(noProject));
        Assert.Contains("0 Inbox, 4 Next", AutomationProperties.GetName(project));
        Assert.True(allTasks.IsSelected);

        var point = project.TranslatePoint(new Point(20, 20), context.Window)!.Value;
        context.Window.MouseDown(point, MouseButton.Left);
        context.Window.MouseUp(point, MouseButton.Left);
        await Until(() => context.Vm.PageTitle == "Release" && context.Vm.Tasks.Count == 4 && !context.Vm.IsBusy);
        Assert.Equal("Projects", ((NavigationItemViewModel)navigation.SelectedItem!).Title);

        context.Window.KeyPressQwerty(PhysicalKey.ArrowUp, Avalonia.Input.RawInputModifiers.None);
        await Until(() => context.Vm.PageTitle == "No project" && context.Vm.Tasks.Count == 1 && !context.Vm.IsBusy);
        Assert.True(noProject.IsSelected);
        Assert.Equal("unfiled", Assert.Single(context.Vm.Tasks).Task.Id);
        Assert.Equal("None", Assert.Single(context.Vm.TaskEntries, entry => entry.IsHeader).GroupTitle);

        context.Window.KeyPressQwerty(PhysicalKey.ArrowUp, Avalonia.Input.RawInputModifiers.None);
        await Until(() => context.Vm.PageTitle == "All tasks" && context.Vm.Tasks.Count == 5 && !context.Vm.IsBusy);
        Assert.True(allTasks.IsSelected);
        Assert.Contains(context.Vm.Tasks, task => task.Task.Id == "unfiled");
        Assert.DoesNotContain(context.Vm.Tasks, task => task.Task.Id == "finished");
    });

    [Fact]
    public Task Project_navigation_group_collapse_and_row_completion_preserve_the_selected_task() => Run(async context =>
    {
        var projectList = context.Window.FindControl<ListBox>("ProjectList")!;
        projectList.SelectedItem = context.Vm.ProjectItems.Single(item => item.Project.Id == "project");
        await Until(() => context.Vm.SelectedProject?.Project.Id == "project" && !context.Vm.IsBusy);
        Assert.Equal(4, context.Vm.Tasks.Count);
        context.Vm.GroupIndex = 1;
        await context.Vm.ApplyListOptionsAsync(); context.Window.UpdateLayout();
        var list = context.Window.FindControl<ListBox>("TaskList")!;
        var header = list.GetVisualDescendants().OfType<Button>().First(button => button.DataContext is TaskListEntryViewModel { IsHeader: true });
        var before = context.Vm.TaskEntries.Count;
        header.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.True(context.Vm.TaskEntries.Count < before);
        context.Window.UpdateLayout();
        list.GetVisualDescendants().OfType<Button>().First(button => button.DataContext is TaskListEntryViewModel { IsHeader: true })
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(before, context.Vm.TaskEntries.Count);
        context.Window.UpdateLayout();
        list.GetVisualDescendants().OfType<CheckBox>().Single(box => AutomationProperties.GetName(box) == "Complete Control test 0")
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UntilAsync(async () => (await context.Store.GetTaskAsync("task-0"))!.IsCompleted);
    });

    [Fact]
    public Task Inspector_status_project_move_and_delete_controls_persist_changes() => Run(async context =>
    {
        // The status row sets the workflow status only. The ring completes. Neither changes the other.
        foreach (var (choice, completeFirst, expected) in new[] { ("Inbox", false, TaskWorkflowStatus.Inbox), ("Next", false, TaskWorkflowStatus.Next),
            ("Waiting For", false, TaskWorkflowStatus.Waiting), ("Someday", false, TaskWorkflowStatus.Someday), ("None", true, TaskWorkflowStatus.None) })
        {
            var task = (await context.Store.GetTaskAsync("task-0"))!;
            await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == (task.IsCompleted ? TaskListKind.Completed : TaskListKind.Open)));
            await context.Vm.SelectTaskAsync(context.Vm.Tasks.Single(item => item.Task.Id == "task-0"));
            await Task.Delay(60); context.Window.UpdateLayout();
            var detailsPane = context.Window.FindControl<Border>("DetailsPane")!;
            if (completeFirst)
            {
                detailsPane.GetVisualDescendants().OfType<StatusRing>().Single().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await UntilAsync(async () => (await context.Store.GetTaskAsync("task-0"))!.IsCompleted);
                await Until(() => !context.Vm.IsBusy && !context.Vm.IsUpdatingDetails);
                Assert.Equal(TaskWorkflowStatus.Someday, (await context.Store.GetTaskAsync("task-0"))!.WorkflowStatus);
                await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Completed));
                await context.Vm.SelectTaskAsync(context.Vm.Tasks.Single(item => item.Task.Id == "task-0"));
                await Task.Delay(60); context.Window.UpdateLayout();
                Assert.Equal(TaskWorkflowStatus.Someday, detailsPane.GetVisualDescendants().OfType<StatusPicker>().Single().SelectedStatus);
            }
            var before = (await context.Store.GetTaskAsync("task-0"))!;
            detailsPane.GetVisualDescendants().OfType<StatusPicker>().Single().ChoiceButtons
                .Single(button => AutomationProperties.GetName(button) == choice).IsChecked = true;
            await UntilAsync(async () => (await context.Store.GetTaskAsync("task-0"))!.WorkflowStatus == expected);
            await Until(() => !context.Vm.IsBusy && !context.Vm.IsUpdatingDetails);
            var after = (await context.Store.GetTaskAsync("task-0"))!;
            Assert.Equal(before.IsCompleted, after.IsCompleted);
            Assert.Equal(before.ProjectId, after.ProjectId);
        }
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Completed));
        await context.Vm.SelectTaskAsync(context.Vm.Tasks.Single(item => item.Task.Id == "task-0"));
        context.Window.UpdateLayout();
        var pane = context.Window.FindControl<Border>("DetailsPane")!;
        pane.GetVisualDescendants().OfType<Button>().Single(button => AutomationProperties.GetName(button) == "Find or create project")
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => context.Window.OwnedWindows.OfType<ProjectPickerWindow>().Any());
        var picker = context.Window.OwnedWindows.OfType<ProjectPickerWindow>().Single();
        picker.FindControl<ListBox>("ProjectsList")!.SelectedIndex = 0;
        Click(picker, "Choose");
        await UntilAsync(async () => (await context.Store.GetTaskAsync("task-0"))!.ProjectId is null);
        await context.Vm.CreateSpaceAsync("Move destination");
        context.Window.ClickEditorMoreMenuItem("Move destination");
        var destination = context.Vm.EditableSpaceItems.Single(item => item.Title == "Move destination");
        await UntilAsync(async () => (await context.Store.GetTaskAsync("task-0"))!.SpaceId == destination.SpaceId);
        await Until(() => !context.Vm.IsBusy);
        await context.Vm.SelectSpaceAsync(destination);
        await context.Vm.SelectTaskAsync(context.Vm.Tasks.Single(item => item.Task.Id == "task-0"));
        await context.Store.UpsertTaskAsync(new TaskItem
        {
            Id = "delete-child", Title = "Subtask", ParentId = "task-0", SpaceId = destination.SpaceId!,
        });
        context.Window.ClickEditorMoreMenuItem("Delete");
        await Until(() => context.Window.OwnedWindows.OfType<ConfirmWindow>().Any());
        Click(context.Window.OwnedWindows.OfType<ConfirmWindow>().Single(), "Cancel");
        Assert.NotNull(await context.Store.GetTaskAsync("task-0"));
        context.Window.ClickEditorMoreMenuItem("Delete");
        await Until(() => context.Window.OwnedWindows.OfType<ConfirmWindow>().Any());
        Click(context.Window.OwnedWindows.OfType<ConfirmWindow>().Single(), "Delete");
        await UntilAsync(async () => await context.Store.GetTaskAsync("task-0") is null);
    });

    [Fact]
    public Task Routing_rule_settings_add_edit_cancel_and_delete_update_the_list() => Run(async context =>
    {
        context.Window.FindControl<Button>("SettingsNavigationButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var settings = context.Window.FindControl<ScrollViewer>("SettingsWorkspace")!;
        await Until(() => settings.IsVisible); await context.Window.ShowSettingsSectionAsync("ConnectedApps");
        foreach (var expander in settings.GetVisualDescendants().OfType<Expander>()) expander.IsExpanded = true;
        context.Window.UpdateLayout();
        Click(settings, "Add rule");
        await Until(() => context.Window.OwnedWindows.OfType<TodoistRoutingRuleWindow>().Any());
        var dialog = context.Window.OwnedWindows.OfType<TodoistRoutingRuleWindow>().Single();
        dialog.FindControl<TextBox>("LabelBox")!.Text = "review";
        Click(dialog, "Save");
        await Until(() => context.Vm.TodoistRoutingRules.Count == 1 && !context.Vm.IsBusy);
        context.Window.UpdateLayout(); Click(settings, "Edit");
        await Until(() => context.Window.OwnedWindows.OfType<TodoistRoutingRuleWindow>().Any());
        dialog = context.Window.OwnedWindows.OfType<TodoistRoutingRuleWindow>().Single();
        Assert.Equal("review", dialog.FindControl<TextBox>("LabelBox")!.Text);
        dialog.FindControl<TextBox>("LabelBox")!.Text = "release"; Click(dialog, "Save");
        await Until(() => context.Vm.TodoistRoutingRules.Single().LabelText.Contains("release") && !context.Vm.IsBusy);
        context.Window.UpdateLayout(); Click(settings, "Delete");
        await Until(() => context.Window.OwnedWindows.OfType<ConfirmWindow>().Any());
        Click(context.Window.OwnedWindows.OfType<ConfirmWindow>().Single(), "Cancel");
        Assert.Single(context.Vm.TodoistRoutingRules);
        Click(settings, "Delete");
        await Until(() => context.Window.OwnedWindows.OfType<ConfirmWindow>().Any());
        Click(context.Window.OwnedWindows.OfType<ConfirmWindow>().Single(), "Delete");
        await Until(() => context.Vm.TodoistRoutingRules.Count == 0);
    });

    [Fact]
    public Task Disconnected_cloud_backup_controls_recover_from_error_and_cancel() => Run(async context =>
    {
        context.Window.FindControl<Button>("SettingsNavigationButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var settings = context.Window.FindControl<ScrollViewer>("SettingsWorkspace")!;
        await Until(() => settings.IsVisible); context.Window.UpdateLayout();
        var automatic = settings.GetVisualDescendants().OfType<ToggleSwitch>().Single(toggle => Equals(toggle.Content, "Automatic OneDrive backup"));
        automatic.IsChecked = true;
        await Until(() => automatic.IsChecked == false && context.Vm.StatusMessage.Contains("Connect a OneDrive account first"));
        Assert.False(context.Preferences.Load().OneDriveEnabled);
        Assert.False(FindButton(settings, "Back up now").IsEnabled);
        Assert.False(FindButton(settings, "Refresh").IsEffectivelyVisible);
        Assert.Contains(context.Vm.RestoreBackups, row => row.Heading == "Connect a OneDrive account to see backups.");
        Assert.Empty(context.Vm.CloudBackups);
        Assert.True(context.Vm.IsStatusMessagePersistent);
        var encryption = settings.GetVisualDescendants().OfType<ToggleSwitch>().Single(toggle => Equals(toggle.Content, "Encrypt backups with a passphrase"));
        encryption.IsChecked = true;
        await Until(() => context.Window.OwnedWindows.Any(window => window.Title == "Backup passphrase"));
        Click(context.Window.OwnedWindows.Single(window => window.Title == "Backup passphrase"), "Cancel");
        await Until(() => encryption.IsChecked == false);
        Assert.False(context.Vm.OneDriveEncrypted);
    });

    [Theory]
    [InlineData("Done")]
    [InlineData("Open issue")]
    [InlineData("Replace link")]
    [InlineData("Remove link")]
    public Task GitHub_link_dialog_actions_preserve_tasks_and_report_missing_connection(string action) => Run(async context =>
    {
        await context.Store.UpsertTaskExternalLinkAsync(new TaskExternalLinkInfo
        {
            Id = "link", TaskId = "task-0", IntegrationId = IntegrationIds.GitHub, ExternalId = "invalid-link",
            Kind = TaskExternalLinkKinds.Issue, DisplayName = "example/repo#1", Url = "http://invalid.example/",
        });
        await context.Vm.SelectTaskAsync(context.Vm.Tasks.Single(item => item.Task.Id == "task-0"));
        context.Window.UpdateLayout();
        context.Window.ClickEditorMoreMenuItem(context.Vm.GitHubActionText);
        await Until(() => context.Window.OwnedWindows.Any(window => window.Title == "GitHub issue"));
        var dialog = context.Window.OwnedWindows.Single(window => window.Title == "GitHub issue");
        Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), text => text.Text!.Contains("cannot access this issue"));
        Click(dialog, action);
        await Until(() => !dialog.IsVisible);
        if (action == "Remove link") await UntilAsync(async () => (await context.Store.GetTaskExternalLinksAsync("task-0")).Count == 0);
        else Assert.Single(await context.Store.GetTaskExternalLinksAsync("task-0"));
        if (action == "Replace link") await UntilAsync(
            () => Task.FromResult(context.Vm.StatusMessage == "Connect GitHub in Settings first."),
            () => $"Replace link feedback: {context.Vm.StatusMessage}; selected task: {context.Vm.SelectedTask?.Task.Id}; busy: {context.Vm.IsBusy}");
        Assert.NotNull(await context.Store.GetTaskAsync("task-0"));
    });

    [Fact]
    public Task GitHub_action_opens_existing_link_before_selection_loads_it() => Run(async context =>
    {
        foreach (var taskId in new[] { "task-0", "task-1" })
            await context.Store.UpsertTaskExternalLinkAsync(new TaskExternalLinkInfo
            {
                Id = $"link-{taskId}", TaskId = taskId, IntegrationId = IntegrationIds.GitHub,
                ExternalId = "invalid-link", DisplayName = taskId,
            });
        await context.Vm.SelectTaskAsync(context.Vm.Tasks.Single(item => item.Task.Id == "task-0"));
        Assert.Equal("link-task-0", context.Vm.SelectedGitHubLink?.Id);

        context.Vm.SelectedTask = context.Vm.Tasks.Single(item => item.Task.Id == "task-1");
        Assert.Null(context.Vm.SelectedGitHubLink);
        context.Window.FindEditorControl<MenuItem>("DetailGitHubMenuItem")!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

        await Until(() => context.Window.OwnedWindows.Any(window => window.Title == "GitHub issue"));
        var dialog = context.Window.OwnedWindows.Single(window => window.Title == "GitHub issue");
        Assert.Equal("link-task-1", context.Vm.SelectedGitHubLink?.Id);
        Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "task-1");
        Click(dialog, "Done");
    });

    [Fact]
    public Task Legacy_settings_space_and_provider_buttons_validate_and_preserve_local_tasks() => Run(async context =>
    {
        var settings = new Desktop.Settings.SettingsWindow(context.Vm); settings.Show(context.Window);
        await Task.Delay(50); settings.UpdateLayout();
        var input = settings.FindControl<TextBox>("NewSpaceBox")!;
        input.Text = "Legacy destination";
        input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        await Until(() => context.Vm.EditableSpaceItems.Any(item => item.Title == "Legacy destination") && !context.Vm.IsBusy);
        Assert.Equal("", input.Text);
        input.Text = "Button destination"; Click(settings, "Add space");
        await Until(() => context.Vm.EditableSpaceItems.Any(item => item.Title == "Button destination") && !context.Vm.IsBusy);
        settings.UpdateLayout();
        settings.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Rename") &&
            button.DataContext is SpaceNavigationItemViewModel { Title: "Legacy destination" }).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => settings.OwnedWindows.OfType<TextPromptWindow>().Any());
        var prompt = settings.OwnedWindows.OfType<TextPromptWindow>().Single();
        prompt.FindControl<TextBox>("ValueBox")!.Text = "Legacy renamed"; Click(prompt, "Save");
        await Until(() => context.Vm.EditableSpaceItems.Any(item => item.Title == "Legacy renamed") && !context.Vm.IsBusy);
        settings.UpdateLayout();
        settings.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Archive") &&
            button.DataContext is SpaceNavigationItemViewModel { Title: "Legacy renamed" }).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => settings.OwnedWindows.OfType<ConfirmWindow>().Any());
        Click(settings.OwnedWindows.OfType<ConfirmWindow>().Single(), "Archive");
        await Until(() => !context.Vm.EditableSpaceItems.Any(item => item.Title == "Legacy renamed") && !context.Vm.IsBusy);
        foreach (var button in settings.GetVisualDescendants().OfType<Button>().Where(button => Equals(button.Content, "Connect")).ToArray())
        {
            context.Vm.ReportStatus(""); button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => context.Vm.StatusMessage.Contains("token", StringComparison.OrdinalIgnoreCase));
        }
        foreach (var button in settings.GetVisualDescendants().OfType<Button>().Where(button => Equals(button.Content, "Disconnect")).ToArray())
        {
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => settings.OwnedWindows.OfType<ConfirmWindow>().Any());
            Click(settings.OwnedWindows.OfType<ConfirmWindow>().Single(), "Disconnect");
            await Until(() => !context.Vm.IsBusy);
        }
        var repo = settings.GetVisualDescendants().OfType<TextBox>().Single(box => AutomationProperties.GetName(box) == "Default GitHub repository");
        repo.Text = "invalid"; Click(settings, "Save repository");
        await Until(() => context.Vm.IsStatusMessagePersistent);
        Assert.NotNull(await context.Store.GetTaskAsync("task-0"));
        Click(settings, "Close");
    });

    [Fact]
    public Task Open_task_shows_back_only_when_it_covers_the_list() => Run(async context =>
    {
        await context.Vm.SelectTaskAsync(context.Vm.Tasks.Single(item => item.Task.Id == "task-0"));
        foreach (var (width, covers) in new[] { (920d, true), (1440d, false) })
        {
            context.Window.Width = width;
            await Task.Delay(60); context.Window.UpdateLayout();
            Assert.Equal(covers, context.Window.FindEditorControl<Button>("DetailBackButton")!.IsVisible);
            Assert.Equal(!covers, context.Window.FindEditorControl<Button>("DetailCloseButton")!.IsVisible);
        }
        context.Window.Width = 920;
        await Task.Delay(60); context.Window.UpdateLayout();
        context.Window.FindEditorControl<Button>("DetailBackButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => !context.Vm.HasSelectedTask);
    });

    [Fact]
    public Task Status_row_arrow_keys_choose_and_save_without_changing_project_or_completion() => Run(async context =>
    {
        await context.Vm.SelectTaskAsync(context.Vm.Tasks.Single(item => item.Task.Id == "task-0"));
        await Task.Delay(60); context.Window.UpdateLayout();
        var before = (await context.Store.GetTaskAsync("task-0"))!;
        var picker = context.Window.FindEditorControl<StatusPicker>("DetailStatusPicker")!;
        Assert.Equal("Status: " + StatusPicker.Label(before.WorkflowStatus), AutomationProperties.GetName(picker.LineButton));
        var buttons = picker.ChoiceButtons.ToArray();
        Assert.Equal(new[] { "Inbox", "Next", "Waiting For", "Someday", "None" }, buttons.Select(AutomationProperties.GetName));
        Assert.Single(buttons, button => button.IsTabStop);
        var start = Array.FindIndex(buttons, button => button.IsChecked == true);
        picker.ChoicesPanel.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Right });
        var expected = StatusPicker.Choices[(start + 1) % buttons.Length];
        await UntilAsync(async () => (await context.Store.GetTaskAsync("task-0"))!.WorkflowStatus == expected);
        var after = (await context.Store.GetTaskAsync("task-0"))!;
        Assert.Equal(before.ProjectId, after.ProjectId);
        Assert.Equal(before.IsCompleted, after.IsCompleted);
        Assert.True(buttons[(start + 1) % buttons.Length].IsTabStop);
        Assert.Equal("Status: " + StatusPicker.Label(expected), AutomationProperties.GetName(picker.LineButton));
    });

    [Fact]
    public Task Unset_details_hide_behind_add_detail_and_stay_once_shown() => Run(async context =>
    {
        var task = context.Vm.Tasks.First(item => item.Task.DeadlineOn is null && item.Task.DeadlineAt is null);
        await context.Vm.SelectTaskAsync(task);
        await Task.Delay(120); context.Window.UpdateLayout();
        var deadlineLine = context.Window.FindEditorControl<Control>("DetailDeadlineLine")!;
        var addDetail = context.Window.FindEditorControl<Button>("DetailAddDetailButton")!;
        Assert.False(deadlineLine.IsVisible);
        Assert.True(addDetail.IsVisible);
        Assert.Equal(context.Vm.DetailDate is not null, context.Window.FindEditorControl<Control>("DetailDateLine")!.IsVisible);

        var menu = (MenuFlyout)addDetail.Flyout!;
        var item = menu.Items.OfType<MenuItem>().Single(entry => Equals(entry.Header, "Deadline"));
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await Until(() => deadlineLine.IsVisible);
        Assert.DoesNotContain(menu.Items.OfType<MenuItem>(), entry => Equals(entry.Header, "Deadline"));

        // A shown detail stays while the task is open, even when still empty.
        context.Vm.DetailPriorityIndex = context.Vm.DetailPriorityIndex;
        await Task.Delay(120);
        Assert.True(deadlineLine.IsVisible);

        // Another task starts again from its own set details.
        await context.Vm.SelectTaskAsync(context.Vm.Tasks.First(other => other.Task.Id != task.Task.Id && other.Task.DeadlineOn is null && other.Task.DeadlineAt is null));
        await Until(() => !deadlineLine.IsVisible);
    });

    [Fact]
    public Task Set_details_always_show_their_line() => Run(async context =>
    {
        var task = context.Vm.Tasks.First();
        await context.Vm.SelectTaskAsync(task);
        await Task.Delay(120);
        var deadlineLine = context.Window.FindEditorControl<Control>("DetailDeadlineLine")!;
        context.Vm.DetailDeadline = DateTimeOffset.Now.Date.AddDays(3);
        await Until(() => deadlineLine.IsVisible);
        context.Vm.DetailDeadline = null;
        await Task.Delay(120);
        Assert.True(deadlineLine.IsVisible);
    });

    [Fact]
    public Task Changed_open_task_keeps_its_row_until_closed() => Run(async context =>
    {
        var existing = (await context.Store.GetTaskAsync("task-0"))!;
        var task = existing with
        {
            Id = "kept-row-task", Title = "Water the seedlings", CompletionState = TaskCompletionState.Open,
            PlannedOn = DateOnly.FromDateTime(DateTime.Today), ScheduledStart = null, ScheduledEnd = null,
        };
        await context.Store.UpsertTaskAsync(task);
        await context.Vm.SelectNavigationAsync(context.Vm.NavigationItems.Single(item => item.Kind == TaskListKind.Today));
        await context.Vm.SelectTaskAsync(context.Vm.Tasks.Single(item => item.Task.Id == task.Id));
        var index = context.Vm.Tasks.IndexOf(context.Vm.SelectedTask!);

        context.Vm.DetailDate = DateTimeOffset.Now.Date.AddDays(1);
        Assert.True(await context.Vm.SaveSelectedAsync());
        await context.Vm.RefreshExternalTaskChangesAsync();
        var kept = Assert.Single(context.Vm.Tasks, item => item.Task.Id == task.Id);
        Assert.Equal(DateOnly.FromDateTime(DateTime.Today.AddDays(1)), kept.Task.PlannedOn);
        // It keeps its place, so Up and Down still reach its neighbours.
        Assert.Equal(index, context.Vm.Tasks.IndexOf(kept));

        await context.Vm.SelectTaskAsync(context.Vm.Tasks.First(item => item.Task.Id != task.Id));
        await Until(() => context.Vm.Tasks.All(item => item.Task.Id != task.Id));
    });

    [Fact]
    public Task Notes_read_formatted_and_show_the_markdown_as_typed_while_editing() => Run(async context =>
    {
        const string notes = "## Context\nThe grant closes on **31 January**.\n\n- [x] Land agreement\n- [ ] Budget\n\n" +
            "Form: [grant page](https://example.org/grant), <https://example.org/plain>, [script](javascript:alert(1)) and [file](file:///etc/passwd)";
        var task = (await context.Store.GetTaskAsync("task-0"))!;
        await context.Store.UpsertTaskAsync(task with { Notes = notes });
        await context.Vm.ApplySearchAsync();
        context.Window.FindControl<ListBox>("TaskList")!.SelectedItem = context.Vm.TaskEntries.Single(item => item.Task?.Task.Id == "task-0");
        await Until(() => context.Vm.SelectedTask?.Task.Id == "task-0" && !context.Vm.IsBusy && !context.Vm.IsUpdatingDetails);
        context.Window.UpdateLayout();
        var editor = context.Window.FindControl<TaskEditorView>("TaskEditor")!;
        T Find<T>(string name) where T : Control => editor.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);
        var box = Find<TextBox>("DetailNotesBox");
        var reader = Find<Border>("DetailNotesReader");
        var view = Find<MarkdownView>("DetailNotesView");

        Assert.True(reader.IsVisible);
        Assert.Equal(0, box.Opacity);
        var heading = view.GetVisualDescendants().OfType<TextBlock>().First();
        Assert.Contains("markdown-heading", heading.Classes);
        Assert.Equal("Context", heading.Inlines!.Text);
        Assert.DoesNotContain(view.GetVisualDescendants().OfType<TextBlock>(), text => (text.Inlines?.Text ?? text.Text ?? "").Contains("**"));
        // Only web and mail links open.
        Assert.Equal(["https://example.org/grant", "https://example.org/plain"], view.Links.Select(uri => uri.AbsoluteUri));

        // Focusing the notes (Tab or code) shows the Markdown exactly as typed.
        Assert.True(box.Focus());
        context.Window.UpdateLayout();
        Assert.False(reader.IsVisible);
        Assert.Equal(1, box.Opacity);
        Assert.Equal(notes, box.Text);

        // Leaving the notes reads them formatted again, and the stored text is unchanged.
        Assert.True(editor.GetVisualDescendants().OfType<TextBox>().Single(text => AutomationProperties.GetName(text) == "Task title").Focus());
        context.Window.UpdateLayout();
        Assert.True(reader.IsVisible);
        Assert.Equal(notes, (await context.Store.GetTaskAsync("task-0"))!.Notes);
    });

    [Fact]
    public Task Weekly_review_keeps_projects_beside_an_open_task_and_shrinks_only_the_sidebar() => Run(async context =>
    {
        var window = context.Window;
        window.Width = 1540;
        await Until(() => window.ClientSize.Width == 1540);
        var shell = window.FindControl<Grid>("ShellGrid")!;
        var projectsPane = window.FindControl<Border>("ProjectsPane")!;
        await context.Vm.SelectProjectAsync(context.Vm.ProjectItems.Single(item => item.Project.Id == "project"));
        context.Vm.GroupIndex = 2;
        await context.Vm.ApplyListOptionsAsync();
        await Until(() => !context.Vm.IsBusy && context.Vm.TaskEntries.Count > 0);
        // A project's own list doesn't repeat its name as a group heading.
        Assert.DoesNotContain(context.Vm.TaskEntries, entry => entry.IsHeader);

        await context.Vm.SelectTaskAsync(context.Vm.Tasks.First());
        window.UpdateLayout();
        Assert.True(projectsPane.IsVisible);
        Assert.True(projectsPane.Bounds.Width >= 380);
        Assert.True(window.FindControl<Border>("DetailsPane")!.IsVisible);
        Assert.Contains("navigation-compact", shell.Classes);

        // The sidebar button opens the sidebar again during the review, and closes it again.
        var collapse = window.FindControl<Button>("NavigationCollapseButton")!;
        collapse.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.DoesNotContain("navigation-compact", shell.Classes);
        collapse.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Contains("navigation-compact", shell.Classes);

        window.FindControl<TaskEditorView>("TaskEditor")!.GetVisualDescendants().OfType<Button>()
            .Single(button => button.Name == "DetailCloseButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => !context.Vm.HasSelectedTask);
        window.UpdateLayout();
        Assert.DoesNotContain("navigation-compact", shell.Classes);
        Assert.True(projectsPane.IsVisible);
    });

    [Fact]
    public void Project_without_next_or_waiting_tasks_is_marked_as_having_no_next_action()
    {
        var project = new ProjectItem { Id = "p", Name = "Stalled" };
        Assert.True(new ProjectNavigationItemViewModel(project, 2, new OpenWorkflowCounts(0, 1, 0, 0, 1)).LacksNextAction);
        Assert.False(new ProjectNavigationItemViewModel(project, 2, new OpenWorkflowCounts(0, 1, 1, 0, 0)).LacksNextAction);
        // Waiting on someone else isn't stalled.
        Assert.False(new ProjectNavigationItemViewModel(project, 1, new OpenWorkflowCounts(0, 0, 0, 1, 0)).LacksNextAction);
        // A task tied to a day (a dated repeat with no status, say) keeps the project moving.
        Assert.False(new ProjectNavigationItemViewModel(project, 1, new OpenWorkflowCounts(1, 0, 0, 0, 0, Dated: 1)).LacksNextAction);
        Assert.False(new ProjectNavigationItemViewModel(project, 2, new OpenWorkflowCounts(0, 1, 0, 0, 1, Dated: 1)).LacksNextAction);
        // An active project with no open tasks at all is the most stuck kind.
        Assert.True(new ProjectNavigationItemViewModel(project, 0, default).LacksNextAction);
        Assert.False(new ProjectNavigationItemViewModel(project with { Status = ProjectLifecycleStates.Completed }, 2, default).LacksNextAction);
        Assert.False(new NoProjectPaneRow().LacksNextAction);
    }
}
