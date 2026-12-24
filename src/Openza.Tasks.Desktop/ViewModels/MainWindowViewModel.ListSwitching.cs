using Openza.Tasks.Core.Data;
using Openza.Tasks.Desktop.ViewModels.Navigation;

namespace Openza.Tasks.Desktop.ViewModels;

/// <summary>
/// Changing list. SelectedNavigation, SelectedProject, the heading, sort and filters and the rows are
/// the list that is shown. A list that is asked for only moves the sidebar highlight until its rows
/// have been read; the refresh then changes everything in one block.
/// </summary>
public sealed partial class MainWindowViewModel
{
    private ListTarget? _asked;
    private bool _hasReadList;
    private Task _listPreferenceSave = Task.CompletedTask;

    /// <summary>True while a list that was asked for has not been shown yet.</summary>
    public bool IsListPending => _asked is not null;

    // A newer pick while a list is still loading: that load is dropped rather than shown on the way.
    internal void AskForNext(NavigationItemViewModel item)
    {
        if (_asked is { IsPick: true } asked) Ask(asked with { Navigation = item, Project = null });
    }

    internal void AskForNext(ProjectPaneRow row)
    {
        if (_asked is not { IsPick: true } asked) return;
        var navigation = row is NoProjectPaneRow ? _noProjectNavigation : OpenNavigation;
        Ask(asked with { Navigation = navigation, Project = row as ProjectNavigationItemViewModel });
    }

    internal void CancelAskedList()
    {
        if (_asked is { } asked) Drop(asked);
    }

    private NavigationItemViewModel OpenNavigation => NavigationItems.First(item => item.Kind == TaskListKind.Open);

    private ListTarget ShownTarget() => new(_currentSpaceId, SelectedNavigation ?? NavigationItems[0], SelectedProject);

    private void Ask(ListTarget target)
    {
        _asked = target;
        NotifyAskedListChanged();
    }

    // Called once the target has been shown, and when it could not be: the highlight then goes back.
    private void Drop(ListTarget target)
    {
        if (!ReferenceEquals(_asked, target)) return;
        _asked = null;
        // Only a change of space moves the picker, so only that one puts it back.
        if (target.SpaceId != _currentSpaceId &&
            SpaceItems.FirstOrDefault(item => item.SpaceId == _currentSpaceId) is { } shownSpace)
            SelectedSpace = shownSpace;
        NotifyAskedListChanged();
    }

    private void NotifyAskedListChanged()
    {
        OnPropertyChanged(nameof(SelectedSidebarNavigation));
        OnPropertyChanged(nameof(SelectedProjectPaneRow));
        OnPropertyChanged(nameof(IsListPending));
    }

    // A list picked by the user: the highlight moves at once, and a newer pick replaces this one.
    private async Task PickListAsync(ListTarget target, Task? preferenceSave = null)
    {
        Ask(target);
        try
        {
            await RunBusyAsync(async () =>
            {
                if (!ReferenceEquals(_asked, target)) return;
                await RefreshAsyncCore(_taskSelectionState.RememberedFor(target.Context), target: target,
                    beforeShowing: preferenceSave);
            });
        }
        finally { Drop(target); }
    }

    // A list the app moves to by itself, from inside an operation that already holds the gate.
    private async Task ShowListAsync(ListTarget target, string? selectTaskId = null, bool selectFromSpace = false)
    {
        Ask(target);
        try { await RefreshAsyncCore(selectTaskId, selectFromSpace: selectFromSpace, target: target); }
        finally { Drop(target); }
    }

    // Saves never hold up the read, and run one after another so that the last choice wins.
    private Task SaveListPreferenceAsync(Func<Services.DesktopPreferences, Services.DesktopPreferences> update)
    {
        var previous = _listPreferenceSave;
        return _listPreferenceSave = Task.Run(async () =>
        {
            // An earlier failure was reported by the pick that made it.
            await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await _preferencesStore.UpdateAsync(update);
        });
    }

