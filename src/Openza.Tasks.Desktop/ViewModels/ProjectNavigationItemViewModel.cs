using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Desktop.ViewModels;

public class ProjectPaneRow(string title)
{
    public string Title { get; } = title;
    public virtual bool CanEdit => false;
    public virtual string Color => "Transparent";
    public virtual string AccessibleName => Title;
    public virtual string CountText => string.Empty;
}

public sealed class ProjectNavigationItemViewModel(ProjectItem project, int count) : ProjectPaneRow(project.Name)
{
    public ProjectItem Project { get; } = project;
    public override bool CanEdit => Project.IntegrationId == IntegrationIds.Local;
    public override string Color => Project.Color;
    public override string AccessibleName => $"{Title}, {Project.EffectiveStatus}, {count} open tasks, {IntegrationIds.DisplayName(Project.IntegrationId)}";
    public override string CountText => count == 0 ? string.Empty : count.ToString();
}
