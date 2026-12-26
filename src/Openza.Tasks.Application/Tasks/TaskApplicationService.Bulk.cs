using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Application.Tasks;

public sealed partial class TaskApplicationService
{
    public async Task<TaskBulkResult> EditTasksAsync(IReadOnlyList<string> ids, UpdateTaskRequest edit,
        CancellationToken cancellationToken = default, TaskLabelChange? labels = null)
    {
        var undo = new List<TaskBulkUndo>();
        var results = await RunBulkAsync(ids, edit.Space.IsSpecified, async (task, tree) =>
        {
            var taskEdit = edit;
            if (labels is not null)
            {
                // Worked out from the task as it is inside this write, so its other labels are kept.
                var comparer = StringComparer.CurrentCultureIgnoreCase;
                var add = labels.Add.Where(name => !task.Labels.Any(label => comparer.Equals(label.Name, name))).ToArray();
                var kept = task.Labels.Where(label => !labels.Remove.Contains(label.Name, comparer)).ToArray();
                if (add.Length == 0 && kept.Length == task.Labels.Count) throw new BulkUnchangedException();
                taskEdit = edit with
                {
                    Labels = OptionalValue<IReadOnlyList<string>>.Set(kept.Select(label => label.Id).Concat(add).ToArray()),
                };
            }
            if (edit.Space.IsSpecified)
            {
                var space = await ResolveSpaceAsync(edit.Space.Value, cancellationToken);
                var linkedChild = tree.Skip(1).FirstOrDefault(child =>
                    child.SpaceId != space.Id && TaskFieldCapabilities.IsProviderLinked(child));
                if (linkedChild is not null)
                    throw new OperationRestrictedException($"Subtask “{linkedChild.Title}” is linked to another app.");
            }
            await EditBulkTaskAsync(task, taskEdit, cancellationToken);
            var inverses = new List<TaskBulkEditUndo>();
            var unchanged = true;
            foreach (var before in tree)
            {
                var after = await RequireTaskAsync(before.Id, cancellationToken);
                unchanged &= before.Labels.SequenceEqual(after.Labels) &&
                    after with { Revision = before.Revision, UpdatedAt = before.UpdatedAt, Labels = before.Labels } == before;
                if (InvertBulkEdit(before, after) is { } inverse)
                    inverses.Add(inverse);
            }
            // Roll back a write that changed nothing: its revision bump would make an earlier Undo conflict.
            if (unchanged) throw new BulkUnchangedException();
            return inverses.Count > 0 ? new TaskBulkUndo(task.Id, task.Title, inverses, null) : null;
        }, undo, cancellationToken);
        return new TaskBulkResult(results, undo);
    }

    public async Task UpdateTaskInBatchAsync(UpdateTaskRequest edit, CancellationToken cancellationToken = default)
    {
        await BulkTransactionAsync(async () =>
        {
            var task = await RequireTaskAsync(edit.TaskId, cancellationToken);
            await EditBulkTaskAsync(task, edit, cancellationToken);
        }, cancellationToken);
    }

