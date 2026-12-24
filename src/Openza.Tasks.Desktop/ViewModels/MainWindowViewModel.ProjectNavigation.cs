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
            destination = CreateProjectNavigationItem(project);
            ProjectItems.Add(destination);
            _projectPaneRows.Add(destination);
        }
        _lastAppliedProjectJumpFilters = default;
        await ShowListAsync(new ListTarget(_currentSpaceId, OpenNavigation, destination)
        {
            Jump = origin,
            Adjust = view => view with { Priority = 0, Repeat = 0, LabelId = null, Search = string.Empty },
        }, task.Id);
    });

    /// <summary>False when the list could not be shown, or a newer pick took its place.</summary>
    public async Task<bool> ReturnFromTaskProjectAsync()
    {
        var shown = false;
        return await RunBusyAsync(async () =>
        {
            if (_projectJump is not { } origin)
                return;

            RememberTaskSelection();
            shown = await ShowListAsync(new ListTarget(_currentSpaceId, origin.Navigation, null)
            {
                CollapsedGroups = origin.CollapsedGroups,
                Adjust = view => new(origin.Sort, origin.SortDirection, origin.Group, origin.Priority, origin.Repeat,
                    origin.LabelId, origin.Search),
            }, origin.SelectedTaskId, selectFromSpace: true);
        }) && shown;
    }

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
