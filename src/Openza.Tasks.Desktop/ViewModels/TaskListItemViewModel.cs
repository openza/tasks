using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Desktop.ViewModels;

public sealed class TaskListItemViewModel
{
    public TaskListItemViewModel(
        TaskItem task,
        string? projectName,
        TaskListKind viewKind = TaskListKind.Open,
        bool isProjectView = false,
        string subtaskProgressText = "",
        string matchingSubtaskText = "")
    {
        Task = task;
        ProjectName = projectName ?? string.Empty;
        ViewKind = viewKind;
        IsProjectView = isProjectView;
        SubtaskProgressText = subtaskProgressText;
        MatchingSubtaskText = matchingSubtaskText;
    }

    public TaskItem Task { get; }
    public string Title => Task.Title;
    public bool IsCompleted => Task.IsCompleted;
    public string ProjectName { get; }
    public bool HasOpenTaskProject => Task.IsOpen && !string.IsNullOrWhiteSpace(Task.ProjectId) && ProjectName.Length > 0;
    public bool ShowProjectLink => HasOpenTaskProject && !IsProjectView;
    public string GoToProjectAccessibleName => $"Go to project {ProjectName}";
    public TaskListKind ViewKind { get; }
    public bool IsProjectView { get; }
    public string SubtaskProgressText { get; }
    public string MatchingSubtaskText { get; }
    internal bool HasSameContent(TaskListItemViewModel other) =>
        ProjectName == other.ProjectName && ViewKind == other.ViewKind && IsProjectView == other.IsProjectView &&
        SubtaskProgressText == other.SubtaskProgressText && MatchingSubtaskText == other.MatchingSubtaskText &&
        (Task == other.Task || ((Task with { Labels = other.Task.Labels }) == other.Task && Task.Labels.SequenceEqual(other.Task.Labels)));

    public string Status => Task.IsCompleted ? "Completed" : FormatStatus(Task.WorkflowStatus);
    public string DateText => FormatDate(Task);
    public bool CanEditDate => TaskFieldCapabilities.CanEdit(Task, "plannedOn");
    public string SourceText => IntegrationIds.DisplayName(Task.SourceIntegrationId ?? Task.IntegrationId);
    public string CalendarPanelMetadataText => string.Join(" · ", new[]
    {
        ScheduledTimeText,
        DateText,
        ProjectName,
    }.Where(value => !string.IsNullOrWhiteSpace(value)));
    public string CalendarPanelRowMetadataText => ShowProjectLink
        ? string.Join(" · ", new[] { ScheduledTimeText, DateText }.Where(value => !string.IsNullOrWhiteSpace(value)))
        : CalendarPanelMetadataText;
    public string CalendarPanelAccessibleName => string.Join(", ", new[] { Title, CalendarPanelMetadataText }.Where(value => value.Length > 0));
    public string CalendarPanelCompletionName => IsCompleted ? $"Reopen {Title}" : $"Complete {Title}";
    public string ScheduledTimeText => Task.ScheduledStart is { } start
        ? $"{start.LocalDateTime:HH:mm} – {(Task.ScheduledEnd ?? start.AddHours(1)).LocalDateTime:HH:mm}"
        : string.Empty;
    public string MetadataText => FormatMetadata(IsProjectView ? string.Empty : ProjectName);
    // Checklist items in the open task have no ring, so their details still name the status. They leave out
    // the project: the open task already shows it, and an item takes its task's project.
    // A checklist item has no place in Inbox, so only a status chosen for it (Next, Waiting, Someday) is named.
    public string SubtaskMetadataText => FormatMetadata(string.Empty, includeStatus: Task.WorkflowStatus != TaskWorkflowStatus.Inbox);
    public string RowMetadataText => ShowProjectLink ? FormatMetadata(string.Empty) : MetadataText;
    public bool ShowRowMetadataPanel => ShowProjectLink || RowMetadataText.Length > 0;

