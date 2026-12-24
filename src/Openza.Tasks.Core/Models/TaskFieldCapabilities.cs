namespace Openza.Tasks.Core.Models;

public static class TaskFieldCapabilities
{
    private static readonly string[] LocalFields =
    ["title", "spaceId", "projectId", "parentId", "notes", "status", "priority", "plannedOn", "deadlineOn", "reminderAt", "scheduledStart", "durationMinutes", "labels", "completed", "recurrenceRule"];
    private static readonly string[] ProviderLinkedFields =
    ["spaceId", "projectId", "notes", "status", "priority", "plannedOn", "deadlineOn", "reminderAt", "scheduledStart", "durationMinutes", "labels", "completed"];
    private static readonly string[] ProviderLinkedSubtaskFields =
    ["projectId", "notes", "status", "priority", "plannedOn", "deadlineOn", "reminderAt", "scheduledStart", "durationMinutes", "labels", "completed"];
    private static readonly string[] ProviderLinkedFieldsWithTitle =
    ["title", "spaceId", "projectId", "notes", "status", "priority", "plannedOn", "deadlineOn", "reminderAt", "scheduledStart", "durationMinutes", "labels", "completed"];
    private static readonly string[] ProviderLinkedSubtaskFieldsWithTitle =
    ["title", "projectId", "notes", "status", "priority", "plannedOn", "deadlineOn", "reminderAt", "scheduledStart", "durationMinutes", "labels", "completed"];

    public static bool IsProviderLinked(TaskItem task) => ProviderSourceName(task) is not null;

    public static string SourceName(TaskItem task) => ProviderSourceName(task) ?? "local";

    public static IReadOnlyList<string> EditableFields(TaskItem task)
    {
        var provider = ProviderSourceName(task);
        if (provider is null)
            return LocalFields;

        var fields = CanWriteProviderTitle(task)
            ? (task.ParentId is null ? ProviderLinkedFieldsWithTitle : ProviderLinkedSubtaskFieldsWithTitle)
            : (task.ParentId is null ? ProviderLinkedFields : ProviderLinkedSubtaskFields);
        return IsRecurringMicrosoftToDo(task)
            ? fields.Where(field => field is not ("plannedOn" or "deadlineOn")).ToArray()
            : fields;
    }

    public static bool CanEdit(TaskItem task, string fieldName) =>
        EditableFields(task).Contains(fieldName, StringComparer.Ordinal);

    public static bool CanWriteProviderTitle(TaskItem task)
    {
        return ProviderSourceName(task) switch
        {
            IntegrationIds.Todoist => task.IsProviderTask
                ? !string.IsNullOrWhiteSpace(task.ExternalId)
                : !string.IsNullOrWhiteSpace(task.SourceProviderTaskId) || !string.IsNullOrWhiteSpace(task.SourceExternalId),
            IntegrationIds.MicrosoftToDo => task.IsProviderTask
                ? task.ProjectId?.StartsWith("mstodo_", StringComparison.Ordinal) == true &&
                  task.ProjectId.Length > "mstodo_".Length && !string.IsNullOrWhiteSpace(task.ExternalId)
                : task.SourceProviderTaskId is { } id && id.IndexOf('|') > 0 && id[^1] != '|',
            _ => false,
        };
    }

    public static bool CanWriteMicrosoftToDoDeadline(TaskItem task) =>
        ProviderSourceName(task) == IntegrationIds.MicrosoftToDo &&
        CanWriteProviderTitle(task) && !IsRecurringMicrosoftToDo(task);

    private static bool IsRecurringMicrosoftToDo(TaskItem task) =>
        ProviderSourceName(task) == IntegrationIds.MicrosoftToDo && !string.IsNullOrWhiteSpace(task.SourceRecurrenceRule);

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
