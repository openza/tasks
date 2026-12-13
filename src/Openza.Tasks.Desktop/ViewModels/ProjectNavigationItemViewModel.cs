using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Desktop.ViewModels;

public sealed class ProjectNavigationItemViewModel : ObservableObject
{
    private int _count;

    public ProjectNavigationItemViewModel(ProjectItem project, int count)
    {
        Project = project;
        _count = count;
    }

    public ProjectItem Project { get; private set; }
    public bool CanEdit => Project.IntegrationId == IntegrationIds.Local;
    public string Title => Project.Name;
    public string Color => Project.Color;
    public string AccessibleName => $"{Title}, {Project.EffectiveStatus}, {_count} open tasks, {IntegrationIds.DisplayName(Project.IntegrationId)}";
    public string CountText => _count == 0 ? string.Empty : _count.ToString();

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
