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

    /// <summary>
    /// The one record of what the user last asked for. Each pick changes only the part it is about, the
    /// last one wins, and LoadWantedListAsync shows it. A project outside the wanted space becomes that
    /// space's All tasks. False means there is nothing to load.
    /// </summary>
    internal bool Want(SpaceNavigationItemViewModel? space = null, NavigationItemViewModel? navigation = null,
        ProjectNavigationItemViewModel? project = null, bool evenIfShown = false)
    {
        var current = _asked ?? ShownTarget();
        var spaceId = space is null ? current.SpaceId : space.SpaceId;
        var list = navigation ?? current.Navigation;
        var opened = navigation is null ? current.Project : project;
        // A project belongs to one space, so changing space leaves it, as does asking for one elsewhere.
        if (opened is not null && (spaceId != current.SpaceId && navigation is null ||
                spaceId is not null && opened.Project.SpaceId != spaceId))
        {
            opened = null;
            list = OpenNavigation;
        }
        var same = spaceId == current.SpaceId && ReferenceEquals(list, current.Navigation) &&
            opened?.Project.Id == current.Project?.Project.Id;
        if (same && (_asked is not null || !evenIfShown)) return false;
        RememberTaskSelection();
        if (space is not null) SelectedSpace = space;
        Ask(new ListTarget(spaceId, list, opened));
        return true;
    }

    internal bool Want(ProjectPaneRow row) => Want(
        navigation: row is NoProjectPaneRow ? _noProjectNavigation : OpenNavigation,
        project: row as ProjectNavigationItemViewModel);

    /// <summary>Reads and shows the wanted list. A pick made meanwhile drops this read and stays wanted.</summary>
    internal async Task LoadWantedListAsync()
    {
        if (_asked is not { } target) return;
        try
        {
            await RunBusyAsync(async () =>
            {
                if (!ReferenceEquals(_asked, target)) return;
                var save = SaveListPreferenceAsync(preferences => preferences with
                {
                    LastView = target.Navigation.Kind.ToString(),
                    SelectedSpaceId = target.SpaceId,
                    HasSelectedSpace = true,
                });
                await RefreshAsyncCore(_taskSelectionState.RememberedFor(target.Context), target: target,
                    beforeShowing: save);
            });
        }
        finally { Drop(target); }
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
        // With nothing wanted, the picker names the space that is shown.
        if (SpaceItems.FirstOrDefault(item => item.SpaceId == _currentSpaceId) is { } shownSpace)
            SelectedSpace = shownSpace;
        NotifyAskedListChanged();
    }

    private void NotifyAskedListChanged()
    {
        OnPropertyChanged(nameof(SelectedSidebarNavigation));
        OnPropertyChanged(nameof(SelectedProjectPaneRow));
        OnPropertyChanged(nameof(IsListPending));
    }

    // The shown space can be archived, or lost in a restore, before another list has loaded in its
    // place. It stops being the current one at once, so that nothing is added to it if that load fails.
    private void LeaveMissingSpace(string? fallbackSpaceId)
    {
        if (SpaceItems.Any(item => item.SpaceId == _currentSpaceId)) return;
        _currentSpaceId = fallbackSpaceId;
        SelectedProject = null;
        SelectedTask = null;
    }

    // A list the app moves to by itself, from inside an operation that already holds the gate.
    // False means it was not shown: a pick is waiting, one arrived during the read, or the read failed.
    private async Task<bool> ShowListAsync(ListTarget target, string? selectTaskId = null, bool selectFromSpace = false)
    {
        // The user's own pick outranks the app's move: refresh what is shown and leave the pick to load.
        if (_asked is not null)
        {
            await RefreshAsyncCore(SelectedTask?.Task.Id, preserveEditor: true);
            return false;
        }
        Ask(target);
        try { return await RefreshAsyncCore(selectTaskId, selectFromSpace: selectFromSpace, target: target); }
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
        nameof(PageTitle), nameof(PageDateText), nameof(ShownSpaceName), nameof(ShowsSpaceName), nameof(SelectedNavigation), nameof(SelectedProject), nameof(HasSelectedProject),
        nameof(CanGoToSelectedTaskProject), nameof(CanReturnFromProject), nameof(IsCalendarView),
        nameof(IsCalendarDayView), nameof(IsCalendarWeekView), nameof(IsCalendarTimelineView),
        nameof(IsCalendarListView), nameof(IsNoProjectView), nameof(IsRecentlyDeletedView),
        nameof(SelectedSidebarNavigation), nameof(SelectedProjectPaneRow), nameof(SearchText),
        nameof(SortIndex), nameof(SortDirectionIndex), nameof(SortSummary), nameof(GroupIndex),
        nameof(GroupSummary), nameof(IsGroupedByProject), nameof(IsGroupedByDate), nameof(PriorityFilterIndex), nameof(RepeatFilterIndex), nameof(SelectedLabelFilter),
    ];

    private sealed record ListTarget(string? SpaceId, NavigationItemViewModel Navigation, ProjectNavigationItemViewModel? Project)
    {
        /// <summary>Changes to the destination's saved sort and filters, for a jump, its return or a reveal.</summary>
        public Func<ListViewState, ListViewState>? Adjust { get; init; }
        public ProjectJump? Jump { get; init; }
        public string[] CollapsedGroups { get; init; } = [];
        public TaskViewContext Context => new(SpaceId, Navigation.Kind, Project?.Project.Id);
    }

    /// <summary>Sort and filters of one list. A null search keeps the current search text.</summary>
    private sealed record ListViewState(int Sort, int SortDirection, int Group, int Priority, int Repeat,
        string? LabelId, string? Search = null);
}
