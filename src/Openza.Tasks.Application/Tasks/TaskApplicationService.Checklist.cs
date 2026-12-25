using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;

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
        if (!await sqlite.TrySetChecklistOrdersAsync(changes, cancellationToken).ConfigureAwait(false))
            throw new TaskConflictException(item.Id);
        return await ListChecklistItemsAsync(item.ParentId, cancellationToken).ConfigureAwait(false);
    }
}
