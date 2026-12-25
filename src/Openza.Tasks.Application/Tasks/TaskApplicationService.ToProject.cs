using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Core.Services;

namespace Openza.Tasks.Application.Tasks;

/// <summary>
/// Turn into project: a task's checklist items (its child tasks) become the tasks of a new project
/// in the same Space, named after the task, and the task itself goes to Recently deleted. Items
/// linked to Todoist stay under the task. A task linked to another app stays, still linked. Nothing
/// is written to Todoist or Microsoft To Do.
/// </summary>
public sealed partial class TaskApplicationService
{
    public const string ToProjectChangedMessage = "This task changed. Try again.";

    /// <summary>What Turn into project would do, without writing anything.</summary>
    public async Task<TaskToProjectPlan> PreviewTaskToProjectAsync(string id, long? expectedRevision = null,
        CancellationToken cancellationToken = default)
    {
        var (plan, _) = await BuildTaskToProjectPlanAsync(id, expectedRevision, cancellationToken).ConfigureAwait(false);
        return plan;
    }

    /// <summary>Makes a restore point with <paramref name="backup"/>, then turns the task into a project.</summary>
    public Task<TaskToProjectResult> TurnTaskIntoProjectAsync(string id, long? expectedRevision, BackupService backup,
        CancellationToken cancellationToken = default) =>
        TurnTaskIntoProjectAsync(id, expectedRevision, async token =>
            Path.GetFileName(await backup.CreateBackupAsync(BackupReasons.Manual, token,
                "Before Turn into project").ConfigureAwait(false)), cancellationToken);

    /// <summary>
    /// Makes a restore point, then, in one local transaction, creates the project, moves each item
    /// into it and deletes the original task last. If the restore point fails, nothing else happens.
    /// If anything changed since the plan was made, nothing changes.
    /// </summary>
    public async Task<TaskToProjectResult> TurnTaskIntoProjectAsync(string id, long? expectedRevision,
        Func<CancellationToken, Task<string>> createRestorePoint, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(createRestorePoint);
        using var lease = AcquirePersonalCloudAuthoringLease();
        var sqlite = Store as SqliteTaskStore
            ?? throw new OperationRestrictedException("Turn into project requires a local workspace database.");
        var (plan, snapshot) = await BuildTaskToProjectPlanAsync(id, expectedRevision, cancellationToken).ConfigureAwait(false);
        var restorePoint = await createRestorePoint(cancellationToken).ConfigureAwait(false);
        try
        {
            var projectId = await sqlite.ExecuteInTransactionAsync(async () =>
            {
                var (current, currentSnapshot) = await BuildTaskToProjectPlanAsync(id, null, cancellationToken).ConfigureAwait(false);
                if (current.Revision != plan.Revision || !SameRevisions(snapshot, currentSnapshot))
                    throw new TaskConflictException(id, ToProjectChangedMessage);

                // Queued in this order for Personal Cloud: the project, each item's change, the deletion last.
                var project = await CreateProjectAsync(current.SpaceId, current.ProjectName, current.ProjectNotes,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                foreach (var move in current.Moves)
                {
                    var task = await RequireTaskAsync(move.Id, cancellationToken).ConfigureAwait(false);
                    await EditBulkTaskAsync(task, new UpdateTaskRequest
                    {
                        TaskId = move.Id,
                        Project = OptionalValue<string?>.Set(project.Id),
                        ParentId = move.ParentId != move.PreviousParentId ? OptionalValue<string?>.Set(move.ParentId) : default,
                        Status = move.Status != move.PreviousStatus ? OptionalValue<TaskWorkflowStatus>.Set(move.Status) : default,
                    }, cancellationToken).ConfigureAwait(false);
                }
                if (current.DeletesOriginal)
                    await DeleteTaskSubtreeWithSummaryAsync(id, null, cancellationToken).ConfigureAwait(false);
                return project.Id;
            }, cancellationToken, immediate: true).ConfigureAwait(false);
            return new TaskToProjectResult(plan, projectId, restorePoint, plan.DeletesOriginal);
        }
        catch (PersonalCloudK0ContractException error) when (error.Code == "version_conflict")
        {
            throw new TaskConflictException(id, ToProjectChangedMessage);
        }
    }

    private static bool SameRevisions(IReadOnlyDictionary<string, long> before, IReadOnlyDictionary<string, long> after) =>
        before.Count == after.Count && before.All(pair => after.TryGetValue(pair.Key, out var revision) && revision == pair.Value);

    private async Task<(TaskToProjectPlan Plan, IReadOnlyDictionary<string, long> Revisions)> BuildTaskToProjectPlanAsync(
        string id, long? expectedRevision, CancellationToken cancellationToken)
    {
        var original = await RequireTaskAsync(id, cancellationToken).ConfigureAwait(false);
        if (expectedRevision is not null && expectedRevision.Value != original.Revision)
            throw new TaskConflictException(id, ToProjectChangedMessage);
        var tasks = await Store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All, IncludeSubtasks = true }, cancellationToken).ConfigureAwait(false);
        var children = tasks.Where(task => task.ParentId is not null).ToLookup(task => task.ParentId!, StringComparer.Ordinal);
        IEnumerable<TaskItem> ChildrenOf(string parentId) =>
            children[parentId].OrderBy(task => task.CreatedAt).ThenBy(task => task.Id, StringComparer.Ordinal);