    private ListViewState ReadViewState(TaskViewContext context)
    {
        var key = context.PreferencesKey;
        if (string.Equals(_activeTaskViewSettingsKey, key, StringComparison.Ordinal))
            return new(SortIndex, SortDirectionIndex, GroupIndex, PriorityFilterIndex, RepeatFilterIndex, _restoredLabelFilterId);

        var preferences = _preferencesStore.Load();
        var stored = preferences.TaskViewSettings.GetValueOrDefault(key);
        var grouping = context.IsTasksView
            ? preferences.TaskViewSettings.GetValueOrDefault(context.SharedTasksSettingsKey)
            : stored;
        return new(
            stored?.SortIndex ?? 0,
            stored?.SortDirectionIndex ?? 0,
            context is { Kind: TaskListKind.NoProject } ? context.DefaultGroupIndex : grouping?.GroupIndex ?? context.DefaultGroupIndex,
            stored?.PriorityFilterIndex ?? 0,
            stored?.RepeatFilterIndex ?? 0,
            stored?.LabelFilterId);
    }

    // Sets the values only. NotifyListShown sends the notices, after the rows are in place.
    private void ApplyShownList(ListTarget target, ListViewState view, bool contextChanged)
    {
        if (contextChanged)
        {
            _projectJump = target.Jump;
            _collapsedTaskGroups.Clear();
            _collapsedTaskGroups.UnionWith(target.CollapsedGroups);
        }
        _currentSpaceId = target.SpaceId;
        _selectedNavigation = target.Navigation;
        _selectedProject = target.Project;
        _activeTaskViewSettingsKey = target.Context.PreferencesKey;
        _sortIndex = view.Sort;
        _sortDirectionIndex = view.SortDirection;
        _groupIndex = view.Group;
        _priorityFilterIndex = view.Priority;
        _repeatFilterIndex = view.Repeat;
        _restoredLabelFilterId = view.LabelId;
        _selectedLabelFilter = LabelFilterOptions.FirstOrDefault(option => option.LabelId == view.LabelId)
            ?? LabelFilterOptions.FirstOrDefault();
        if (view.Search is { } search) _searchText = search;
        _pageTitle = target.Project?.Title ?? target.Navigation.PageTitle;
    }

    private void NotifyListShown()
    {
        foreach (var property in ShownListProperties) OnPropertyChanged(property);
        NotifyListFilterStateChanged();
    }

    private static readonly string[] ShownListProperties =
    [
        nameof(PageTitle), nameof(SelectedNavigation), nameof(SelectedProject), nameof(HasSelectedProject),
        nameof(CanGoToSelectedTaskProject), nameof(CanReturnFromProject), nameof(IsCalendarView),
        nameof(IsCalendarDayView), nameof(IsCalendarWeekView), nameof(IsCalendarTimelineView),
        nameof(IsCalendarListView), nameof(IsNoProjectView), nameof(IsRecentlyDeletedView),
        nameof(SelectedSidebarNavigation), nameof(SelectedProjectPaneRow), nameof(SearchText),
        nameof(SortIndex), nameof(SortDirectionIndex), nameof(SortSummary), nameof(GroupIndex),
        nameof(GroupSummary), nameof(PriorityFilterIndex), nameof(RepeatFilterIndex), nameof(SelectedLabelFilter),
    ];

    private sealed record ListTarget(string? SpaceId, NavigationItemViewModel Navigation, ProjectNavigationItemViewModel? Project)
    {
        /// <summary>Changes to the destination's saved sort and filters, for a jump, its return or a reveal.</summary>
        public Func<ListViewState, ListViewState>? Adjust { get; init; }
        public ProjectJump? Jump { get; init; }
        public string[] CollapsedGroups { get; init; } = [];
        /// <summary>True when the user chose this list, so a newer choice may replace it.</summary>
        public bool IsPick { get; init; }
        public TaskViewContext Context => new(SpaceId, Navigation.Kind, Project?.Project.Id);
    }

    /// <summary>Sort and filters of one list. A null search keeps the current search text.</summary>
    private sealed record ListViewState(int Sort, int SortDirection, int Group, int Priority, int Repeat,
        string? LabelId, string? Search = null);
}
