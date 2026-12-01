namespace Openza.Tasks.Core.Models;

public static class TaskFieldCapabilities
{
    private static readonly string[] LocalFields =
    ["title", "spaceId", "projectId", "parentId", "notes", "status", "priority", "plannedOn", "deadlineOn", "reminderAt", "scheduledStart", "durationMinutes", "labels", "completed"];
    private static readonly string[] ProviderLinkedFields =
    ["spaceId", "projectId", "notes", "status", "priority", "plannedOn", "deadlineOn", "reminderAt", "scheduledStart", "durationMinutes", "labels", "completed"];
    private static readonly string[] ProviderLinkedSubtaskFields =
    ["projectId", "notes", "status", "priority", "plannedOn", "deadlineOn", "reminderAt", "scheduledStart", "durationMinutes", "labels", "completed"];
    private static readonly string[] TodoistFields =
    ["title", "spaceId", "projectId", "notes", "status", "priority", "plannedOn", "deadlineOn", "reminderAt", "scheduledStart", "durationMinutes", "labels", "completed"];
    private static readonly string[] TodoistSubtaskFields =
    ["title", "projectId", "notes", "status", "priority", "plannedOn", "deadlineOn", "reminderAt", "scheduledStart", "durationMinutes", "labels", "completed"];
    private static readonly string[] TodoistFieldsWithoutTitle =
    ["spaceId", "projectId", "notes", "status", "priority", "plannedOn", "deadlineOn", "reminderAt", "scheduledStart", "durationMinutes", "labels", "completed"];
    private static readonly string[] TodoistSubtaskFieldsWithoutTitle =
    ["projectId", "notes", "status", "priority", "plannedOn", "deadlineOn", "reminderAt", "scheduledStart", "durationMinutes", "labels", "completed"];

    public static bool IsProviderLinked(TaskItem task) => ProviderSourceName(task) is not null;

    public static string SourceName(TaskItem task) => ProviderSourceName(task) ?? "local";

    public static IReadOnlyList<string> EditableFields(TaskItem task)
    {
        var provider = ProviderSourceName(task);
        if (provider is null)
            return LocalFields;

        if (provider == IntegrationIds.Todoist)
        {
            if (CanWriteTodoistTitle(task))
                return task.ParentId is null ? TodoistFields : TodoistSubtaskFields;
            return task.ParentId is null ? TodoistFieldsWithoutTitle : TodoistSubtaskFieldsWithoutTitle;
        }

        return task.ParentId is null ? ProviderLinkedFields : ProviderLinkedSubtaskFields;
    }

    public static bool CanEdit(TaskItem task, string fieldName) =>
        EditableFields(task).Contains(fieldName, StringComparer.Ordinal);

    public static bool CanWriteTodoistTitle(TaskItem task)
    {
        if (!string.Equals(ProviderSourceName(task), IntegrationIds.Todoist, StringComparison.Ordinal))
            return false;

        return task.IsProviderTask
            ? !string.IsNullOrWhiteSpace(task.ExternalId)
            : !string.IsNullOrWhiteSpace(task.SourceProviderTaskId) || !string.IsNullOrWhiteSpace(task.SourceExternalId);
    }

    public static string? RecurrenceOwner(TaskItem task)
    {
        if (string.IsNullOrWhiteSpace(task.EffectiveRecurrenceRule)) return null;
        return task.IsProviderTask || string.IsNullOrWhiteSpace(task.RecurrenceRule) ? SourceName(task) : "local";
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
