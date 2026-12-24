using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Desktop.ViewModels.Editing;

public sealed record TaskDetailDraft(
    string TaskId, string Title, string Notes, TaskItemStatus Status, int Priority,
    string? ProjectId, DateOnly? PlannedOn, DateOnly? DeadlineOn,
    IReadOnlyList<LabelItem> Labels, string? SourceDateMismatchAcknowledgementKey, long Version,
    DateTimeOffset? ReminderAt = null,
    bool HasScheduleEdit = false,
    DateTimeOffset? ScheduledStart = null,
    DateTimeOffset? ScheduledEnd = null,
    bool PreserveCompletion = false);

/// <summary>Plans the editor's explicit changes without persisting or owning async UI state.</summary>
public static class TaskDetailEditPlanner
{
    public static DateOnly? DisplayPlannedOn(TaskItem? task) => TaskDateValues.PreferredDate(task?.PlannedOn, task?.PlannedAt);
    public static DateOnly? DisplayDeadlineOn(TaskItem? task) => TaskDateValues.PreferredDate(task?.DeadlineOn, task?.DeadlineAt);

    public static UpdateTaskRequest? CreateRequest(TaskItem baseline, TaskItem current, TaskDetailDraft draft)
    {
        var completed = draft.Status == TaskItemStatus.Completed;
        var localMetadataJson = TaskSourceDateChoice.WithAcknowledgement(current.LocalMetadataJson, draft.SourceDateMismatchAcknowledgementKey);
        if (!HasChanges(baseline, draft)) return null;
        return new UpdateTaskRequest
        {
            TaskId = current.Id,
            ExpectedRevision = current.Revision,
            Title = SameTitle(baseline, draft.Title) ? default : OptionalValue<string?>.Set(draft.Title),
            Notes = NullIfEmpty(draft.Notes) == NullIfEmpty(baseline.Notes) ? default : OptionalValue<string?>.Set(NullIfEmpty(draft.Notes)),
            Status = completed || !WorkflowChanged(baseline, draft) ? default : OptionalValue<TaskWorkflowStatus>.Set(draft.Status.ToWorkflowStatus()),
            Completed = draft.PreserveCompletion || completed == baseline.IsCompleted ? default : OptionalValue<bool>.Set(completed),
            Priority = draft.Priority == baseline.Priority ? default : OptionalValue<int>.Set(draft.Priority),
            Project = draft.ProjectId == baseline.ProjectId ? default : OptionalValue<string?>.Set(draft.ProjectId),
            PlannedOn = draft.PlannedOn == DisplayPlannedOn(baseline) ? default : OptionalValue<DateOnly?>.Set(draft.PlannedOn),
            DeadlineOn = draft.DeadlineOn == DisplayDeadlineOn(baseline) ? default : OptionalValue<DateOnly?>.Set(draft.DeadlineOn),
            ReminderAt = draft.ReminderAt == baseline.ReminderAt ? default : OptionalValue<DateTimeOffset?>.Set(draft.ReminderAt),
            ScheduledStart = !draft.HasScheduleEdit || (draft.ScheduledStart == baseline.ScheduledStart && draft.ScheduledEnd == baseline.ScheduledEnd)
                ? default
                : OptionalValue<DateTimeOffset?>.Set(draft.ScheduledStart),
            ScheduledEnd = !draft.HasScheduleEdit || (draft.ScheduledStart == baseline.ScheduledStart && draft.ScheduledEnd == baseline.ScheduledEnd)
                ? default
                : OptionalValue<DateTimeOffset?>.Set(draft.ScheduledEnd),
            Labels = SameLabels(baseline.Labels, draft.Labels) ? default : OptionalValue<IReadOnlyList<string>>.Set(draft.Labels.Select(label => label.Name).ToArray()),
            LocalMetadataJson = draft.SourceDateMismatchAcknowledgementKey == TaskSourceDateChoice.ReadAcknowledgement(baseline.LocalMetadataJson) ? default : OptionalValue<string?>.Set(localMetadataJson),
        };
    }

