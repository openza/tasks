namespace Openza.Tasks.Core.Models;

public static class TaskFieldCapabilities
{
    private static readonly string[] LocalFields =
    ["title", "spaceId", "projectId", "parentId", "notes", "workflowStatus", "priority", "plannedOn", "plannedAt", "deadlineOn", "deadlineAt", "reminderAt", "scheduledStart", "scheduledEnd", "durationMinutes", "recurrenceRule", "labels", "completed"];
    private static readonly string[] ProviderLinkedFields =
    ["spaceId", "projectId", "notes", "workflowStatus", "priority", "plannedOn", "plannedAt", "deadlineOn", "deadlineAt", "reminderAt", "scheduledStart", "scheduledEnd", "durationMinutes", "labels", "completed"];
    private static readonly string[] ProviderLinkedSubtaskFields =
    ["projectId", "notes", "workflowStatus", "priority", "plannedOn", "plannedAt", "deadlineOn", "deadlineAt", "reminderAt", "scheduledStart", "scheduledEnd", "durationMinutes", "labels", "completed"];

    public static string SourceName(TaskItem task) =>
        task.HasProviderSource
            ? task.SourceIntegrationId!
            : task.IsProviderTask ? task.IntegrationId : "local";

    public static IReadOnlyList<string> EditableFields(TaskItem task) =>
        task.IsProviderTask || task.HasProviderSource
            ? task.ParentId is null ? ProviderLinkedFields : ProviderLinkedSubtaskFields
            : LocalFields;

    public static string? RecurrenceOwner(TaskItem task)
    {
        if (string.IsNullOrWhiteSpace(task.EffectiveRecurrenceRule)) return null;
        return task.IsProviderTask || string.IsNullOrWhiteSpace(task.RecurrenceRule) ? SourceName(task) : "local";
    }
}