    // Ring rows show their details on one line at the right, and only what the list does not already say:
    // no "Today" in Today, and no project inside its own project.
    public string RowDetailsText => string.Join("   ", new[]
    {
        ScheduledTimeText,
        Task.EffectiveRecurrenceRule is null ? RowDateText : $"Repeats {RowDateText}".Trim(),
        (Task.SourceIntegrationId ?? Task.IntegrationId) == IntegrationIds.Local ? string.Empty : SourceText,
        LabelSummaryText,
        SubtaskProgressText,
        MatchingSubtaskText,
        ShowProjectLink || IsProjectView ? string.Empty : ProjectName,
    }.Where(value => !string.IsNullOrWhiteSpace(value)));
    public bool HasRowDetails => RowDetailsText.Length > 0;

    // The same details as RowDetailsText, each with its small icon, as the row draws them. A deadline
    // that is today or past reads in the alert colour.
    public IReadOnlyList<RowDetailPart> RowDetailParts
    {
        get
        {
            var parts = new List<RowDetailPart>();
            void Add(FluentIcons.Common.Icon icon, string text, bool alert = false, bool plannedDate = false, bool project = false)
            {
                if (!string.IsNullOrWhiteSpace(text)) parts.Add(new RowDetailPart(icon, text, alert, plannedDate, project));
            }

            var planned = Task.PlannedOn ?? (Task.PlannedAt is { } plannedAt ? DateOnly.FromDateTime(plannedAt.LocalDateTime) : (DateOnly?)null);
            var deadline = Task.DeadlineOn ?? (Task.DeadlineAt is { } deadlineAt ? DateOnly.FromDateTime(deadlineAt.LocalDateTime) : (DateOnly?)null);
            var today = DateOnly.FromDateTime(DateTime.Now);
            var plannedText = ViewKind == TaskListKind.Today && planned == today ? string.Empty : FormatDateValue(planned);
            Add(FluentIcons.Common.Icon.CalendarClock, ScheduledTimeText);
            if (Task.EffectiveRecurrenceRule is not null)
                Add(FluentIcons.Common.Icon.ArrowRepeatAll, plannedText.Length > 0 ? plannedText : "Repeats");
            else
                Add(FluentIcons.Common.Icon.Calendar, plannedText, plannedDate: true);
            if (deadline is { } due)
            {
                var dueText = FormatDateValue(due);
                Add(FluentIcons.Common.Icon.Flag, dueText is "Today" or "Tomorrow" ? $"Due {dueText.ToLowerInvariant()}" : $"Due {dueText}", due <= today);
            }
            if ((Task.SourceIntegrationId ?? Task.IntegrationId) != IntegrationIds.Local) Add(FluentIcons.Common.Icon.Cloud, SourceText);
            Add(FluentIcons.Common.Icon.Tag, LabelSummaryText);
            Add(FluentIcons.Common.Icon.TextBulletList, SubtaskProgressText.Replace(" subtasks", string.Empty, StringComparison.Ordinal));
            Add(FluentIcons.Common.Icon.Search, MatchingSubtaskText);
            // Where a row has no project link (Completed, for one), the project still shows as plain text.
            if (!ShowProjectLink && !IsProjectView) Add(FluentIcons.Common.Icon.Folder, ProjectName, project: true);
            return parts;
        }
    }

    private string RowDateText
    {
        get
        {
            var planned = Task.PlannedOn ?? (Task.PlannedAt is { } plannedAt ? DateOnly.FromDateTime(plannedAt.LocalDateTime) : (DateOnly?)null);
            var deadline = Task.DeadlineOn ?? (Task.DeadlineAt is { } deadlineAt ? DateOnly.FromDateTime(deadlineAt.LocalDateTime) : (DateOnly?)null);
            var today = DateOnly.FromDateTime(DateTime.Now);
            var plannedText = ViewKind == TaskListKind.Today && planned == today ? string.Empty : FormatDateValue(planned);
            return string.Join("   ", new[]
            {
                plannedText,
                deadline is null ? string.Empty : $"Due {FormatDateValue(deadline).ToLowerInvariant() switch { "today" => "today", "tomorrow" => "tomorrow", _ => FormatDateValue(deadline) }}",
            }.Where(value => value.Length > 0));
        }
    }

