using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Application.Tasks;

public sealed record CreateTaskRequest
{
    public required string Title { get; init; }
    public string? Notes { get; init; }
    public string? Space { get; init; }
    public string? Project { get; init; }
    public string? ParentId { get; init; }
    public TaskWorkflowStatus Status { get; init; } = TaskWorkflowStatus.Inbox;
    public bool Completed { get; init; }
    public int Priority { get; init; } = 3;
    public DateOnly? PlannedOn { get; init; }
    public DateOnly? DeadlineOn { get; init; }
    public DateTimeOffset? ReminderAt { get; init; }
    public DateTimeOffset? ScheduledStart { get; init; }
    public int? DurationMinutes { get; init; }
    public IReadOnlyList<string> Labels { get; init; } = [];
}

public sealed record UpdateTaskRequest
{
    public required string TaskId { get; init; }
    public long? ExpectedRevision { get; init; }
    public OptionalValue<string?> Title { get; init; }
    public OptionalValue<string?> Notes { get; init; }
    public OptionalValue<string?> Space { get; init; }
    public OptionalValue<string?> Project { get; init; }
    public OptionalValue<string?> ParentId { get; init; }
    public OptionalValue<TaskWorkflowStatus> Status { get; init; }
    public OptionalValue<bool> Completed { get; init; }
    public OptionalValue<int> Priority { get; init; }
    public OptionalValue<DateOnly?> PlannedOn { get; init; }
    public OptionalValue<DateOnly?> DeadlineOn { get; init; }
    public OptionalValue<DateTimeOffset?> ReminderAt { get; init; }
    public OptionalValue<DateTimeOffset?> ScheduledStart { get; init; }
    public OptionalValue<DateTimeOffset?> ScheduledEnd { get; init; }
    public OptionalValue<int?> DurationMinutes { get; init; }
    public OptionalValue<IReadOnlyList<string>> Labels { get; init; }
    public OptionalValue<string?> LocalMetadataJson { get; init; }
    /// <summary>An Openza repeat (<see cref="RepeatRule"/> text), or null to stop repeating.</summary>
    public OptionalValue<string?> RecurrenceRule { get; init; }

    public bool OverlapsChanges(TaskItem baseline, TaskItem current) =>
        (Title.IsSpecified && baseline.Title != current.Title) ||
        (Notes.IsSpecified && baseline.Notes != current.Notes) ||
        (Space.IsSpecified && baseline.SpaceId != current.SpaceId) ||
        (Project.IsSpecified && baseline.ProjectId != current.ProjectId) ||
        (ParentId.IsSpecified && baseline.ParentId != current.ParentId) ||
        (Space.IsSpecified && (baseline.ProjectId != current.ProjectId || baseline.ParentId != current.ParentId)) ||
        (Status.IsSpecified && baseline.WorkflowStatus != current.WorkflowStatus) ||
        (Completed.IsSpecified && baseline.CompletionState != current.CompletionState) ||
        (Priority.IsSpecified && baseline.Priority != current.Priority) ||
        (PlannedOn.IsSpecified && (baseline.PlannedOn, baseline.PlannedAt) != (current.PlannedOn, current.PlannedAt)) ||
        (DeadlineOn.IsSpecified && (baseline.DeadlineOn, baseline.DeadlineAt) != (current.DeadlineOn, current.DeadlineAt)) ||
        (ReminderAt.IsSpecified && baseline.ReminderAt != current.ReminderAt) ||
        ((ScheduledStart.IsSpecified || ScheduledEnd.IsSpecified || DurationMinutes.IsSpecified) &&
         (baseline.ScheduledStart, baseline.ScheduledEnd, baseline.DurationMinutes) !=
         (current.ScheduledStart, current.ScheduledEnd, current.DurationMinutes)) ||
        (Labels.IsSpecified && !baseline.Labels.Select(label => label.Name).ToHashSet(StringComparer.CurrentCultureIgnoreCase)
            .SetEquals(current.Labels.Select(label => label.Name))) ||
        (LocalMetadataJson.IsSpecified && baseline.LocalMetadataJson != current.LocalMetadataJson) ||
        (RecurrenceRule.IsSpecified && baseline.RecurrenceRule != current.RecurrenceRule);
}

public sealed record UpdateProjectRequest
{
    public required string ProjectId { get; init; }
    public OptionalValue<string?> Name { get; init; }
    public OptionalValue<string?> Description { get; init; }
    public OptionalValue<string?> Color { get; init; }
    public OptionalValue<string?> Icon { get; init; }
    public OptionalValue<string?> Status { get; init; }
    public OptionalValue<bool> IsFavorite { get; init; }
}

public sealed class TaskConflictException(string taskId, string? message = null)
    : InvalidOperationException(message ?? "This task changed after it was loaded. Refresh and try again.")
{
    public string TaskId { get; } = taskId;
}

public sealed class OperationRestrictedException(string message) : InvalidOperationException(message);

public sealed class ReferenceResolutionException(string message) : InvalidOperationException(message);

/// <summary>
/// A task kept after the connected app stopped having it. <paramref name="Repeat"/> is the Openza
/// repeat it carries over; <paramref name="RepeatNotKept"/> is the app's repeat text when it could
/// not be carried over.
/// </summary>
public sealed record KeptMissingTask(TaskItem Task, RepeatRule? Repeat, string? RepeatNotKept);