        var items = ChildrenOf(original.Id).ToArray();
        if (items.Length == 0)
            throw new ArgumentException("This task has no checklist items to turn into project tasks.", nameof(id));

        var revisions = new Dictionary<string, long>(StringComparer.Ordinal) { [original.Id] = original.Revision };
        var moves = new List<TaskToProjectMove>();
        var kept = new List<TaskToProjectKept>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { original.Id };
        foreach (var item in items)
        {
            // The item and everything under it, parents before their children.
            var subtree = new List<TaskItem>();
            var queue = new Queue<TaskItem>([item]);
            while (queue.TryDequeue(out var next))
            {
                if (!seen.Add(next.Id)) continue;
                subtree.Add(next);
                revisions[next.Id] = next.Revision;
                foreach (var child in ChildrenOf(next.Id)) queue.Enqueue(child);
            }
            // A Todoist subtask stays under the task it belongs to in Todoist, with anything under it.
            if (subtree.Any(TaskFieldCapabilities.IsProviderLinked))
            {
                kept.Add(new TaskToProjectKept(item.Id, item.Title, item.Revision, TaskFieldCapabilities.SourceName(
                    subtree.First(TaskFieldCapabilities.IsProviderLinked))));
                continue;
            }
            foreach (var task in subtree)
            {
                var isItem = ReferenceEquals(task, item);
                moves.Add(new TaskToProjectMove(
                    task.Id, task.Title, task.Revision,
                    ParentId: isItem ? null : task.ParentId,
                    Status: isItem && task.IsOpen ? TaskWorkflowStatus.Inbox : task.WorkflowStatus,
                    Completed: !task.IsOpen,
                    PreviousParentId: task.ParentId,
                    PreviousProjectId: task.ProjectId,
                    PreviousStatus: task.WorkflowStatus));
            }
        }
        if (moves.Count == 0)
            throw new OperationRestrictedException("None of this task's items can move: they are subtasks in the app the task came from.");

        var adopted = (await Store.GetProviderSourceItemsAsync(includeAdopted: true, cancellationToken: cancellationToken).ConfigureAwait(false))
            .Any(source => source.AdoptedTaskId == original.Id && source.AdoptionState == ProviderSourceAdoptionStates.Adopted);
        var linked = TaskFieldCapabilities.IsProviderLinked(original) || adopted;
        var deletesOriginal = !linked && kept.Count == 0;
        var plan = new TaskToProjectPlan(
            original.Id, original.Title, original.Revision, original.SpaceId, original.ProjectId,
            original.Title.Trim(), NullIfEmpty(original.Notes), moves, kept, deletesOriginal,
            deletesOriginal ? NotCarriedOver(original) : [],
            linked ? TaskFieldCapabilities.SourceName(original) : null);
        return (plan, revisions);
    }

    private static IReadOnlyList<string> NotCarriedOver(TaskItem task)
    {
        var lost = new List<string>();
        if (task.PlannedOn is not null || task.PlannedAt is not null) lost.Add("date");
        if (task.DeadlineOn is not null || task.DeadlineAt is not null) lost.Add("deadline");
        if (!string.IsNullOrWhiteSpace(task.EffectiveRecurrenceRule)) lost.Add("repeat");
        if (task.Labels.Count > 0) lost.Add("labels");
        if (task.Priority != 3) lost.Add("priority");
        if (task.ReminderAt is not null) lost.Add("reminder");
        if (task.ScheduledStart is not null) lost.Add("time block");
        return lost;
    }
}

/// <summary>
/// What Turn into project does. <see cref="Moves"/> lists every task that moves into the project, each
/// item followed by the deeper items under it, with what it had before, so the change can be undone.
/// </summary>
public sealed record TaskToProjectPlan(
    string TaskId,
    string TaskTitle,
    long Revision,
    string SpaceId,
    string? PreviousProjectId,
    string ProjectName,
    string? ProjectNotes,
    IReadOnlyList<TaskToProjectMove> Moves,
    IReadOnlyList<TaskToProjectKept> Kept,
    bool DeletesOriginal,
    IReadOnlyList<string> NotCarriedOver,
    string? LinkedTo);

/// <summary>A task that moves into the new project: where it ends up, and what it had before.</summary>
public sealed record TaskToProjectMove(
    string Id,
    string Title,
    long Revision,
    string? ParentId,
    TaskWorkflowStatus Status,
    bool Completed,
    string? PreviousParentId,
    string? PreviousProjectId,
    TaskWorkflowStatus PreviousStatus);

/// <summary>An item that stays under the original task because it is linked to another app.</summary>
public sealed record TaskToProjectKept(string Id, string Title, long Revision, string LinkedTo);

public sealed record TaskToProjectResult(TaskToProjectPlan Plan, string ProjectId, string RestorePoint, bool OriginalDeleted);
