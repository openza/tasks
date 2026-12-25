using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Core.Data;

/// <summary>SQL-free list membership, ordering, hierarchy and snapshot count policy.</summary>
public static class TaskListProjection
{
    public static IReadOnlyList<TaskItem> Build(IReadOnlyList<TaskItem> tasks, TaskQuery query, DateOnly? localToday = null)
    {
        var today = localToday ?? DateOnly.FromDateTime(DateTimeOffset.Now.LocalDateTime);

        IEnumerable<TaskItem> filtered = tasks.Where(t => t.IntegrationId == IntegrationIds.Local);
        if (!string.IsNullOrWhiteSpace(query.SpaceId))
        {
            filtered = filtered.Where(t => t.SpaceId == query.SpaceId);
        }

        filtered = query.Kind switch
        {
            TaskListKind.Inbox => filtered.Where(IsInInbox),
            TaskListKind.NextActions => filtered.Where(t => t.IsOpen && t.WorkflowStatus == TaskWorkflowStatus.Next),
            TaskListKind.Waiting => filtered.Where(t => t.IsOpen && t.WorkflowStatus == TaskWorkflowStatus.Waiting),
            TaskListKind.Someday => filtered.Where(t => t.IsOpen && t.WorkflowStatus == TaskWorkflowStatus.Someday),
            TaskListKind.Today => filtered.Where(t => t.IsOpen && HasRelevantDateOn(t, today, query.DateScope)),
            TaskListKind.Calendar => filtered.Where(t => t.IsOpen && HasRelevantDate(t, query.DateScope)),
            TaskListKind.Overdue => filtered.Where(t => t.IsOpen && HasRelevantDateBefore(t, today, query.DateScope)),
            TaskListKind.Open => filtered.Where(t => t.IsOpen),
            TaskListKind.NoProject => filtered.Where(IsOpenWithoutProject),
            TaskListKind.Completed => filtered.Where(t => t.IsCompleted),
            _ => filtered,
        };

        if (query.CreatedAfter is { } createdAfter)
        {
            filtered = filtered.Where(task => DateOnly.FromDateTime(task.CreatedAt.UtcDateTime) >= createdAfter);
        }

        if (query.CreatedBefore is { } createdBefore)
        {
            filtered = filtered.Where(task => DateOnly.FromDateTime(task.CreatedAt.UtcDateTime) <= createdBefore);
        }

        if (query.RepeatScope != TaskRepeatScope.Include)
        {
            filtered = filtered.Where(t => MatchesRepeatScope(t, query.RepeatScope));
        }

        if (!string.IsNullOrWhiteSpace(query.ProjectId))
        {
            filtered = filtered.Where(t => t.ProjectId == query.ProjectId);
        }

        if (!string.IsNullOrWhiteSpace(query.ParentId))
        {
            filtered = filtered.Where(t => t.ParentId == query.ParentId);
        }

        if (!string.IsNullOrWhiteSpace(query.LabelId) || !string.IsNullOrWhiteSpace(query.LabelName))
        {
            filtered = filtered.Where(t => t.Labels.Any(label =>
                (!string.IsNullOrWhiteSpace(query.LabelId) && label.Id == query.LabelId) ||
                (!string.IsNullOrWhiteSpace(query.LabelName) && string.Equals(label.Name, query.LabelName, StringComparison.CurrentCultureIgnoreCase))));
        }

        if (query.Priority is not null)
        {
            filtered = filtered.Where(t => t.Priority == query.Priority);
        }

        if (!string.IsNullOrWhiteSpace(query.SearchText))
        {
            var search = query.SearchText.Trim();
            filtered = filtered.Where(t =>
                Contains(t.Title, search) ||
                Contains(t.Notes, search) ||
                Contains(t.SourceDescription, search));
        }

        filtered = SortTasks(filtered, query);

        var sorted = filtered.ToList();
        return query.IncludeSubtasks || !string.IsNullOrWhiteSpace(query.ParentId)
            ? sorted
            : ArrangeWithSubtasks(tasks, sorted, query);
    }

    private static bool IsInInbox(TaskItem task) =>
        task.IsOpen && task.WorkflowStatus == TaskWorkflowStatus.Inbox && string.IsNullOrWhiteSpace(task.ProjectId);

    private static bool IsOpenWithoutProject(TaskItem task) =>
        task.IsOpen && string.IsNullOrWhiteSpace(task.ProjectId);

