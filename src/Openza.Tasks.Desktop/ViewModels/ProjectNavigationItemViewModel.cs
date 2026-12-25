using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Desktop.ViewModels;

public class ProjectPaneRow(string title) : ObservableObject
{
    public virtual string Title { get; } = title;
    public virtual bool CanEdit => false;
    public virtual string Color => "Transparent";
    public virtual string AccessibleName => Title;
    public virtual string CountText => string.Empty;
    public virtual string StatusCountsText => string.Empty;
    public bool HasStatusCounts => StatusCountsText.Length > 0;
    public virtual bool LacksNextAction => false;
}

public sealed class NoProjectPaneRow() : ProjectPaneRow("No project")
{
    private int _count;
    public int Count
    {
        get => _count;
        internal set
        {
            if (SetProperty(ref _count, value))
            {
                OnPropertyChanged(nameof(CountText));
                OnPropertyChanged(nameof(AccessibleName));
            }
        }
    }
    public override string CountText => Count.ToString();
    public override string AccessibleName => $"{Title}, {Count} open {(Count == 1 ? "task" : "tasks")}";
}

public sealed class ProjectNavigationItemViewModel(ProjectItem project, int count, OpenWorkflowCounts statusCounts = default) : ProjectPaneRow(project.Name)
{
    private int _count = count;
    internal OpenWorkflowCounts StatusCounts { get; private set; } = statusCounts;

    public ProjectItem Project { get; private set; } = project;
    public override bool CanEdit => Project.IntegrationId == IntegrationIds.Local;
    public override string Title => Project.Name;
    public override string Color => Project.Color;
    public override string AccessibleName => $"{Title}, {Project.EffectiveStatus}, {_count} open top-level tasks, {StatusCounts.Inbox} Inbox, {StatusCounts.Next} Next, {StatusCounts.Waiting} Waiting, {StatusCounts.Someday} Someday, {StatusCounts.None} None, {(LacksNextAction ? "nothing in Next, Waiting For or planned, " : "")}{IntegrationIds.DisplayName(Project.IntegrationId)}";
    public override string CountText => _count == 0 ? string.Empty : _count.ToString();
    public override string StatusCountsText => $"{StatusCounts.Inbox} Inbox · {StatusCounts.Next} Next";
    // An active project with nothing in Next or Waiting For and no open task tied to a day (Date, Deadline or time block), or no open tasks at all, has stalled: the weekly review looks for these.
    public override bool LacksNextAction => Project.IsActive && StatusCounts.Next == 0 && StatusCounts.Waiting == 0 && StatusCounts.Dated == 0;

    internal ProjectNavigationItemViewModel UpdateFrom(ProjectNavigationItemViewModel updated)
    {
        if (Project != updated.Project)
        {
            Project = updated.Project;
            OnPropertyChanged(nameof(Project));
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(Color));
            OnPropertyChanged(nameof(CanEdit));
            OnPropertyChanged(nameof(AccessibleName));
            OnPropertyChanged(nameof(LacksNextAction));
        }
        if (_count != updated._count)
        {
            _count = updated._count;
            OnPropertyChanged(nameof(CountText));
            OnPropertyChanged(nameof(AccessibleName));
            OnPropertyChanged(nameof(LacksNextAction));
        }
        if (StatusCounts != updated.StatusCounts)
        {
            StatusCounts = updated.StatusCounts;
            OnPropertyChanged(nameof(StatusCountsText));
            OnPropertyChanged(nameof(AccessibleName));
            OnPropertyChanged(nameof(LacksNextAction));
        }
        return this;
    }
}
