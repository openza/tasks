using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Openza.Tasks.Desktop.ViewModels;
using Openza.Tasks.Desktop.Views;

namespace Openza.Tasks.Desktop.Shell;

public sealed partial class MainWindow
{
    private (Vector List, Vector Timeline, Vector Today, TaskListViewportAnchor? Anchor) _projectJumpOffsets;
    private bool _showProjectJumpList;

    private async void OnRowGoToProjectClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: TaskListEntryViewModel { Task: { } task } })
            await GoToTaskProjectAsync(task);
    }

    async void ITaskEditorHost.OnDetailGoToProjectClicked(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedTask is { } task)
            await GoToTaskProjectAsync(task);
    }

    private void OnTaskRowContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (e.Source is not Visual source)
            return;

        var row = source as ListBoxItem ?? source.FindAncestorOfType<ListBoxItem>();
        if (row is null && ReferenceEquals(source, TaskList) && !e.TryGetPosition(TaskList, out _) &&
            TaskList.SelectedItem is TaskListEntryViewModel entry)
            row = TaskList.ContainerFromItem(entry) as ListBoxItem;
        if (row?.DataContext is not TaskListEntryViewModel { Task: not null } rowEntry || ViewModel.IsRecentlyDeletedView)
            return;
        var menu = BuildRowMenu(row, rowEntry);
        menu.Placement = e.TryGetPosition(row, out _) ? PlacementMode.Pointer : PlacementMode.Bottom;
        menu.Open(row);
        e.Handled = true;
    }

    private async void OnCalendarGoToProjectRequested(object? sender, TaskListItemViewModel task) =>
        await GoToTaskProjectAsync(task);

    private async Task GoToTaskProjectAsync(TaskListItemViewModel task)
    {
        if (_changingNavigation || ViewModel.CanReturnFromProject)
            return;

        var scroll = TaskList.Scroll as ScrollViewer;
        var offsets = (scroll?.Offset ?? default, CalendarDayView.TimelineOffset, CalendarDayView.TodayOffset,
            scroll is { Offset.Y: > 0 } && TaskList.IsEffectivelyVisible ? CaptureTaskListViewportAnchor(scroll) : null);
        var jumped = false;
        await NavigateTaskProjectAsync(async () =>
        {
            if (!await ViewModel.GoToTaskProjectAsync(task) || !ViewModel.CanReturnFromProject)
                return;

            _projectJumpOffsets = offsets;
            _showProjectJumpList = true;
            UpdateConnectedPaneForCurrentView(autoOpen: true);
            UpdateWorkbenchLayout();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ViewModel.SelectedTask is { } selected && TaskEntriesItem(selected.Task.Id) is { } entry)
                {
                    TaskList.SelectedItem = entry;
                    TaskList.ScrollIntoView(entry);
                }
            }, DispatcherPriority.Loaded);
            jumped = true;
        });

        // Focus Back only once the jump has fully finished. While it is still finishing,
        // OnProjectBackClicked ignores clicks, so an earlier focus let Enter on Back do nothing.
        if (jumped && ViewModel.CanReturnFromProject && !_changingNavigation)
            ProjectBackButton.Focus();
    }

    private async void OnProjectBackClicked(object? sender, RoutedEventArgs e)
    {
        if (_changingNavigation || !ViewModel.CanReturnFromProject)
            return;

        var offsets = _projectJumpOffsets;
        var restoreList = false;
        await NavigateTaskProjectAsync(async () =>
        {
            if (!await ViewModel.ReturnFromTaskProjectAsync())
                return;

            _showProjectJumpList = false;
            UpdateConnectedPaneForCurrentView(autoOpen: true);
            UpdateWorkbenchLayout();
            TaskList.SelectedItem = TaskEntriesItem(ViewModel.SelectedTask?.Task.Id);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ViewModel.IsCalendarTimelineView)
                {
                    CalendarDayView.TimelineOffset = offsets.Timeline;
                    CalendarDayView.TodayOffset = offsets.Today;
                    (ViewModel.IsCalendarWeekView ? CalendarWeekViewButton : CalendarDayViewButton).Focus();
                }
                else
                {
                    (TaskListPane.IsVisible ? TaskList : NavigationList).Focus();
                    restoreList = true;
                }
            }, DispatcherPriority.Loaded);
        }, () =>
        {
            if (restoreList && TaskList.Scroll is ScrollViewer scroll)
                RestoreTaskListViewport(scroll, offsets.List, offsets.Anchor);
        });
    }

    private TaskListViewportAnchor? CaptureTaskListViewportAnchor(ScrollViewer scroll) =>
        TaskList.GetRealizedContainers()
            .Select(row => (Row: row, Y: row.TranslatePoint(default, scroll)?.Y))
            .Where(item => item.Y is { } y && y < scroll.Viewport.Height && y + item.Row.Bounds.Height > 0 &&
                item.Row.DataContext is TaskListEntryViewModel)
            .OrderBy(item => item.Y)
            .Select(item =>
            {
                var entry = (TaskListEntryViewModel)item.Row.DataContext!;
                return new TaskListViewportAnchor(entry.Task?.Task.Id, entry.GroupKey, item.Y!.Value);
            })
            .FirstOrDefault();

    private void RestoreTaskListViewport(ScrollViewer scroll, Vector offset, TaskListViewportAnchor? anchor)
    {
        UpdateLayout();
        scroll.Offset = offset;
        if (anchor is null)
            return;

        // The virtualized list estimates row positions when rebuilt, so an offset alone can land on a different row.
        var entry = ViewModel.TaskEntries.FirstOrDefault(item =>
            item.GroupKey == anchor.GroupKey && item.Task?.Task.Id == anchor.TaskId);
        if (entry is null)
            return;

        UpdateLayout();
        if (TaskList.ContainerFromItem(entry) is null)
        {
            TaskList.ScrollIntoView(entry);
            UpdateLayout();
        }
        if (TaskList.ContainerFromItem(entry)?.TranslatePoint(default, scroll) is { } position)
            scroll.Offset = new Vector(scroll.Offset.X, scroll.Offset.Y + position.Y - anchor.Y);
    }

    private sealed record TaskListViewportAnchor(string? TaskId, string GroupKey, double Y);

    private async Task NavigateTaskProjectAsync(Func<Task> navigate, Action? afterAutoScroll = null)
    {
        _changingNavigation = true;
        _changingTaskSelection = true;
        _changingListFilters = true;
        var autoScroll = TaskList.AutoScrollToSelectedItem;
        TaskList.AutoScrollToSelectedItem = false;
        await _taskSelectionGate.WaitAsync();
        try
        {
            if (await ViewModel.SaveSelectedAsync())
            {
                _taskSearchTimer.Stop();
                await navigate();
                TaskList.AutoScrollToSelectedItem = autoScroll;
                if (afterAutoScroll is not null)
                    await Dispatcher.UIThread.InvokeAsync(afterAutoScroll, DispatcherPriority.Input);
            }
        }
        finally
        {
            TaskList.AutoScrollToSelectedItem = autoScroll;
            _changingListFilters = false;
            _changingTaskSelection = false;
            _changingNavigation = false;
            _taskSelectionGate.Release();
        }

        await ShowWantedListAsync();
    }
}
