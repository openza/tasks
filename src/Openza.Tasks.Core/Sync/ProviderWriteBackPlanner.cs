using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Core.Sync;

public static class ProviderWriteBackPlanner
{
    public static PendingCompletion? CreateCompletion(TaskItem task, bool completed, DateTimeOffset now)
    {
        if (!HasWritableProviderIdentity(task))
        {
            return null;
        }

        return new PendingCompletion
        {
            Id = $"completion_{task.Id}_{now.ToUnixTimeMilliseconds()}",
            TaskId = task.Id,
            Provider = task.SourceIntegrationId ?? task.IntegrationId,
            ProviderTaskId = BuildProviderTaskId(task),
            Completed = completed,
            CompletedAt = completed ? now : null,
            CreatedAt = now,
        };
    }

    public static PendingTaskDateUpdate? CreateDateUpdate(TaskItem original, TaskItem updated, DateTimeOffset now)
    {
        var provider = TaskFieldCapabilities.SourceName(original);
        (DateOnly? Date, DateTimeOffset? Time) before;
        (DateOnly? Date, DateTimeOffset? Time) after;
        if (provider == IntegrationIds.Todoist && HasWritableProviderIdentity(original) &&
            string.IsNullOrWhiteSpace(original.SourceRecurrenceRule))
        {
            before = (original.PlannedOn, original.PlannedAt);
            after = (updated.PlannedOn, updated.PlannedAt);
        }
        else if (TaskFieldCapabilities.CanWriteMicrosoftToDoDeadline(original))
        {
            before = (original.DeadlineOn, original.DeadlineAt);
            after = (updated.DeadlineOn, updated.DeadlineAt);
        }
        else
        {
            return null;
        }

        if (before.Date == after.Date && NullableDateTimesEqual(before.Time, after.Time))
        {
            return null;
        }

        return new PendingTaskDateUpdate
        {
            Id = $"date_{updated.Id}_{now.ToUnixTimeMilliseconds()}",
            TaskId = updated.Id,
            Provider = provider,
            ProviderTaskId = BuildProviderTaskId(original),
            PlannedOn = after.Date,
            PlannedAt = after.Time,
            CreatedAt = now,
        };
    }

    public static PendingTaskTitleUpdate? CreateTitleUpdate(TaskItem original, TaskItem updated, DateTimeOffset now)
    {
        if (!TaskFieldCapabilities.CanWriteProviderTitle(original) ||
            string.Equals(original.Title.Trim(), updated.Title.Trim(), StringComparison.Ordinal))
        {
            return null;
        }

        return new PendingTaskTitleUpdate
        {
            Id = $"title_{updated.Id}_{now.ToUnixTimeMilliseconds()}",
            TaskId = updated.Id,
            Provider = TaskFieldCapabilities.SourceName(original),
            ProviderTaskId = BuildProviderTaskId(original),
            Title = updated.Title,
            CreatedAt = now,
        };
    }

    public static DateTimeOffset? PreserveExactTime(
        DateOnly? selectedDate,
        DateOnly? existingDate,
        DateTimeOffset? existingDateTime)
    {
        if (selectedDate is null || existingDateTime is null)
        {
            return null;
        }

        var exactDate = TaskDateValues.FromDateTimeOffset(existingDateTime);
        return existingDate == selectedDate && exactDate == selectedDate ? existingDateTime : null;
    }

    private static string BuildProviderTaskId(TaskItem task)
    {
        if (!string.IsNullOrWhiteSpace(task.SourceProviderTaskId))
        {
            return task.SourceProviderTaskId;
        }

        if (task.IntegrationId == IntegrationIds.MicrosoftToDo &&
            task.ProjectId?.StartsWith("mstodo_", StringComparison.Ordinal) == true)
        {
            return $"{task.ProjectId["mstodo_".Length..]}|{task.ExternalId}";
        }

        return task.ExternalId ?? task.Id;
    }

    private static bool HasWritableProviderIdentity(TaskItem task) => task.IsProviderTask
        ? !string.IsNullOrWhiteSpace(task.ExternalId)
        : !string.IsNullOrWhiteSpace(task.SourceIntegrationId) &&
          (!string.IsNullOrWhiteSpace(task.SourceProviderTaskId) || !string.IsNullOrWhiteSpace(task.SourceExternalId));

    private static bool NullableDateTimesEqual(DateTimeOffset? left, DateTimeOffset? right) =>
        left?.ToUnixTimeSeconds() == right?.ToUnixTimeSeconds();
}
