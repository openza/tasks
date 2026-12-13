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
    public override string AccessibleName => $"{Title}, {Project.EffectiveStatus}, {_count} open top-level tasks, {StatusCounts.Inbox} Inbox, {StatusCounts.Next} Next, {StatusCounts.Waiting} Waiting, {StatusCounts.Someday} Someday, {StatusCounts.None} None, {IntegrationIds.DisplayName(Project.IntegrationId)}";
    public override string CountText => _count == 0 ? string.Empty : _count.ToString();
    public override string StatusCountsText => $"{StatusCounts.Inbox} Inbox · {StatusCounts.Next} Next";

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
        }
        if (_count != updated._count)
        {
            _count = updated._count;
            OnPropertyChanged(nameof(CountText));
            OnPropertyChanged(nameof(AccessibleName));
        }
        if (StatusCounts != updated.StatusCounts)
        {
            StatusCounts = updated.StatusCounts;
            OnPropertyChanged(nameof(StatusCountsText));
            OnPropertyChanged(nameof(AccessibleName));
        }
        return this;
    }
}
