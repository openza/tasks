using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Desktop.ViewModels;

public sealed class ProjectOptionViewModel(ProjectItem? project) : ObservableObject
{
    public ProjectItem? Project { get; private set; } = project;
    public string? ProjectId => Project?.Id;
    public string Title => Project?.Name ?? "No project";

    internal ProjectOptionViewModel UpdateFrom(ProjectOptionViewModel updated)
    {
        if (Project == updated.Project) return this;
        Project = updated.Project;
        OnPropertyChanged(nameof(Project));
        OnPropertyChanged(nameof(Title));
        return this;
    }
}
