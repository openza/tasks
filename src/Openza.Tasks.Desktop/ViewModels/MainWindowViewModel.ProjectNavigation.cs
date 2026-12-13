using Openza.Tasks.Core.Data;

namespace Openza.Tasks.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private ProjectJump? _projectJump;
    private (int Priority, int Repeat, string? LabelId) _lastAppliedProjectJumpFilters;

    public bool CanReturnFromProject => _projectJump is not null;
    public bool CanGoToSelectedTaskProject => SelectedProject is null && SelectedTask?.HasOpenTaskProject == true;

    public Task<bool> GoToTaskProjectAsync(TaskListItemViewModel item) => RunBusyAsync(async () =>
    {
        if (SelectedNavigation is not { } source || SelectedProject is not null || !item.HasOpenTaskProject)
            return;

        // A pending edit may have changed the task since its row was rendered.
        var task = await _store.GetTaskAsync(item.Task.Id);
        if (task is not { IsOpen: true } || _projects.FirstOrDefault(project => project.Id == task.ProjectId) is not { } project)
            return;

        var origin = new ProjectJump(source, SelectedTask?.Task.Id, SearchText, SortIndex, SortDirectionIndex,
            GroupIndex, PriorityFilterIndex, RepeatFilterIndex, _restoredLabelFilterId, _collapsedTaskGroups.ToArray(),
            project.Id, task.Id);

        RememberTaskSelection();
        var destination = ProjectItems.FirstOrDefault(candidate => candidate.Project.Id == project.Id);
        if (destination is null)
        {
            destination = new ProjectNavigationItemViewModel(project, _projectCounts.GetValueOrDefault(project.Id));
            ProjectItems.Add(destination);
            OnPropertyChanged(nameof(ProjectPaneRows));
        }
        SelectedProject = destination;
        SelectedNavigation = NavigationItems.First(navigation => navigation.Kind == TaskListKind.Open);
        PageTitle = project.Name;
        PageSubtitle = "Project tasks";
        _projectJump = origin;
        OnPropertyChanged(nameof(CanReturnFromProject));

        ApplyTaskViewPreferencesForCurrentContext();
        SearchText = string.Empty;
        PriorityFilterIndex = 0;
        RepeatFilterIndex = 0;
        SelectedLabelFilter = LabelFilterOptions.FirstOrDefault(option => option.LabelId is null);
        _restoredLabelFilterId = null;
        _lastAppliedProjectJumpFilters = default;
        await RefreshAsyncCore(task.Id);
    });

    public Task<bool> ReturnFromTaskProjectAsync() => RunBusyAsync(async () =>
    {
        if (_projectJump is not { } origin)
            return;

        RememberTaskSelection();
        SelectedProject = null;
        SelectedNavigation = origin.Navigation;
        PageTitle = origin.Navigation.PageTitle;
        ApplyTaskViewPreferencesForCurrentContext();
        SearchText = origin.Search;
        SortIndex = origin.Sort;
        SortDirectionIndex = origin.SortDirection;
        GroupIndex = origin.Group;
        PriorityFilterIndex = origin.Priority;
        RepeatFilterIndex = origin.Repeat;
        SelectedLabelFilter = LabelFilterOptions.FirstOrDefault(option => option.LabelId == origin.LabelId);
        _restoredLabelFilterId = origin.LabelId;
        _collapsedTaskGroups.UnionWith(origin.CollapsedGroups);
        await RefreshAsyncCore(origin.SelectedTaskId, selectFromSpace: true);
    });

    private void ClearProjectJump()
    {
        if (_projectJump is null)
            return;

        _projectJump = null;
        OnPropertyChanged(nameof(CanReturnFromProject));
    }

    private sealed record ProjectJump(NavigationItemViewModel Navigation, string? SelectedTaskId, string Search,
        int Sort, int SortDirection, int Group, int Priority, int Repeat, string? LabelId, string[] CollapsedGroups,
        string ProjectId, string TaskId);
}
