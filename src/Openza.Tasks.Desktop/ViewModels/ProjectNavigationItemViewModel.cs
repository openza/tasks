using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Desktop.ViewModels;

public class ProjectPaneRow(string title) : ObservableObject
{
    public virtual string Title { get; } = title;
    public virtual bool CanEdit => false;
    public virtual string Color => "Transparent";
    public virtual string AccessibleName => Title;
    public virtual string CountText => string.Empty;
}

public sealed class ProjectNavigationItemViewModel(ProjectItem project, int count) : ProjectPaneRow(project.Name)
{
    private int _count = count;

    public ProjectItem Project { get; private set; } = project;
    public override bool CanEdit => Project.IntegrationId == IntegrationIds.Local;
    public override string Title => Project.Name;
    public override string Color => Project.Color;
    public override string AccessibleName => $"{Title}, {Project.EffectiveStatus}, {_count} open tasks, {IntegrationIds.DisplayName(Project.IntegrationId)}";
    public override string CountText => _count == 0 ? string.Empty : _count.ToString();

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
        return this;
    }
}