    public static ProjectPaneCounts CountProjectTasks(IReadOnlyList<TaskItem> tasks)
    {
        var noProject = 0;
        var projects = new Dictionary<string, OpenWorkflowCounts>(StringComparer.Ordinal);
        foreach (var task in tasks)
        {
            // Checklist items count as part of their task, not on their own.
            if (task.IntegrationId != IntegrationIds.Local || !task.IsOpen || !string.IsNullOrWhiteSpace(task.ParentId))
                continue;
            if (IsOpenWithoutProject(task))
            {
                noProject++;
                continue;
            }

            var counts = projects.GetValueOrDefault(task.ProjectId!);
            projects[task.ProjectId!] = task.WorkflowStatus switch
            {
                TaskWorkflowStatus.None => counts with { None = counts.None + 1 },
                TaskWorkflowStatus.Inbox => counts with { Inbox = counts.Inbox + 1 },
                TaskWorkflowStatus.Next => counts with { Next = counts.Next + 1 },
                TaskWorkflowStatus.Waiting => counts with { Waiting = counts.Waiting + 1 },
                TaskWorkflowStatus.Someday => counts with { Someday = counts.Someday + 1 },
                _ => counts,
            };
            if (HasRelevantDate(task, TaskDateScope.All))
                projects[task.ProjectId!] = projects[task.ProjectId!] with { Dated = projects[task.ProjectId!].Dated + 1 };
        }
        return new(noProject, projects);
    }

