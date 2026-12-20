using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Application.Tasks;

public sealed partial class TaskApplicationService
{
    public async Task<TaskBulkResult> EditTasksAsync(IReadOnlyList<string> ids, UpdateTaskRequest edit,
        CancellationToken cancellationToken = default)
    {
        var undo = new List<TaskBulkUndo>();
        var results = await RunBulkAsync(ids, edit.Space.IsSpecified, async (task, tree) =>
        {
            if (edit.Space.IsSpecified)
            {
                var space = await ResolveSpaceAsync(edit.Space.Value, cancellationToken);
                var linkedChild = tree.Skip(1).FirstOrDefault(child =>
                    child.SpaceId != space.Id && TaskFieldCapabilities.IsProviderLinked(child));
                if (linkedChild is not null)
                    throw new OperationRestrictedException($"Subtask “{linkedChild.Title}” is linked to a provider.");
            }
            await EditBulkTaskAsync(task, edit, cancellationToken);
            var inverses = new List<TaskBulkEditUndo>();
            foreach (var before in tree)
            {
                var after = await RequireTaskAsync(before.Id, cancellationToken);
                if (InvertBulkEdit(before, after) is { } inverse)
                    inverses.Add(inverse);
            }
            if (inverses.Count > 0)
                undo.Add(new TaskBulkUndo(task.Id, task.Title, inverses, null));
        }, cancellationToken);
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
                throw new OperationRestrictedException($"Subtask “{linkedChild.Title}” is linked to a provider.");
            await DeleteTaskSubtreeWithSummaryAsync(task.Id, task.Revision, cancellationToken);
            var deleted = await ReadBulkTrashAsync(cancellationToken);
            undo.Add(new TaskBulkUndo(task.Id, task.Title, [],
                tree.ToDictionary(before => before.Id, before => deleted[before.Id])));
        }, cancellationToken);
        return new TaskBulkResult(results, undo);
    }

    public async Task<IReadOnlyList<TaskBulkItemResult>> UndoTasksAsync(IReadOnlyList<TaskBulkUndo> undo,
        CancellationToken cancellationToken = default)
    {
        var results = new List<TaskBulkItemResult>();
        foreach (var item in undo)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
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

                    foreach (var (edit, _, _) in item.Edits)
                    {
                        var task = await Store.GetTaskAsync(edit.TaskId, cancellationToken);
                        if (task?.Revision != edit.ExpectedRevision)
                            throw new TaskConflictException(edit.TaskId);
                    }
                    foreach (var (edit, plannedAt, deadlineAt) in item.Edits)
                    {
                        var current = await RequireTaskAsync(edit.TaskId, cancellationToken);
                        await EditBulkTaskAsync(current, edit, cancellationToken, plannedAt, deadlineAt);
                    }
                }, cancellationToken);
                results.Add(new TaskBulkItemResult(item.Id, item.Title));
            }
            catch (TaskConflictException error)
            {
                var title = item.Id == error.TaskId ? item.Title :
                    (await Store.GetTaskAsync(error.TaskId, cancellationToken))?.Title ?? error.TaskId;
                results.Add(new TaskBulkItemResult(error.TaskId, title, error.Message));
            }
            catch (Exception error) when (IsBulkItemFailure(error))
            {
                results.Add(new TaskBulkItemResult(item.Id, item.Title, error.Message));
            }
        }
        return results;
    }

    private async Task<IReadOnlyList<TaskBulkItemResult>> RunBulkAsync(IReadOnlyList<string> ids, bool includeTree,
        Func<TaskItem, IReadOnlyList<TaskItem>, Task> action, CancellationToken cancellationToken)
    {
        var tasks = await ListTasksAsync(new TaskQuery { Kind = TaskListKind.All, IncludeSubtasks = true }, cancellationToken);
        var byId = tasks.ToDictionary(task => task.Id, StringComparer.Ordinal);
        var children = tasks.ToLookup(task => task.ParentId, StringComparer.Ordinal);
        var selection = ids.Distinct(StringComparer.Ordinal).ToArray();
        var selected = selection.ToHashSet(StringComparer.Ordinal);
        var results = new List<TaskBulkItemResult>();
        foreach (var id in selection)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!byId.TryGetValue(id, out var task))
            {
                results.Add(new TaskBulkItemResult(id, id, "Task not found."));
                continue;
            }
            if (includeTree && HasSelectedAncestor(task)) continue;
            try
            {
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
                        throw new OperationRestrictedException("This provider-linked subtask cannot be moved or deleted on its own.");
                    await action(task, tree);
                }, cancellationToken);
                results.Add(new TaskBulkItemResult(id, task.Title));
            }
            catch (Exception error) when (IsBulkItemFailure(error))
            {
                results.Add(new TaskBulkItemResult(id, task.Title, error.Message));
            }
        }
        return results;

        bool HasSelectedAncestor(TaskItem item)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal) { item.Id };
            while (item.ParentId is { } parent && seen.Add(parent) && byId.TryGetValue(parent, out var ancestor))
            {
                if (selected.Contains(parent)) return true;
                item = ancestor;
            }
            return false;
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
        DateTimeOffset? plannedAt = null, DateTimeOffset? deadlineAt = null)
    {
        using var lease = AcquirePersonalCloudAuthoringLease();
        edit = edit with { TaskId = task.Id, ExpectedRevision = task.Revision };
        if (Store is not SqliteTaskStore sqlite || PersonalCloudTarget() is not { } cloud ||
            TaskFieldCapabilities.IsProviderLinked(task) || edit.Space.IsSpecified || edit.Completed.IsSpecified ||
            await sqlite.IsPersonalCloudTaskRecoveryCopyAsync(cloud.InstanceId, task.Id, cancellationToken))
        {
            var updated = await UpdateTaskAsync(edit, cancellationToken);
            if (plannedAt is not null || deadlineAt is not null)
            {
                if (!await Store.TryUpsertTaskWithPendingUpdatesAsync(updated with
                {
                    PlannedAt = plannedAt ?? updated.PlannedAt,
                    DeadlineAt = deadlineAt ?? updated.DeadlineAt,
                }, updated.Revision, null, null, cancellationToken: cancellationToken))
                    throw new TaskConflictException(task.Id);
            }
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

    private static bool IsBulkItemFailure(Exception error) => error is ArgumentException or KeyNotFoundException or
        TaskConflictException or OperationRestrictedException or ReferenceResolutionException or
        PersonalCloudK0ContractException or ProviderLinkedTaskDeleteException;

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
            prior.DeadlineOn.IsSpecified ? before.DeadlineAt : null) : null;

        static OptionalValue<T> Reverse<T>(T before, T after) =>
            EqualityComparer<T>.Default.Equals(before, after) ? default : OptionalValue<T>.Set(before);
    }
}

public sealed record TaskBulkItemResult(string Id, string Title, string? Error = null);
public sealed record TaskBulkEditUndo(UpdateTaskRequest Edit, DateTimeOffset? PlannedAt, DateTimeOffset? DeadlineAt);
public sealed record TaskBulkUndo(string Id, string Title, IReadOnlyList<TaskBulkEditUndo> Edits, IReadOnlyDictionary<string, long>? DeletedTasks);
public sealed record TaskBulkResult(IReadOnlyList<TaskBulkItemResult> Items, IReadOnlyList<TaskBulkUndo> Undo);
