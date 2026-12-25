using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Application.Tasks;

public sealed partial class TaskApplicationService
{
    /// <summary>The checklist items (direct child tasks) of a task, in their shared order.</summary>
    public async Task<IReadOnlyList<TaskItem>> ListChecklistItemsAsync(string parentId, CancellationToken cancellationToken = default)
    {
        var items = await Store.GetTasksAsync(new TaskQuery
        {
            Kind = TaskListKind.All,
            ParentId = parentId,
            IncludeSubtasks = true,
        }, cancellationToken).ConfigureAwait(false);
        return ChecklistOrdering.Sort(items.Where(item => item.ParentId == parentId));
    }

    /// <summary>
    /// Moves a checklist item among the items of its task and returns the checklist in its new order.
    /// Fails with <see cref="TaskConflictException"/> and changes nothing when the item or a neighbour that
    /// had to be renumbered changed meanwhile, or when <paramref name="expectedRevision"/> no longer matches.
    /// </summary>
    public async Task<IReadOnlyList<TaskItem>> MoveChecklistItemAsync(string itemId, ChecklistMove move, string? relativeToId = null,
        long? expectedRevision = null, CancellationToken cancellationToken = default)
    {
        if (Store is not SqliteTaskStore sqlite)
            throw new NotSupportedException("Moving checklist items needs the local database.");
        var item = await RequireTaskAsync(itemId, cancellationToken).ConfigureAwait(false);
        if (expectedRevision is { } revision && revision != item.Revision)
            throw new TaskConflictException(item.Id);
        if (string.IsNullOrWhiteSpace(item.ParentId))
            throw new ArgumentException("Only a checklist item, a task under another task, can be moved in a checklist.", nameof(itemId));

        var siblings = await ListChecklistItemsAsync(item.ParentId, cancellationToken).ConfigureAwait(false);
        var changes = ChecklistOrdering.PlanMove(siblings, item.Id, move, relativeToId);
        if (changes.Count == 0) return siblings;
        await ApplyChecklistOrderChangesAsync(sqlite, changes, item.Id, cancellationToken).ConfigureAwait(false);
        return await ListChecklistItemsAsync(item.ParentId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Adds an item at the bottom of a task's checklist: a child task with status None in the parent's space
    /// and project. Items made within the same second would otherwise tie, so when the new item ties with
    /// another, or the checklist already has a chosen order, it gets an explicit place after the others.
    /// </summary>
    public async Task<TaskItem> AddChecklistItemAsync(string parentId, string title, CancellationToken cancellationToken = default)
    {
        var parent = await RequireTaskAsync(parentId, cancellationToken).ConfigureAwait(false);
        var created = await CreateTaskAsync(new CreateTaskRequest
        {
            Title = title,
            ParentId = parent.Id,
            Space = parent.SpaceId,
            Project = parent.ProjectId,
            Status = TaskWorkflowStatus.None,
        }, cancellationToken).ConfigureAwait(false);
        if (Store is not SqliteTaskStore sqlite) return created;
        var siblings = await ListChecklistItemsAsync(parent.Id, cancellationToken).ConfigureAwait(false);
        var needsPlace = siblings.Any(item => item.Id != created.Id &&
            (item.ChecklistOrder is not null || item.CreatedAt.ToUnixTimeSeconds() == created.CreatedAt.ToUnixTimeSeconds()));
        if (!needsPlace) return created;
        var changes = ChecklistOrdering.PlanMove(siblings, created.Id, ChecklistMove.Last);
        if (changes.Count > 0) await ApplyChecklistOrderChangesAsync(sqlite, changes, created.Id, cancellationToken).ConfigureAwait(false);
        return await RequireTaskAsync(created.Id, cancellationToken).ConfigureAwait(false);
    }

    private async Task ApplyChecklistOrderChangesAsync(SqliteTaskStore sqlite, IReadOnlyList<ChecklistOrderChange> changes, string conflictId,
        CancellationToken cancellationToken)
    {
        if (PersonalCloudTarget() is { } target && await sqlite.SupportsPersonalCloudWorkspaceAsync(target.InstanceId, cancellationToken).ConfigureAwait(false))
        {
            // One transaction: each item that already reached the cloud gets a task.patch with its new place, the
            // rest change only here. A cloud too old for the order keeps the patches waiting on this computer.
            using var lease = AcquirePersonalCloudAuthoringLease();
            try
            {
                await sqlite.ExecuteInTransactionAsync(async () =>
                {
                    foreach (var change in changes)
                    {
                        var current = await RequireTaskAsync(change.TaskId, cancellationToken).ConfigureAwait(false);
                        if (current.Revision != change.ExpectedRevision) throw new TaskConflictException(conflictId);
                        if (await sqlite.IsPersonalCloudTaskRecoveryCopyAsync(target.InstanceId, current.Id, cancellationToken).ConfigureAwait(false) ||
                            !await sqlite.HasPersonalCloudEntityVersionAsync(target.InstanceId, current.Id, cancellationToken).ConfigureAwait(false))
                        {
                            if (!await sqlite.TrySetChecklistOrdersAsync([change], cancellationToken).ConfigureAwait(false))
                                throw new TaskConflictException(conflictId);
                            continue;
                        }
                        await sqlite.PatchTaskWithPersonalCloudIntentAsync(current.Id,
                            new Dictionary<string, object?> { ["checklistOrder"] = change.Order },
                            current.Revision, target.InstanceId, target.DeviceId, cancellationToken).ConfigureAwait(false);
                    }
                    return true;
                }, cancellationToken, immediate: true).ConfigureAwait(false);
            }
            catch (PersonalCloudK0ContractException error) when (error.Code == "version_conflict")
            {
                throw new TaskConflictException(conflictId);
            }
        }
        else if (!await sqlite.TrySetChecklistOrdersAsync(changes, cancellationToken).ConfigureAwait(false))
        {
            throw new TaskConflictException(conflictId);
        }
    }
}