    public static TaskCountSummary Counts(IReadOnlyList<TaskItem> tasks, string? spaceId, DateOnly? localToday = null)
    {
        var today = localToday ?? DateOnly.FromDateTime(DateTimeOffset.Now.LocalDateTime);
        var topLevelTasks = tasks
            .Where(task => task.IntegrationId == IntegrationIds.Local)
            .Where(task => string.IsNullOrWhiteSpace(spaceId) || task.SpaceId == spaceId)
            .Where(task => string.IsNullOrWhiteSpace(task.ParentId))
            .ToList();
        // A date on an open checklist item (a dated Todoist subtask) also puts its task in the date lists.
        var openItemsByParent = tasks
            .Where(task => task.IntegrationId == IntegrationIds.Local && task.IsOpen && !string.IsNullOrWhiteSpace(task.ParentId))
            .ToLookup(task => task.ParentId!, StringComparer.Ordinal);
        bool OnDates(TaskItem task, Func<TaskItem, bool> matches) => matches(task) || openItemsByParent[task.Id].Any(matches);

        var byProject = topLevelTasks
            .Where(task => task.IsOpen && !string.IsNullOrWhiteSpace(task.ProjectId))
            .GroupBy(task => task.ProjectId!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var nextByProject = topLevelTasks
            .Where(task => task.IsOpen && !string.IsNullOrWhiteSpace(task.ProjectId))
            .GroupBy(task => task.ProjectId!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(task => task.WorkflowStatus == TaskWorkflowStatus.Next), StringComparer.Ordinal);

        return new TaskCountSummary(
            topLevelTasks.Count(task => task.IsOpen && task.WorkflowStatus == TaskWorkflowStatus.Inbox && string.IsNullOrWhiteSpace(task.ProjectId)),
            topLevelTasks.Count(task => task.IsOpen && task.WorkflowStatus == TaskWorkflowStatus.Next),
            topLevelTasks.Count(task => task.IsOpen && task.WorkflowStatus == TaskWorkflowStatus.Waiting),
            topLevelTasks.Count(task => task.IsOpen && task.WorkflowStatus == TaskWorkflowStatus.Someday),
            topLevelTasks.Count(task => task.IsOpen && OnDates(task, item => HasRelevantDateOn(item, today, TaskDateScope.All))),
            topLevelTasks.Count(task => task.IsOpen && OnDates(task, item => HasRelevantDate(item, TaskDateScope.All))),
            topLevelTasks.Count(task => task.IsOpen && OnDates(task, item => HasRelevantDateBefore(item, today, TaskDateScope.All))),
            topLevelTasks.Count(task => task.IsOpen),
            topLevelTasks.Count,
            topLevelTasks.Count(task => task.IsCompleted),
            byProject,
            nextByProject);
    }

    private static IEnumerable<TaskItem> SortTasks(IEnumerable<TaskItem> tasks, TaskQuery query)
    {
        var descending = query.SortDirection == TaskSortDirection.Descending;
        return query.SortMode switch
        {
            TaskSortMode.Date => descending
                ? tasks.OrderBy(t => RelevantDate(t, query.DateScope) is null).ThenByDescending(t => RelevantDate(t, query.DateScope)).ThenByDescending(t => t.CreatedAt)
                : tasks.OrderBy(t => RelevantDate(t, query.DateScope) is null).ThenBy(t => RelevantDate(t, query.DateScope)).ThenByDescending(t => t.CreatedAt),
            TaskSortMode.CreatedNewest => descending
                ? tasks.OrderBy(t => t.CreatedAt).ThenBy(t => t.Id, StringComparer.Ordinal)
                : query.StableCreatedSort
                    ? tasks.OrderByDescending(t => t.CreatedAt).ThenBy(t => t.Id, StringComparer.Ordinal)
                    : tasks.OrderByDescending(t => t.CreatedAt),
            TaskSortMode.Title => descending
                ? tasks.OrderByDescending(t => t.Title, StringComparer.CurrentCultureIgnoreCase)
                : tasks.OrderBy(t => t.Title, StringComparer.CurrentCultureIgnoreCase),
            TaskSortMode.Project => descending
                ? tasks.OrderByDescending(t => t.ProjectId ?? string.Empty, StringComparer.Ordinal).ThenBy(t => t.Priority).ThenBy(t => t.Title, StringComparer.CurrentCultureIgnoreCase)
                : tasks.OrderBy(t => t.ProjectId ?? string.Empty, StringComparer.Ordinal).ThenBy(t => t.Priority).ThenBy(t => t.Title, StringComparer.CurrentCultureIgnoreCase),
            _ => descending
                ? tasks.OrderBy(t => t.IsCompleted).ThenByDescending(t => t.Priority).ThenBy(t => RelevantDate(t, query.DateScope) is null).ThenByDescending(t => RelevantDate(t, query.DateScope)).ThenByDescending(t => t.CreatedAt)
                : tasks.OrderBy(t => t.IsCompleted).ThenBy(t => t.Priority).ThenBy(t => RelevantDate(t, query.DateScope) is null).ThenBy(t => RelevantDate(t, query.DateScope)).ThenByDescending(t => t.CreatedAt),
        };
    }

    private static IReadOnlyList<TaskItem> ArrangeWithSubtasks(
        IReadOnlyList<TaskItem> allTasks,
        IReadOnlyList<TaskItem> matchedTasks,
        TaskQuery query)
    {
        var byId = allTasks.ToDictionary(task => task.Id, StringComparer.Ordinal);
        var childrenByParent = allTasks
            .Where(task => !string.IsNullOrWhiteSpace(task.ParentId))
            .Where(task => task.IntegrationId == IntegrationIds.Local)
            .Where(task => string.IsNullOrWhiteSpace(query.SpaceId) || task.SpaceId == query.SpaceId)
            .GroupBy(task => task.ParentId!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.OrderBy(task => task.IsCompleted).ThenBy(task => task.Priority).ThenBy(task => task.CreatedAt).ToList(), StringComparer.Ordinal);
        var matchedIds = matchedTasks.Select(task => task.Id).ToHashSet(StringComparer.Ordinal);
        var added = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<TaskItem>();

        // Checklist items never bring their task into a list: lists match on the task itself.
        // Search shows the task as context for a matching item, and the date lists (Today,
        // Calendar, Overdue) still show a task whose item has its own date.
        var searching = !string.IsNullOrWhiteSpace(query.SearchText);
        var showsParentsOfItems = searching ||
            query.Kind is TaskListKind.Today or TaskListKind.Calendar or TaskListKind.Overdue;

        foreach (var task in matchedTasks)
        {
            if (!string.IsNullOrWhiteSpace(task.ParentId) && byId.TryGetValue(task.ParentId, out var parent))
            {
                // A dated item shows its task in the date lists only while the task is open, as the counts do.
                if (showsParentsOfItems && (searching || parent.IsOpen))
                {
                    AddTask(parent, includeAllChildren: false);
                }

                continue;
            }

            AddTask(task, includeAllChildren: true);
        }

        return result;

        void AddTask(TaskItem task, bool includeAllChildren)
        {
            if (!added.Add(task.Id))
            {
                return;
            }

            result.Add(task);
            if (!childrenByParent.TryGetValue(task.Id, out var children))
            {
                return;
            }

            foreach (var child in children)
            {
                if (includeAllChildren || matchedIds.Contains(child.Id))
                {
                    AddTask(child, includeAllChildren: true);
                }
            }
        }
    }

    private static bool HasRelevantDate(TaskItem task, TaskDateScope scope)
    {
        return RelevantDates(task, scope).Any();
    }

    private static bool MatchesRepeatScope(TaskItem task, TaskRepeatScope scope)
    {
        var isRepeating = !string.IsNullOrWhiteSpace(task.EffectiveRecurrenceRule);
        return scope switch
        {
            TaskRepeatScope.Exclude => !isRepeating,
            TaskRepeatScope.Only => isRepeating,
            _ => true,
        };
    }

    private static bool HasRelevantDateOn(TaskItem task, DateOnly date, TaskDateScope scope)
    {
        return RelevantDates(task, scope).Any(value => DateOnly.FromDateTime(value.LocalDateTime) == date);
    }

    // A passed scheduled start never makes a task Overdue; only Date and Deadline do.
    private static bool HasRelevantDateBefore(TaskItem task, DateOnly date, TaskDateScope scope)
    {
        return new[] { task.PlannedMoment, task.DeadlineMoment }
            .Any(value => value is { } moment && DateOnly.FromDateTime(moment.LocalDateTime) < date);
    }

    private static DateTimeOffset? RelevantDate(TaskItem task, TaskDateScope scope)
    {
        var dates = RelevantDates(task, scope).ToList();
        return dates.Count == 0 ? null : dates.Min();
    }

    private static IEnumerable<DateTimeOffset> RelevantDates(TaskItem task, TaskDateScope scope)
    {
        if (task.PlannedMoment is { } planned)
        {
            yield return planned;
        }

        if (task.DeadlineMoment is { } deadline)
        {
            yield return deadline;
        }

        if (task.ScheduledStart is { } scheduledStart)
        {
            yield return scheduledStart;
        }
    }

    private static bool Contains(string? value, string search) =>
        value?.Contains(search, StringComparison.CurrentCultureIgnoreCase) == true;
}