    private string FormatMetadata(string projectName, bool includeStatus = false) => string.Join(" · ", new[]
    {
        projectName,
        Task.EffectiveRecurrenceRule is null ? DateText : $"Repeating {DateText}".Trim(),
        includeStatus ? StatusText : string.Empty,
        (Task.SourceIntegrationId ?? Task.IntegrationId) == IntegrationIds.Local ? string.Empty : SourceText,
        LabelSummaryText,
        SubtaskProgressText,
        MatchingSubtaskText,
    }.Where(value => !string.IsNullOrWhiteSpace(value)));
    public bool HasPriority => PriorityText.Length > 0;
    public string PriorityText => Task.Priority switch
    {
        1 => "Urgent",
        2 => "High",
        _ => "",
    };
    public string StatusText => Task.IsCompleted ? string.Empty : Task.WorkflowStatus switch
    {
        TaskWorkflowStatus.Next when ViewKind != TaskListKind.NextActions => "Next",
        TaskWorkflowStatus.Waiting when ViewKind != TaskListKind.Waiting => "Waiting",
        TaskWorkflowStatus.Someday when ViewKind != TaskListKind.Someday => "Someday",
        TaskWorkflowStatus.Inbox when ViewKind != TaskListKind.Inbox => "Status: Inbox",
        _ => string.Empty,
    };
    // The ring shows the status, so screen readers hear it with the row's name.
    public string RingStatusName => Task.IsCompleted ? "Completed" : Views.StatusRing.StatusName(Task.WorkflowStatus);
    public string LabelSummaryText
    {
        get
        {
            var visibleLabels = Task.Labels
                .OrderBy(label => label.Name, StringComparer.CurrentCultureIgnoreCase)
                .Take(2)
                .Select(label => $"@{label.Name}")
                .ToList();
            return Task.Labels.Count <= 2
                ? string.Join(", ", visibleLabels)
                : $"{string.Join(", ", visibleLabels)} +{Task.Labels.Count - 2}";
        }
    }

    private static string FormatStatus(TaskWorkflowStatus status) => status switch
    {
        TaskWorkflowStatus.Next => "Next",
        TaskWorkflowStatus.Waiting => "Waiting",
        TaskWorkflowStatus.Someday => "Someday",
        TaskWorkflowStatus.Inbox => "Inbox",
        TaskWorkflowStatus.None => "None",
        _ => "Open",
    };

    private static string FormatDate(TaskItem task)
    {
        var planned = task.PlannedOn ?? (task.PlannedAt is { } plannedAt ? DateOnly.FromDateTime(plannedAt.LocalDateTime) : (DateOnly?)null);
        var deadline = task.DeadlineOn ?? (task.DeadlineAt is { } deadlineAt ? DateOnly.FromDateTime(deadlineAt.LocalDateTime) : (DateOnly?)null);
        return string.Join(" · ", new[]
        {
            FormatDateValue(planned),
            deadline is null ? string.Empty : $"Due {FormatDateValue(deadline)}",
        }.Where(value => value.Length > 0));
    }

    private static string FormatDateValue(DateOnly? date)
    {
        if (date is null)
        {
            return string.Empty;
        }

        var today = DateOnly.FromDateTime(DateTime.Now);
        if (date == today)
        {
            return "Today";
        }

        if (date == today.AddDays(1))
        {
            return "Tomorrow";
        }

        return date.Value.ToString(date.Value.Year == today.Year ? "ddd, d MMM" : "ddd, d MMM yyyy");
    }
}

/// <summary>One detail at the right of a task row: a small icon and its text.</summary>
public sealed record RowDetailPart(FluentIcons.Common.Icon Icon, string Text, bool IsAlert, bool IsPlannedDate = false, bool IsProject = false);
