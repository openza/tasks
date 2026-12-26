namespace Openza.Tasks.Core.Models;

public static class TaskPriorities
{
    /// <summary>A connected app's priority on Openza's scale, from 1 (Urgent) to 4 (Low).</summary>
    public static int FromSource(string? integrationId, int priority) => (integrationId, priority) switch
    {
        (IntegrationIds.Todoist, 4) => 3,
        (IntegrationIds.MicrosoftToDo, 1) => 2,
        (IntegrationIds.MicrosoftToDo, 2) => 3,
        _ => priority,
    };
}