    public static bool HasChanges(TaskItem original, TaskDetailDraft draft)
    {
        var completed = draft.Status == TaskItemStatus.Completed;
        var localMetadataJson = TaskSourceDateChoice.WithAcknowledgement(original.LocalMetadataJson, draft.SourceDateMismatchAcknowledgementKey);
        return !SameTitle(original, draft.Title)
            || !string.Equals(NullIfEmpty(original.Notes), NullIfEmpty(draft.Notes), StringComparison.Ordinal)
            || WorkflowChanged(original, draft)
            || (!draft.PreserveCompletion && original.IsCompleted != completed)
            || original.Priority != draft.Priority
            || !string.Equals(original.ProjectId, draft.ProjectId, StringComparison.Ordinal)
            || DisplayPlannedOn(original) != draft.PlannedOn
            || DisplayDeadlineOn(original) != draft.DeadlineOn
            || original.ReminderAt != draft.ReminderAt
            || (draft.HasScheduleEdit && (original.ScheduledStart != draft.ScheduledStart || original.ScheduledEnd != draft.ScheduledEnd))
            || !string.Equals(original.LocalMetadataJson, localMetadataJson, StringComparison.Ordinal)
            || !SameLabels(original.Labels, draft.Labels);
    }

    public static bool WorkflowChanged(TaskItem task, TaskDetailDraft draft) => draft.PreserveCompletion
        ? draft.Status.ToWorkflowStatus() != task.WorkflowStatus
        : draft.Status != task.Status;

    private static bool SameLabels(IReadOnlyList<LabelItem> left, IReadOnlyList<LabelItem> right)
    {
        var comparer = StringComparer.CurrentCultureIgnoreCase;
        return left.Select(label => label.Name).Order(comparer)
            .SequenceEqual(right.Select(label => label.Name).Order(comparer), comparer);
    }

    // Rebase on what the editor just submitted, never on a provider refresh that
    // could otherwise turn a second keystroke into replacement of untouched fields.
    public static TaskItem Rebase(TaskItem baseline, TaskDetailDraft draft) => baseline with
    {
        // Titles and notes are written trimmed, with empty notes as none, so track exactly that.
        // Tracking the raw text would make the next save think they were changed elsewhere.
        Title = SavedTitle(baseline, draft.Title), Notes = SameNotes(draft.Notes, baseline.Notes) ? baseline.Notes : NullIfEmpty(draft.Notes),
        WorkflowStatus = draft.Status == TaskItemStatus.Completed ? baseline.WorkflowStatus : draft.Status.ToWorkflowStatus(),
        CompletionState = draft.PreserveCompletion ? baseline.CompletionState : draft.Status.ToCompletionState(),
        Priority = draft.Priority, ProjectId = draft.ProjectId,
        PlannedOn = draft.PlannedOn == DisplayPlannedOn(baseline) ? baseline.PlannedOn : draft.PlannedOn,
        PlannedAt = draft.PlannedOn == DisplayPlannedOn(baseline) ? baseline.PlannedAt : null,
        DeadlineOn = draft.DeadlineOn == DisplayDeadlineOn(baseline) ? baseline.DeadlineOn : draft.DeadlineOn,
        DeadlineAt = draft.DeadlineOn == DisplayDeadlineOn(baseline) ? baseline.DeadlineAt : null,
        ReminderAt = draft.ReminderAt,
        ScheduledStart = draft.HasScheduleEdit ? draft.ScheduledStart : baseline.ScheduledStart,
        ScheduledEnd = draft.HasScheduleEdit ? draft.ScheduledEnd : baseline.ScheduledEnd,
        DurationMinutes = draft.HasScheduleEdit
            ? (draft.ScheduledStart is { } s && draft.ScheduledEnd is { } e && e > s
                ? (int)Math.Clamp(Math.Round((e - s).TotalMinutes), 1, int.MaxValue)
                : null)
            : baseline.DurationMinutes,
        Labels = draft.Labels,
        LocalMetadataJson = TaskSourceDateChoice.WithAcknowledgement(baseline.LocalMetadataJson, draft.SourceDateMismatchAcknowledgementKey),
    };

    // Matches how a title is written: trimmed, and left as it was when it has not changed.
    private static string SavedTitle(TaskItem baseline, string title) => SameTitle(baseline, title) ? baseline.Title : title.Trim();

    // Whether saving this editor title would leave the task's title as it is. A linked task's
    // title keeps the editor's spacing, so spaces around it alone are not a change.
    private static bool SameTitle(TaskItem baseline, string title) => TaskFieldCapabilities.IsProviderLinked(baseline)
        ? string.Equals(title.Trim(), baseline.Title.Trim(), StringComparison.Ordinal)
        : string.Equals(title.Trim(), baseline.Title, StringComparison.Ordinal);

    /// <summary>Whether two notes are saved as the same text.</summary>
    public static bool SameNotes(string? left, string? right) => NullIfEmpty(left) == NullIfEmpty(right);

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
