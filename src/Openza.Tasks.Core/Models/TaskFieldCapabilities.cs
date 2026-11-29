namespace Openza.Tasks.Core.Models;

public static class TaskFieldCapabilities
{
    private static readonly string[] LocalFields =
    ["title", "spaceId", "projectId", "parentId", "notes", "workflowStatus", "priority", "plannedOn", "plannedAt", "deadlineOn", "deadlineAt", "reminderAt", "scheduledStart", "scheduledEnd", "durationMinutes", "recurrenceRule", "labels", "completed"];
    private static readonly string[] ProviderLinkedFields =
    ["spaceId", "projectId", "notes", "workflowStatus", "priority", "plannedOn", "plannedAt", "deadlineOn", "deadlineAt", "reminderAt", "scheduledStart", "scheduledEnd", "durationMinutes", "labels", "completed"];
    private static readonly string[] ProviderLinkedSubtaskFields =
    ["projectId", "notes", "workflowStatus", "priority", "plannedOn", "plannedAt", "deadlineOn", "deadlineAt", "reminderAt", "scheduledStart", "scheduledEnd", "durationMinutes", "labels", "completed"];

    public static bool IsProviderLinked(TaskItem task) => ProviderSourceName(task) is not null;

    public static string SourceName(TaskItem task) => ProviderSourceName(task) ?? "local";

    public static IReadOnlyList<string> EditableFields(TaskItem task) =>
        IsProviderLinked(task)
            ? task.ParentId is null ? ProviderLinkedFields : ProviderLinkedSubtaskFields
            : LocalFields;

    public static string? RecurrenceOwner(TaskItem task)
    {
        if (string.IsNullOrWhiteSpace(task.EffectiveRecurrenceRule)) return null;
        return IsProviderLinked(task) || string.IsNullOrWhiteSpace(task.RecurrenceRule) ? SourceName(task) : "local";
    }

    private static string? ProviderSourceName(TaskItem task)
    {
        if (!string.IsNullOrWhiteSpace(task.SourceIntegrationId) && task.SourceIntegrationId != IntegrationIds.Local)
            return task.SourceIntegrationId;
        if (task.IsProviderTask)
            return task.IntegrationId;
        if (!string.IsNullOrWhiteSpace(task.SourceExternalId) ||
            !string.IsNullOrWhiteSpace(task.SourceProviderTaskId) ||
            !string.IsNullOrWhiteSpace(task.SourceConnectionId))
            return "provider";
        return null;
    }
}