    public async Task<TaskBulkResult> DeleteTasksAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken = default)
    {
        var undo = new List<TaskBulkUndo>();
        var results = await RunBulkAsync(ids, true, async (task, tree) =>
        {
            var linkedChild = tree.Skip(1).FirstOrDefault(TaskFieldCapabilities.IsProviderLinked);
            if (linkedChild is not null)
                throw new OperationRestrictedException($"Subtask “{linkedChild.Title}” is linked to another app.");
            await DeleteTaskSubtreeWithSummaryAsync(task.Id, task.Revision, cancellationToken);
            var deleted = await ReadBulkTrashAsync(cancellationToken);
            return new TaskBulkUndo(task.Id, task.Title, [],
                tree.ToDictionary(before => before.Id, before => deleted[before.Id]));
        }, undo, cancellationToken);
        return new TaskBulkResult(results, undo);
    }

    public async Task<IReadOnlyList<TaskBulkItemResult>> UndoTasksAsync(IReadOnlyList<TaskBulkUndo> undo,
        CancellationToken cancellationToken = default)
    {
        var results = new List<TaskBulkItemResult>();
        foreach (var item in undo)
        {
            var first = results.Count;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                await BulkTransactionAsync(async () =>
                {
                    if (item.DeletedTasks is { } deletedTasks)
                    {
                        var deleted = await ReadBulkTrashAsync(cancellationToken);
                        foreach (var (id, revision) in deletedTasks)
                            if (!deleted.TryGetValue(id, out var currentRevision) || currentRevision != revision)
                                throw new TaskConflictException(id);
                        await ChangeRecentlyDeletedAsync(item.Id, false, cancellationToken);
                        return;
                    }

                    foreach (var (edit, _, _, _) in item.Edits)
                    {
                        var task = await Store.GetTaskAsync(edit.TaskId, cancellationToken);
                        if (task?.Revision != edit.ExpectedRevision)
                            throw new TaskConflictException(edit.TaskId);
                        if (edit.Labels.IsSpecified)
                            await RequireUndoLabelsAsync(edit, task!, cancellationToken);
                    }
                    foreach (var (edit, plannedAt, deadlineAt, completedAt) in item.Edits)
                    {
                        var current = await RequireTaskAsync(edit.TaskId, cancellationToken);
                        await EditBulkTaskAsync(current, edit, cancellationToken, plannedAt, deadlineAt, completedAt);
                    }
                }, cancellationToken);
                results.Add(new TaskBulkItemResult(item.Id, item.Title));
            }
            catch (TaskConflictException error) when (error.TaskId != item.Id)
            {
                var title = item.Covered?.FirstOrDefault(covered => covered.Id == error.TaskId)?.Title ?? error.TaskId;
                if (title == error.TaskId)
                {
                    try { title = (await Store.GetTaskAsync(error.TaskId, CancellationToken.None))?.Title ?? title; }
                    catch (Exception) { /* The conflict is still reported, by ID. */ }
                }
                // The root was not undone either, so it is reported along with the task that changed.
                results.Add(new TaskBulkItemResult(item.Id, item.Title, $"Not undone because “{title}” changed."));
                results.Add(new TaskBulkItemResult(error.TaskId, title, error.Message));
            }
            catch (Exception error)
            {
                results.Add(new TaskBulkItemResult(item.Id, item.Title, BulkFailure(error)));
            }
            var outcome = results[first].Error;
            foreach (var covered in item.Covered ?? [])
                if (results.Skip(first).All(result => result.Id != covered.Id))
                    results.Add(new TaskBulkItemResult(covered.Id, covered.Title, outcome));
        }
        return results;
    }

    // Undo names labels by id. An id that is gone or outside the Space must not become a new label of that name.
    private async Task RequireUndoLabelsAsync(UpdateTaskRequest edit, TaskItem task, CancellationToken cancellationToken)
    {
        var spaceId = edit.Space.IsSpecified ? (await ResolveSpaceAsync(edit.Space.Value, cancellationToken)).Id : task.SpaceId;
        var available = (await Store.GetLabelsAsync(cancellationToken)).Where(label => label.IsVisibleIn(spaceId))
            .Select(label => label.Id).ToHashSet(StringComparer.Ordinal);
        if (!(edit.Labels.Value ?? []).All(available.Contains))
            throw new OperationRestrictedException($"Not undone: a label “{task.Title}” had was deleted or limited to another space.");
    }

    private async Task<IReadOnlyList<TaskBulkItemResult>> RunBulkAsync(IReadOnlyList<string> ids, bool includeTree,
        Func<TaskItem, IReadOnlyList<TaskItem>, Task<TaskBulkUndo?>> action, List<TaskBulkUndo> undo,
        CancellationToken cancellationToken)
    {
        var tasks = await ListTasksAsync(new TaskQuery { Kind = TaskListKind.All, IncludeSubtasks = true }, cancellationToken);
        var byId = tasks.ToDictionary(task => task.Id, StringComparer.Ordinal);
        var children = tasks.ToLookup(task => task.ParentId, StringComparer.Ordinal);
        var selection = ids.Distinct(StringComparer.Ordinal).ToArray();
        var selected = selection.ToHashSet(StringComparer.Ordinal);
        var results = new Dictionary<string, TaskBulkItemResult>(StringComparer.Ordinal);
        var coveredBy = new Dictionary<string, string>(StringComparer.Ordinal);
        IReadOnlyList<TaskItem> trash = selection.All(byId.ContainsKey) ? []
            : await ListTasksAsync(new TaskQuery { Kind = TaskListKind.Deleted, IncludeSubtasks = true }, cancellationToken);
        foreach (var id in selection)
        {
            if (!byId.TryGetValue(id, out var task))
            {
                results[id] = trash.FirstOrDefault(item => item.Id == id) is { } deleted
                    ? new TaskBulkItemResult(id, deleted.Title, "This task is in Recently deleted.")
                    : new TaskBulkItemResult(id, id, "Task not found.");
                continue;
            }
            if (includeTree && TopSelectedAncestor(task) is { } root)
            {
                coveredBy[id] = root;
                continue;
            }
            try
            {
                // Cancelled work is reported per task so the Undo for committed tasks is still returned.
                cancellationToken.ThrowIfCancellationRequested();
                TaskBulkUndo? inverse = null;
                await BulkTransactionAsync(async () =>
                {
                    if ((await Store.GetTaskAsync(id, cancellationToken))?.Revision != task.Revision)
                        throw new TaskConflictException(id);
                    var tree = new List<TaskItem> { task };
                    if (includeTree)
                    {
                        var visited = new HashSet<string>(StringComparer.Ordinal) { id };
                        for (var index = 0; index < tree.Count; index++)
                            tree.AddRange(children[tree[index].Id].Where(child => visited.Add(child.Id)));
                        var current = await ListTasksAsync(new TaskQuery { Kind = TaskListKind.All, IncludeSubtasks = true }, cancellationToken);
                        var currentChildren = current.ToLookup(item => item.ParentId, StringComparer.Ordinal);
                        foreach (var parent in tree)
                        {
                            if (!children[parent.Id].Select(child => (child.Id, child.Revision)).ToHashSet()
                                .SetEquals(currentChildren[parent.Id].Select(child => (child.Id, child.Revision))))
                                throw new TaskConflictException(parent.Id);
                        }
                    }
                    if (TaskFieldCapabilities.IsProviderLinked(task) && includeTree && !TaskFieldCapabilities.CanEdit(task, "spaceId"))
                        throw new OperationRestrictedException("This subtask is linked to another app, so it can't be moved or deleted on its own.");
                    inverse = await action(task, tree);
                }, cancellationToken);
                // Only after the commit, so a rolled-back task never gets an Undo.
                if (inverse is not null) undo.Add(inverse);
                results[id] = new TaskBulkItemResult(id, task.Title);
            }
            catch (BulkUnchangedException)
            {
                results[id] = new TaskBulkItemResult(id, task.Title, Unchanged: true);
            }
            catch (Exception error)
            {
                results[id] = new TaskBulkItemResult(id, task.Title, BulkFailure(error));
            }
        }
        foreach (var (id, root) in coveredBy)
            results[id] = new TaskBulkItemResult(id, byId[id].Title, results[root].Error, results[root].Unchanged);
        for (var index = 0; index < undo.Count; index++)
        {
            var covered = selection.Where(id => coveredBy.GetValueOrDefault(id) == undo[index].Id)
                .Select(id => results[id]).ToArray();
            if (covered.Length > 0) undo[index] = undo[index] with { Covered = covered };
        }
        return selection.Select(id => results[id]).ToArray();

        string? TopSelectedAncestor(TaskItem item)
        {
            string? top = null;
            var seen = new HashSet<string>(StringComparer.Ordinal) { item.Id };
            while (item.ParentId is { } parent && seen.Add(parent) && byId.TryGetValue(parent, out var ancestor))
            {
                if (selected.Contains(parent)) top = parent;
                item = ancestor;
            }
            return top;
        }
    }

    private async Task BulkTransactionAsync(Func<Task> action, CancellationToken cancellationToken)
    {
        if (Store is SqliteTaskStore sqlite)
            await sqlite.ExecuteInTransactionAsync(async () => { await action(); return true; }, cancellationToken, immediate: true);
        else
            await action();
    }

    private async Task<Dictionary<string, long>> ReadBulkTrashAsync(CancellationToken cancellationToken) =>
        (await ListTasksAsync(new TaskQuery { Kind = TaskListKind.Deleted, IncludeSubtasks = true }, cancellationToken))
        .ToDictionary(task => task.Id, task => task.Revision, StringComparer.Ordinal);

    private async Task EditBulkTaskAsync(TaskItem task, UpdateTaskRequest edit, CancellationToken cancellationToken,
        DateTimeOffset? plannedAt = null, DateTimeOffset? deadlineAt = null, DateTimeOffset? completedAt = null)
    {
        using var lease = AcquirePersonalCloudAuthoringLease();
        edit = edit with { TaskId = task.Id, ExpectedRevision = task.Revision };
        if (Store is not SqliteTaskStore sqlite || PersonalCloudTarget() is not { } cloud ||
            TaskFieldCapabilities.IsProviderLinked(task) || edit.Space.IsSpecified || edit.Completed.IsSpecified || edit.RecurrenceRule.IsSpecified ||
            await sqlite.IsPersonalCloudTaskRecoveryCopyAsync(cloud.InstanceId, task.Id, cancellationToken))
        {
            await UpdateTaskAsync(edit, cancellationToken, plannedAt, deadlineAt, completedAt);
            return;
        }

        var fields = new Dictionary<string, object?>();
        if (edit.Title.IsSpecified)
        {
            var title = edit.Title.Value?.Trim();
            if (string.IsNullOrEmpty(title)) throw new ArgumentException("A task title is required.", nameof(edit));
            if (task.Title != title) fields["title"] = title;
        }
        if (edit.Notes.IsSpecified && task.Notes != NullIfEmpty(edit.Notes.Value)) fields["notes"] = NullIfEmpty(edit.Notes.Value);
        if (edit.Status.IsSpecified && task.WorkflowStatus != edit.Status.Value) fields["workflowStatus"] = edit.Status.Value.ToStorageValue();
        if (edit.Priority.IsSpecified && task.Priority != edit.Priority.Value) fields["priority"] = ValidatePriority(edit.Priority.Value);
        if (edit.PlannedOn.IsSpecified && (task.PlannedOn != edit.PlannedOn.Value || task.PlannedAt != plannedAt))
        {
            fields["plannedOn"] = plannedAt is null ? edit.PlannedOn.Value?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : null;
            fields["plannedAt"] = CloudMoment(plannedAt);
        }
        if (edit.DeadlineOn.IsSpecified && (task.DeadlineOn != edit.DeadlineOn.Value || task.DeadlineAt != deadlineAt))
        {
            fields["deadlineOn"] = deadlineAt is null ? edit.DeadlineOn.Value?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : null;
            fields["deadlineAt"] = CloudMoment(deadlineAt);
        }
        if (edit.Project.IsSpecified)
        {
            var project = await ResolveProjectAsync(edit.Project.Value, task.SpaceId, cancellationToken);
            if (project?.Id != task.ProjectId) fields["projectId"] = project?.Id;
        }
        var parent = edit.ParentId.IsSpecified
            ? await ResolveParentIdAsync(task.Id, edit.ParentId.Value, task.SpaceId, cancellationToken) : task.ParentId;
        var labels = edit.Labels.IsSpecified ? await ResolveLabelsAsync(edit.Labels.Value ?? [], task.SpaceId, cancellationToken) : null;
        if (labels is not null && labels.Select(label => label.Id).ToHashSet(StringComparer.Ordinal).SetEquals(task.Labels.Select(label => label.Id)))
            labels = null;
        var (start, end, duration) = ResolveSchedule(edit, task);
        var scheduleFields = ScheduleCloudFields(task, start, end, duration);
        foreach (var field in scheduleFields) fields.Add(field.Key, field.Value);
        if (fields.Count == 0 && labels is null && parent == task.ParentId && !edit.ReminderAt.IsSpecified) return;
        if (labels is null && parent == task.ParentId && plannedAt is null && deadlineAt is null &&
            (fields.Keys.Count(key => key is not ("plannedAt" or "deadlineAt")) <= 1 ||
             scheduleFields.Count == 0 && !await sqlite.SupportsPersonalCloudWorkspaceAsync(cloud.InstanceId, cancellationToken)))
        {
            await UpdateTaskAsync(edit, cancellationToken);
            return;
        }
        if (edit.ReminderAt.IsSpecified)
            await UpdateTaskAsync(new UpdateTaskRequest { TaskId = task.Id, ExpectedRevision = task.Revision, ReminderAt = edit.ReminderAt }, cancellationToken);
        await ResolvePersonalCloudEntityVersionAsync(sqlite, cloud, task.Id, cancellationToken);
        var current = await RequireTaskAsync(task.Id, cancellationToken);
        await sqlite.PatchTaskWithPersonalCloudIntentAsync(task.Id, fields, current.Revision,
            cloud.InstanceId, cloud.DeviceId, cancellationToken, labels, parent != task.ParentId, parent);
    }

    private sealed class BulkUnchangedException : Exception;

    private static string BulkFailure(Exception error) =>
        error is OperationCanceledException ? "Cancelled." : error.Message;

    private static TaskBulkEditUndo? InvertBulkEdit(TaskItem before, TaskItem after)
    {
        var labelsChanged = !before.Labels.Select(label => label.Id).ToHashSet(StringComparer.Ordinal)
            .SetEquals(after.Labels.Select(label => label.Id));
        var prior = new UpdateTaskRequest
        {
            TaskId = before.Id, ExpectedRevision = after.Revision,
            Space = Reverse<string?>(before.SpaceId, after.SpaceId),
            Project = Reverse(before.ProjectId, after.ProjectId),
            ParentId = Reverse(before.ParentId, after.ParentId),
            Status = Reverse(before.WorkflowStatus, after.WorkflowStatus),
            Completed = Reverse(before.IsCompleted, after.IsCompleted),
            Priority = Reverse(before.Priority, after.Priority),
            PlannedOn = (before.PlannedOn, before.PlannedAt) != (after.PlannedOn, after.PlannedAt)
                ? OptionalValue<DateOnly?>.Set(before.PlannedOn) : default,
            DeadlineOn = (before.DeadlineOn, before.DeadlineAt) != (after.DeadlineOn, after.DeadlineAt)
                ? OptionalValue<DateOnly?>.Set(before.DeadlineOn) : default,
            Labels = labelsChanged ? OptionalValue<IReadOnlyList<string>>.Set(before.Labels.Select(label => label.Id).ToArray()) : default,
        };
        return HasCloudFieldEdits(prior) ? new TaskBulkEditUndo(prior,
            prior.PlannedOn.IsSpecified ? before.PlannedAt : null,
            prior.DeadlineOn.IsSpecified ? before.DeadlineAt : null,
            prior.Completed.IsSpecified ? before.CompletedAt : null) : null;

        static OptionalValue<T> Reverse<T>(T before, T after) =>
            EqualityComparer<T>.Default.Equals(before, after) ? default : OptionalValue<T>.Set(before);
    }
}

/// <summary>Labels to add to and remove from each task, by name. Every other label stays.</summary>
public sealed record TaskLabelChange(IReadOnlyList<string> Add, IReadOnlyList<string> Remove);
public sealed record TaskBulkItemResult(string Id, string Title, string? Error = null, bool Unchanged = false);
public sealed record TaskBulkEditUndo(UpdateTaskRequest Edit, DateTimeOffset? PlannedAt, DateTimeOffset? DeadlineAt, DateTimeOffset? CompletedAt);
public sealed record TaskBulkUndo(string Id, string Title, IReadOnlyList<TaskBulkEditUndo> Edits, IReadOnlyDictionary<string, long>? DeletedTasks,
    IReadOnlyList<TaskBulkItemResult>? Covered = null);
public sealed record TaskBulkResult(IReadOnlyList<TaskBulkItemResult> Items, IReadOnlyList<TaskBulkUndo> Undo);
