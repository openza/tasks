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
    private (Vector List, Vector Timeline, Vector Today) _projectJumpOffsets;
    private bool _showProjectJumpList;

    private async void OnRowGoToProjectClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: TaskListEntryViewModel { Task: { } task } })
            await GoToTaskProjectAsync(task);
    }

    private async void OnDetailGoToProjectClicked(object? sender, RoutedEventArgs e)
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
        if (row?.DataContext is TaskListEntryViewModel { Task: { } task })
            TaskProjectMenu.Open(row, e, task, async () => await GoToTaskProjectAsync(task));
    }

    private async void OnCalendarGoToProjectRequested(object? sender, TaskListItemViewModel task) =>
        await GoToTaskProjectAsync(task);

    private async Task GoToTaskProjectAsync(TaskListItemViewModel task)
    {
        if (_changingNavigation || ViewModel.CanReturnFromProject)
            return;

        var offsets = ((TaskList.Scroll as ScrollViewer)?.Offset ?? default, CalendarDayView.TimelineOffset, CalendarDayView.TodayOffset);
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
                ProjectBackButton.Focus();
            }, DispatcherPriority.Loaded);
        });
    }

    private async void OnProjectBackClicked(object? sender, RoutedEventArgs e)
    {
        if (_changingNavigation || !ViewModel.CanReturnFromProject)
            return;

        var offsets = _projectJumpOffsets;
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
                if (ViewModel.IsCalendarDayView)
                {
                    CalendarDayView.TimelineOffset = offsets.Timeline;
                    CalendarDayView.TodayOffset = offsets.Today;
                    CalendarDayViewButton.Focus();
                }
                else
                {
                    (TaskListPane.IsVisible ? TaskList : NavigationList).Focus();
                    if (TaskList.Scroll is ScrollViewer scroll)
                        scroll.Offset = offsets.List;
                }
            }, DispatcherPriority.Loaded);
        });
    }

    private async Task NavigateTaskProjectAsync(Func<Task> navigate)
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

        await DrainPendingNavigationAsync();
    }
}
