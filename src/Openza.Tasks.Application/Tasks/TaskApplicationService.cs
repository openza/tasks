using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Core.Sync;

namespace Openza.Tasks.Application.Tasks;

public sealed partial class TaskApplicationService(
    ITaskStore store,
    Func<PersonalCloudConnectionProfile?>? personalCloudConnection = null)
{
    public ITaskStore Store { get; } = store;
    public bool IsPersonalCloudConnected => PersonalCloudTarget() is not null;

    public Task InitializeAsync(CancellationToken cancellationToken = default) => Store.InitializeAsync(cancellationToken);

    public async Task<IReadOnlyList<PersonalCloudTaskConflict>> ListPersonalCloudTaskConflictsAsync(CancellationToken cancellationToken = default)
    {
        if (Store is not SqliteTaskStore sqlite || PersonalCloudTarget() is not { } target) return [];
        return await sqlite.GetPersonalCloudTaskConflictsAsync(target.InstanceId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Tasks that stay on this computer for a reason of its own: linked to a connected app while it has no access to connected
    /// apps, or with a note too long for Personal Cloud.
    /// </summary>
    public async Task<string?> DescribeTasksHeldForConnectedAppsAsync(CancellationToken cancellationToken = default)
    {
        if (Store is not SqliteTaskStore sqlite || PersonalCloudTarget() is not { } target) return null;
        var lines = new[]
        {
            SqliteTaskStore.DescribeHeldForConnectedApps(await sqlite.GetHeldForConnectedAppsAsync(target.InstanceId, cancellationToken).ConfigureAwait(false)),
            SqliteTaskStore.DescribeHeldForLongNotes(await sqlite.GetTasksHeldForLongNotesAsync(target.InstanceId, cancellationToken).ConfigureAwait(false)),
        }.OfType<string>().ToArray();
        return lines.Length == 0 ? null : string.Join(" ", lines);
    }

    public async Task ResolvePersonalCloudTaskConflictAsync(string taskId, bool keepDesktop, string revisionToken, CancellationToken cancellationToken = default)
    {
        using var lease = AcquirePersonalCloudAuthoringLease();
        if (Store is not SqliteTaskStore sqlite || PersonalCloudTarget() is not { } target)
            throw new PersonalCloudK0ContractException("not_connected", "Personal Cloud is not connected.");
        await sqlite.ResolvePersonalCloudTaskConflictAsync(target.InstanceId, taskId, keepDesktop, cancellationToken, revisionToken).ConfigureAwait(false);
    }
    public Task<IReadOnlyList<TaskItem>> ListTasksAsync(TaskQuery query, CancellationToken cancellationToken = default) => Store.GetTasksAsync(query, cancellationToken);

    public async Task<IReadOnlyDictionary<string, OpenWorkflowCounts>> ListProjectWorkflowCountsAsync(CancellationToken cancellationToken = default)
    {
        var tasks = await ListTasksAsync(new() { Kind = TaskListKind.Open, IncludeSubtasks = true }, cancellationToken);
        return TaskListProjection.CountProjectTasks(tasks).ByProject;
    }
    public Task<TaskItem?> GetTaskAsync(string id, CancellationToken cancellationToken = default) => Store.GetTaskAsync(id, cancellationToken);
    public Task<IReadOnlyList<SpaceItem>> ListSpacesAsync(CancellationToken cancellationToken = default) => Store.GetSpacesAsync(cancellationToken: cancellationToken);
    public Task<IReadOnlyList<ProjectItem>> ListProjectsAsync(string? spaceId = null, CancellationToken cancellationToken = default) => Store.GetProjectsAsync(spaceId, cancellationToken: cancellationToken);
    public Task<IReadOnlyList<LabelItem>> ListLabelsAsync(CancellationToken cancellationToken = default) => Store.GetLabelsAsync(cancellationToken);
    public Task<IReadOnlyList<GlobalSearchResult>> SearchAsync(GlobalSearchQuery query, CancellationToken cancellationToken = default) => Store.SearchAsync(query, cancellationToken);
    public Task<TaskCountSummary> GetCountsAsync(CancellationToken cancellationToken = default) => Store.GetTaskCountsAsync(cancellationToken: cancellationToken);

    public async Task<TaskItem> CreateTaskAsync(CreateTaskRequest request, CancellationToken cancellationToken = default)
    {
        using var connectionLease = AcquirePersonalCloudAuthoringLease();
        var title = request.Title.Trim();
        if (title.Length == 0)
        {
            throw new ArgumentException("A task title is required.", nameof(request));
        }

        var parent = await ResolveParentTaskAsync(request.ParentId, cancellationToken).ConfigureAwait(false);
        var space = await ResolveSpaceAsync(request.Space ?? parent?.SpaceId, cancellationToken).ConfigureAwait(false);
        if (parent is not null && !string.Equals(parent.SpaceId, space.Id, StringComparison.Ordinal))
            throw new ArgumentException("A subtask must use the same space as its parent.", nameof(request));
        var project = await ResolveProjectAsync(request.Project, space.Id, cancellationToken).ConfigureAwait(false);
        var (scheduledStart, scheduledEnd, durationMinutes) = ResolveCreateSchedule(request);
        var now = DateTimeOffset.UtcNow;
        var task = new TaskItem
        {
            Id = $"task_{Guid.NewGuid():N}",
            SpaceId = space.Id,
            IntegrationId = IntegrationIds.Local,
            Title = title,
            Notes = NullIfEmpty(request.Notes),
            ProjectId = project?.Id,
            ParentId = parent?.Id,
            WorkflowStatus = request.Status,
            CompletionState = request.Completed ? TaskCompletionState.Completed : TaskCompletionState.Open,
            CompletedAt = request.Completed ? now : null,
            Priority = ValidatePriority(request.Priority),
            PlannedOn = request.PlannedOn,
            DeadlineOn = request.DeadlineOn,
            ReminderAt = ReminderValues.Validate(request.ReminderAt),
            ScheduledStart = scheduledStart,
            ScheduledEnd = scheduledEnd,
            DurationMinutes = durationMinutes,
            CreatedAt = now,
            UpdatedAt = now,
            Labels = await ResolveLabelsAsync(request.Labels, space.Id, cancellationToken).ConfigureAwait(false),
        };
        if (PersonalCloudTarget() is { } target && Store is SqliteTaskStore sqliteStore)
        {
            if (await sqliteStore.SupportsPersonalCloudWorkspaceAsync(target.InstanceId, cancellationToken).ConfigureAwait(false))
            {
                await sqliteStore.CreateRichTaskWithPersonalCloudIntentAsync(task, target.InstanceId, target.DeviceId, cancellationToken: cancellationToken).ConfigureAwait(false);
                return await RequireTaskAsync(task.Id, cancellationToken).ConfigureAwait(false);
            }
            var cloudBaseTask = task with
            {
                SpaceId = SpaceIds.Default,
                ProjectId = null,
                Notes = null,
                ParentId = null,
                WorkflowStatus = TaskWorkflowStatus.Inbox,
                CompletionState = TaskCompletionState.Open,
                CompletedAt = null,
                Priority = 2,
                PlannedOn = null,
                PlannedAt = null,
                DeadlineOn = null,
                DeadlineAt = null,
                Labels = [],
            };
            await sqliteStore.CreateTaskWithPersonalCloudIntentAsync(
                cloudBaseTask, target.InstanceId, target.DeviceId, cancellationToken).ConfigureAwait(false);
            var created = await RequireTaskAsync(task.Id, cancellationToken).ConfigureAwait(false);
            var hasExtendedState = task.SpaceId != cloudBaseTask.SpaceId || task.ProjectId is not null || task.Notes is not null ||
                task.WorkflowStatus != cloudBaseTask.WorkflowStatus || task.IsCompleted || task.Priority != cloudBaseTask.Priority ||
                task.PlannedOn is not null || task.DeadlineOn is not null || task.Labels.Count > 0;
            hasExtendedState |= task.ParentId is not null || task.ScheduledStart is not null || task.ScheduledEnd is not null || task.DurationMinutes is not null;
            if (hasExtendedState)
            {
                return await UpdateTaskAsync(new UpdateTaskRequest
                {
                    TaskId = task.Id,
                    ExpectedRevision = created.Revision,
                    Space = task.SpaceId == cloudBaseTask.SpaceId ? default : OptionalValue<string?>.Set(task.SpaceId),
                    Project = task.ProjectId is null ? default : OptionalValue<string?>.Set(task.ProjectId),
                    Notes = task.Notes is null ? default : OptionalValue<string?>.Set(task.Notes),
                    Status = task.WorkflowStatus == cloudBaseTask.WorkflowStatus ? default : OptionalValue<TaskWorkflowStatus>.Set(task.WorkflowStatus),
                    Completed = task.IsCompleted ? OptionalValue<bool>.Set(true) : default,
                    Priority = task.Priority == cloudBaseTask.Priority ? default : OptionalValue<int>.Set(task.Priority),
                    PlannedOn = task.PlannedOn is null ? default : OptionalValue<DateOnly?>.Set(task.PlannedOn),
                    DeadlineOn = task.DeadlineOn is null ? default : OptionalValue<DateOnly?>.Set(task.DeadlineOn),
                    ParentId = task.ParentId is null ? default : OptionalValue<string?>.Set(task.ParentId),
                    ScheduledStart = task.ScheduledStart is null ? default : OptionalValue<DateTimeOffset?>.Set(task.ScheduledStart),
                    DurationMinutes = task.DurationMinutes is null ? default : OptionalValue<int?>.Set(task.DurationMinutes),
                    Labels = task.Labels.Count == 0 ? default : OptionalValue<IReadOnlyList<string>>.Set(task.Labels.Select(label => label.Name).ToArray()),
                }, cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            await Store.UpsertTaskAsync(task, cancellationToken).ConfigureAwait(false);
        }
        return await Store.GetTaskAsync(task.Id, cancellationToken).ConfigureAwait(false) ?? task;
    }

    public Task<TaskItem> UpdateTaskFromSnapshotAsync(UpdateTaskRequest request, TaskItem snapshot, CancellationToken cancellationToken = default) =>
        WriteFromSnapshotAsync(snapshot, async current =>
        {
            if (request.OverlapsChanges(snapshot, current)) throw new TaskConflictException(current.Id);
            return await UpdateTaskAsync(request with { ExpectedRevision = current.Revision }, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    public Task<TaskItem> SetCompletedFromSnapshotAsync(TaskItem snapshot, bool completed, CancellationToken cancellationToken = default) =>
        WriteFromSnapshotAsync(snapshot, async current =>
        {
            if (current.CompletionState != snapshot.CompletionState)
                throw new TaskConflictException(current.Id);
            return await SetCompletedAsync(current.Id, completed, current.Revision, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    public Task<TaskDeletionPreview> DeleteTaskFromSnapshotAsync(TaskItem snapshot, CancellationToken cancellationToken = default) =>
        WriteFromSnapshotAsync(snapshot, current => DeleteTaskSubtreeWithSummaryAsync(current.Id, current.Revision, cancellationToken), cancellationToken);

    private async Task<T> WriteFromSnapshotAsync<T>(TaskItem snapshot, Func<TaskItem, Task<T>> write, CancellationToken cancellationToken)
    {
        using var connectionLease = AcquirePersonalCloudAuthoringLease();
        if (Store is SqliteTaskStore sqlite)
        {
            try
            {
                return await sqlite.ExecuteInTransactionAsync(WriteCurrentAsync, cancellationToken, immediate: true).ConfigureAwait(false);
            }
            catch (PersonalCloudK0ContractException error) when (error.Code == "version_conflict")
            {
                throw new TaskConflictException(snapshot.Id);
            }
        }
        return await WriteCurrentAsync().ConfigureAwait(false);

        async Task<T> WriteCurrentAsync()
        {
            var current = await Store.GetTaskAsync(snapshot.Id, cancellationToken).ConfigureAwait(false)
                ?? throw new TaskConflictException(snapshot.Id);
            return await write(current).ConfigureAwait(false);
        }
    }

    public Task<TaskItem> UpdateTaskAsync(UpdateTaskRequest request, CancellationToken cancellationToken = default) =>
        UpdateTaskAsync(request, cancellationToken, null, null, null);

    private async Task<TaskItem> UpdateTaskAsync(UpdateTaskRequest request, CancellationToken cancellationToken,
        DateTimeOffset? plannedAt, DateTimeOffset? deadlineAt, DateTimeOffset? completedAt)
    {
        var before = await RequireTaskAsync(request.TaskId, cancellationToken).ConfigureAwait(false);
        request = await PrepareRepeatEditAsync(request, before, cancellationToken).ConfigureAwait(false);
        return await WithRepeatRoundsAsync(before, () =>
            UpdateTaskWriteAsync(request, cancellationToken, plannedAt, deadlineAt, completedAt), cancellationToken).ConfigureAwait(false);
    }

    private async Task<TaskItem> UpdateTaskWriteAsync(UpdateTaskRequest request, CancellationToken cancellationToken,
        DateTimeOffset? plannedAt, DateTimeOffset? deadlineAt, DateTimeOffset? completedAt)
    {
        using var connectionLease = AcquirePersonalCloudAuthoringLease();
        var original = await RequireTaskAsync(request.TaskId, cancellationToken).ConfigureAwait(false);
        if (request.ParentId.IsSpecified && TaskFieldCapabilities.IsProviderLinked(original))
            throw new OperationRestrictedException("This task is linked to another app, so it can't be moved under a different task here. The other app would undo it.");
        if (request.DeadlineOn.IsSpecified && !TaskFieldCapabilities.CanEdit(original, "deadlineOn"))
        {
            if (request.DeadlineOn.Value != original.DeadlineOn)
                throw new OperationRestrictedException("Dates on recurring Microsoft To Do tasks are read-only in Openza.");
            request = request with { DeadlineOn = default };
        }
        if (request.PlannedOn.IsSpecified && !TaskFieldCapabilities.CanEdit(original, "plannedOn"))
        {
            if (request.PlannedOn.Value != original.PlannedOn)
                throw new OperationRestrictedException("Dates on recurring Microsoft To Do tasks are read-only in Openza.");
            request = request with { PlannedOn = default };
        }
        if (request.Title.IsSpecified &&
            !string.Equals(request.Title.Value?.Trim(), original.Title.Trim(), StringComparison.Ordinal) &&
            !TaskFieldCapabilities.CanEdit(original, "title"))
        {
            var provider = TaskFieldCapabilities.SourceName(original);
            var owner = provider == IntegrationIds.Todoist ? "Todoist" : IntegrationIds.DisplayName(provider);
            throw new PersonalCloudK0ContractException(
                "provider_restricted",
                $"{owner} owns this task's title; rename it in {owner} or put the note in Openza's notes.");
        }
        var target = HasCloudFieldEdits(request) ? PersonalCloudTarget() : null;
        var needsTransaction = request.ParentId.IsSpecified ||
            (target is not null && (request.ReminderAt.IsSpecified || request.ScheduledStart.IsSpecified ||
             request.ScheduledEnd.IsSpecified || request.DurationMinutes.IsSpecified));
        if (needsTransaction && Store is SqliteTaskStore sqliteStore)
        {
            return await sqliteStore.ExecuteInTransactionAsync(async () =>
            {
                // Any write since the snapshot was read is a conflict, even when this edit's own fields are no-ops.
                var current = await RequireTaskAsync(request.TaskId, cancellationToken).ConfigureAwait(false);
                if (current.Revision != original.Revision)
                    throw new TaskConflictException(original.Id);
                return await UpdateTaskCoreAsync(request, original, target, cancellationToken, plannedAt, deadlineAt, completedAt).ConfigureAwait(false);
            }, cancellationToken, immediate: request.ParentId.IsSpecified).ConfigureAwait(false);
        }
        return await UpdateTaskCoreAsync(request, original, target, cancellationToken, plannedAt, deadlineAt, completedAt).ConfigureAwait(false);
    }

    private async Task<TaskItem> UpdateTaskCoreAsync(UpdateTaskRequest request, TaskItem original,
        PersonalCloudConnectionProfile? cloudTarget, CancellationToken cancellationToken, DateTimeOffset? plannedAt,
        DateTimeOffset? deadlineAt, DateTimeOffset? completedAt)
    {
        var reminderAt = request.ReminderAt.IsSpecified ? ReminderValues.Validate(request.ReminderAt.Value) : original.ReminderAt;
        var expectedRevision = request.ExpectedRevision ?? original.Revision;
        var targetSpace = request.Space.IsSpecified
            ? await ResolveSpaceAsync(request.Space.Value, cancellationToken).ConfigureAwait(false)
            : null;
        var targetSpaceId = targetSpace?.Id ?? original.SpaceId;
        EnsureProviderSubtaskCanMoveToSpace(original, targetSpaceId);
        var targetParentId = request.ParentId.IsSpecified
            ? await ResolveParentIdAsync(request.TaskId, request.ParentId.Value, targetSpaceId, cancellationToken).ConfigureAwait(false)
            : targetSpaceId == original.SpaceId ? original.ParentId : null;
        ProjectItem? targetProject = null;
        string? targetProjectId;
        if (request.Project.IsSpecified)
        {
            targetProject = await ResolveProjectAsync(request.Project.Value, targetSpaceId, cancellationToken).ConfigureAwait(false);
            targetProjectId = targetProject?.Id;
        }
        else if (!request.Space.IsSpecified || original.ProjectId is null)
        {
            targetProjectId = original.ProjectId;
        }
        else
        {
            targetProject = (await Store.GetProjectsAsync(targetSpaceId, includeArchived: true, cancellationToken: cancellationToken).ConfigureAwait(false))
                .FirstOrDefault(project => project.Id == original.ProjectId);
            targetProjectId = targetProject?.Id;
        }

        var title = request.Title.IsSpecified ? request.Title.Value?.Trim() : original.Title;
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new ArgumentException("A task title is required.", nameof(request));
        }
        var titleUnchanged = TaskFieldCapabilities.IsProviderLinked(original)
            ? string.Equals(title.Trim(), original.Title.Trim(), StringComparison.Ordinal)
            : string.Equals(title, original.Title, StringComparison.Ordinal);
        if (request.Title.IsSpecified && titleUnchanged)
        {
            title = original.Title;
        }

        var plannedOn = request.PlannedOn.IsSpecified ? request.PlannedOn.Value : original.PlannedOn;
        var deadlineOn = request.DeadlineOn.IsSpecified ? request.DeadlineOn.Value : original.DeadlineOn;
        var (scheduledStart, scheduledEnd, durationMinutes) = ResolveSchedule(request, original);
        var notes = request.Notes.IsSpecified ? NullIfEmpty(request.Notes.Value) : original.Notes;
        var labels = request.Labels.IsSpecified
            ? await ResolveLabelsAsync(request.Labels.Value ?? [], targetSpaceId, cancellationToken).ConfigureAwait(false)
            : original.Labels.Where(label => label.IsVisibleIn(targetSpaceId)).ToArray();
        var targetCompletionState = request.Completed.IsSpecified
            ? request.Completed.Value ? TaskCompletionState.Completed : TaskCompletionState.Open
            : original.CompletionState;
        var completed = targetCompletionState == TaskCompletionState.Completed;
        var now = DateTimeOffset.UtcNow;
        var hasCloudFieldEdits = HasCloudFieldEdits(request);
        if (request.Priority.IsSpecified)
            ValidatePriority(request.Priority.Value);
        if (request.ReminderAt.IsSpecified && !hasCloudFieldEdits &&
            !request.LocalMetadataJson.IsSpecified && Store is SqliteTaskStore reminderStore)
        {
            if (!await reminderStore.TrySetTaskReminderAsync(original.Id, reminderAt, expectedRevision, cancellationToken).ConfigureAwait(false))
                throw new TaskConflictException(original.Id);
            return await RequireTaskAsync(original.Id, cancellationToken).ConfigureAwait(false);
        }
        if (hasCloudFieldEdits &&
            cloudTarget is { } target && Store is SqliteTaskStore sqliteStore &&
            !await sqliteStore.IsPersonalCloudTaskRecoveryCopyAsync(target.InstanceId, original.Id, cancellationToken).ConfigureAwait(false))
        {
            if (expectedRevision != original.Revision)
                throw new TaskConflictException(original.Id);

            if (request.ReminderAt.IsSpecified &&
                !await sqliteStore.TryReplaceTaskReminderAsync(original.Id, original.ReminderAt, reminderAt, cancellationToken).ConfigureAwait(false))
                throw new TaskConflictException(original.Id);

            var entityVersion = await ResolvePersonalCloudEntityVersionAsync(
                sqliteStore, target, original.Id, cancellationToken).ConfigureAwait(false);
            var changed = request.ReminderAt.IsSpecified;
            var scheduleFields = ScheduleCloudFields(original, scheduledStart, scheduledEnd, durationMinutes);
            if (scheduleFields.Count > 0)
            {
                // The transaction already validated the caller's revision; our own reminder write or publish staging may have bumped it since.
                var current = await RequireTaskAsync(original.Id, cancellationToken).ConfigureAwait(false);
                try
                {
                    await sqliteStore.PatchTaskWithPersonalCloudIntentAsync(
                        original.Id, scheduleFields, current.Revision, target.InstanceId, target.DeviceId, cancellationToken).ConfigureAwait(false);
                }
                catch (PersonalCloudK0ContractException error) when (error.Code == "version_conflict")
                {
                    throw new TaskConflictException(original.Id);
                }
                entityVersion = checked(entityVersion + 1);
                changed = true;
            }
            if (request.RecurrenceRule.IsSpecified && !string.Equals(original.RecurrenceRule, request.RecurrenceRule.Value, StringComparison.Ordinal))
            {
                var current = await RequireTaskAsync(original.Id, cancellationToken).ConfigureAwait(false);
                try
                {
                    await sqliteStore.PatchTaskWithPersonalCloudIntentAsync(original.Id,
                        new Dictionary<string, object?> { ["recurrenceRule"] = request.RecurrenceRule.Value },
                        current.Revision, target.InstanceId, target.DeviceId, cancellationToken).ConfigureAwait(false);
                }
                catch (PersonalCloudK0ContractException error) when (error.Code == "version_conflict")
                {
                    throw new TaskConflictException(original.Id);
                }
                entityVersion = checked(entityVersion + 1);
                changed = true;
            }
            var reopening = request.Completed.IsSpecified && original.IsCompleted && !completed;
            if (reopening)
            {
                await sqliteStore.ReopenTaskWithPersonalCloudIntentAsync(
                    original.Id, now, entityVersion, target.InstanceId, target.DeviceId, cancellationToken).ConfigureAwait(false);
                entityVersion = checked(entityVersion + 1);
                changed = true;
            }
            if (targetSpace is not null && !string.Equals(original.SpaceId, targetSpace.Id, StringComparison.Ordinal))
            {
                var treeVersions = await ResolvePersonalCloudTreeVersionsAsync(
                    sqliteStore, target, original, entityVersion, cancellationToken).ConfigureAwait(false);
                await sqliteStore.MoveTaskTreeToSpaceWithPersonalCloudIntentAsync(
                    original.Id, targetSpace.Id, targetSpace.Name, treeVersions,
                    target.InstanceId, target.DeviceId, cancellationToken).ConfigureAwait(false);
                entityVersion = checked(treeVersions[original.Id] + 1);
                changed = true;
            }
            if (request.ParentId.IsSpecified && original.ParentId != targetParentId)
            {
                await sqliteStore.MutateTaskRelationshipWithPersonalCloudIntentAsync(
                    original.Id, "task.setParent", targetParentId, null, entityVersion,
                    target.InstanceId, target.DeviceId, cancellationToken).ConfigureAwait(false);
                entityVersion = checked(entityVersion + 1);
                changed = true;
            }
            if (targetProject is not null && !string.Equals(original.ProjectId, targetProject.Id, StringComparison.Ordinal))
            {
                await sqliteStore.MutateTaskRelationshipWithPersonalCloudIntentAsync(
                    original.Id, "task.setProject", targetProject.Id, targetProject.Name, entityVersion,
                    target.InstanceId, target.DeviceId, cancellationToken).ConfigureAwait(false);
                entityVersion = checked(entityVersion + 1);
                changed = true;
            }
            else if (request.Project.IsSpecified && targetProjectId is null && original.ProjectId is not null &&
                     string.Equals(targetSpaceId, original.SpaceId, StringComparison.Ordinal))
            {
                await sqliteStore.MutateTaskRelationshipWithPersonalCloudIntentAsync(
                    original.Id, "task.setProject", null, null, entityVersion,
                    target.InstanceId, target.DeviceId, cancellationToken).ConfigureAwait(false);
                entityVersion = checked(entityVersion + 1);
                changed = true;
            }
            if (request.Labels.IsSpecified)
            {
                var priorLabels = original.Labels.Where(label => label.IsVisibleIn(targetSpaceId)).ToArray();
                var originalLabelIds = priorLabels.Select(label => label.Id).ToHashSet(StringComparer.Ordinal);
                var targetLabelIds = labels.Select(label => label.Id).ToHashSet(StringComparer.Ordinal);
                foreach (var removed in priorLabels.Where(label => !targetLabelIds.Contains(label.Id)))
                {
                    await sqliteStore.MutateTaskRelationshipWithPersonalCloudIntentAsync(
                        original.Id, "task.removeLabel", removed.Id, null, entityVersion,
                        target.InstanceId, target.DeviceId, cancellationToken).ConfigureAwait(false);
                    entityVersion = checked(entityVersion + 1);
                    changed = true;
                }
                foreach (var added in labels.Where(label => !originalLabelIds.Contains(label.Id)))
                {
                    if (added.SpaceId is not null)
                    {
                        await sqliteStore.ResolveAndUpsertLabelAsync(added, cancellationToken).ConfigureAwait(false);
                        await sqliteStore.QueueScopedLabelAsync(added, target, cancellationToken).ConfigureAwait(false);
                    }
                    await sqliteStore.MutateTaskRelationshipWithPersonalCloudIntentAsync(
                        original.Id, "task.addLabel", added.Id, added.Name, entityVersion,
                        target.InstanceId, target.DeviceId, cancellationToken).ConfigureAwait(false);
                    entityVersion = checked(entityVersion + 1);
                    changed = true;
                }
            }
            var titleChanged = TaskFieldCapabilities.IsProviderLinked(original)
                ? !string.Equals(original.Title.Trim(), title.Trim(), StringComparison.Ordinal)
                : !string.Equals(original.Title, title, StringComparison.Ordinal);
            if (request.Title.IsSpecified && titleChanged)
            {
                if (TaskFieldCapabilities.CanWriteProviderTitle(original))
                {
                    var current = await RequireTaskAsync(original.Id, cancellationToken).ConfigureAwait(false);
                    var titleUpdated = current with { Title = title!, UpdatedAt = now };
                    var providerTitleIntent = ProviderWriteBackPlanner.CreateTitleUpdate(original, titleUpdated, now)
                        ?? throw new OperationRestrictedException("This task's title can only be changed in the app it came from.");
                    if (!await sqliteStore.TryUpsertTaskWithPendingUpdatesAsync(
                        titleUpdated, current.Revision, null, null, providerTitleIntent, cancellationToken).ConfigureAwait(false))
                        throw new TaskConflictException(original.Id);
                }
                else
                {
                    await sqliteStore.UpdateTaskTitleWithPersonalCloudIntentAsync(
                        original.Id, title!, entityVersion, target.InstanceId, target.DeviceId, cancellationToken).ConfigureAwait(false);
                    entityVersion = checked(entityVersion + 1);
                }
                changed = true;
            }
            if (request.Status.IsSpecified && original.WorkflowStatus != request.Status.Value)
            {
                await sqliteStore.UpdateTaskWorkflowStatusWithPersonalCloudIntentAsync(
                    original.Id, request.Status.Value, entityVersion, target.InstanceId, target.DeviceId, cancellationToken).ConfigureAwait(false);
                entityVersion = checked(entityVersion + 1);
                changed = true;
            }
            if (request.Priority.IsSpecified)
            {
                var priority = ValidatePriority(request.Priority.Value);
                if (original.Priority != priority)
                {
                    await sqliteStore.UpdateTaskPriorityWithPersonalCloudIntentAsync(
                        original.Id, priority, entityVersion, target.InstanceId, target.DeviceId, cancellationToken).ConfigureAwait(false);
                    entityVersion = checked(entityVersion + 1);
                    changed = true;
                }
            }
            if (request.PlannedOn.IsSpecified && (original.PlannedOn != plannedOn || original.PlannedAt != plannedAt))
            {
                if (plannedAt is { } exact)
                    await sqliteStore.UpdateTaskPlannedAtWithPersonalCloudIntentAsync(
                        original.Id, exact, entityVersion, target.InstanceId, target.DeviceId, cancellationToken).ConfigureAwait(false);
                else
                    await sqliteStore.UpdateTaskPlannedOnWithPersonalCloudIntentAsync(
                        original.Id, plannedOn, entityVersion, target.InstanceId, target.DeviceId, cancellationToken).ConfigureAwait(false);
                entityVersion = checked(entityVersion + 1);
                changed = true;
            }
            if (request.Notes.IsSpecified && !string.Equals(original.Notes, notes, StringComparison.Ordinal))
            {
                await sqliteStore.UpdateTaskNotesWithPersonalCloudIntentAsync(
                    original.Id, notes, entityVersion, target.InstanceId, target.DeviceId, cancellationToken).ConfigureAwait(false);
                entityVersion = checked(entityVersion + 1);
                changed = true;
            }
            if (request.DeadlineOn.IsSpecified && (original.DeadlineOn != deadlineOn ||
                (deadlineAt is not null && original.DeadlineAt != deadlineAt) ||
                (original.DeadlineAt is not null && TaskFieldCapabilities.SourceName(original) != IntegrationIds.MicrosoftToDo)))
            {
                if (deadlineAt is not null)
                {
                    // Only a task patch can carry an exact deadline time.
                    var current = await RequireTaskAsync(original.Id, cancellationToken).ConfigureAwait(false);
                    await sqliteStore.PatchTaskWithPersonalCloudIntentAsync(original.Id,
                        new Dictionary<string, object?> { ["deadlineOn"] = null, ["deadlineAt"] = CloudMoment(deadlineAt) },
                        current.Revision, target.InstanceId, target.DeviceId, cancellationToken).ConfigureAwait(false);
                }
                else
                    await sqliteStore.UpdateTaskDeadlineOnWithPersonalCloudIntentAsync(
                        original.Id, deadlineOn, entityVersion, target.InstanceId, target.DeviceId, cancellationToken).ConfigureAwait(false);
                entityVersion = checked(entityVersion + 1);
                changed = true;
            }
            if (request.Completed.IsSpecified && original.IsCompleted != completed && !reopening)
            {
                if (completed)
                {
                    await sqliteStore.CompleteTaskWithPersonalCloudIntentAsync(
                        original.Id, completedAt ?? now, entityVersion, target.InstanceId, target.DeviceId, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await sqliteStore.ReopenTaskWithPersonalCloudIntentAsync(
                        original.Id, now, entityVersion, target.InstanceId, target.DeviceId, cancellationToken).ConfigureAwait(false);
                }
                changed = true;
            }
            if (request.LocalMetadataJson.IsSpecified &&
                !string.Equals(original.LocalMetadataJson, request.LocalMetadataJson.Value, StringComparison.Ordinal))
            {
                var current = await RequireTaskAsync(original.Id, cancellationToken).ConfigureAwait(false);
                if (!await Store.TryUpsertTaskWithPendingUpdatesAsync(
                    current with { LocalMetadataJson = request.LocalMetadataJson.Value, UpdatedAt = now },
                    current.Revision, null, null, null, cancellationToken).ConfigureAwait(false))
                    throw new TaskConflictException(original.Id);
                changed = true;
            }
            return changed
                ? await RequireTaskAsync(original.Id, cancellationToken).ConfigureAwait(false)
                : original;
        }
        var updated = original with
        {
            Title = title,
            Notes = notes,
            SpaceId = targetSpaceId,
            ProjectId = targetProjectId,
            ParentId = targetParentId,
            WorkflowStatus = request.Status.IsSpecified ? request.Status.Value : original.WorkflowStatus,
            CompletionState = targetCompletionState,
            CompletedAt = completed ? completedAt ?? original.CompletedAt ?? now : null,
            Priority = request.Priority.IsSpecified ? ValidatePriority(request.Priority.Value) : original.Priority,
            PlannedOn = plannedOn,
            PlannedAt = request.PlannedOn.IsSpecified
                ? plannedAt ?? ProviderWriteBackPlanner.PreserveExactTime(plannedOn, original.PlannedOn, original.PlannedAt)
                : original.PlannedAt,
            ReminderAt = reminderAt,
            ScheduledStart = scheduledStart,
            ScheduledEnd = scheduledEnd,
            DurationMinutes = durationMinutes,
            DeadlineOn = deadlineOn,
            DeadlineAt = request.DeadlineOn.IsSpecified
                ? deadlineAt ?? ProviderWriteBackPlanner.PreserveExactTime(deadlineOn, original.DeadlineOn, original.DeadlineAt)
                : original.DeadlineAt,
            Labels = labels,
            LocalMetadataJson = request.LocalMetadataJson.IsSpecified ? request.LocalMetadataJson.Value : original.LocalMetadataJson,
            RecurrenceRule = request.RecurrenceRule.IsSpecified ? request.RecurrenceRule.Value : original.RecurrenceRule,
            UpdatedAt = now,
        };
        var pendingCompletion = original.IsCompleted == completed
            ? null
            : ProviderWriteBackPlanner.CreateCompletion(original, completed, now);
        if (pendingCompletion is not null && completed && completedAt is not null)
            pendingCompletion = pendingCompletion with { CompletedAt = completedAt };
        var pendingDate = ProviderWriteBackPlanner.CreateDateUpdate(original, updated, now);
        var pendingTitle = ProviderWriteBackPlanner.CreateTitleUpdate(original, updated, now);
        bool updatedSuccessfully;
        if (targetSpaceId != original.SpaceId && Store is SqliteTaskStore moveStore)
        {
            updatedSuccessfully = await moveStore.TryUpsertTaskWithPendingUpdatesAndMoveTaskTreeAsync(
                updated, expectedRevision, pendingCompletion, pendingDate, pendingTitle, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            if (targetSpaceId != original.SpaceId &&
                (await GetTaskChildCountsAsync(cancellationToken).ConfigureAwait(false)).GetValueOrDefault(original.Id) > 0)
                throw new ArgumentException("This task store cannot atomically move a task with subtasks to another space.", nameof(request));
            updatedSuccessfully = await Store.TryUpsertTaskWithPendingUpdatesAsync(
                updated, expectedRevision, pendingCompletion, pendingDate, pendingTitle, cancellationToken).ConfigureAwait(false);
        }
        if (!updatedSuccessfully)
        {
            throw new TaskConflictException(original.Id);
        }
        return await RequireTaskAsync(original.Id, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TaskItem> MoveTaskToSpaceAsync(
        string id,
        string targetSpace,
        long? expectedRevision = null,
        CancellationToken cancellationToken = default)
    {
        using var connectionLease = AcquirePersonalCloudAuthoringLease();
        var original = await RequireTaskAsync(id, cancellationToken).ConfigureAwait(false);
        if (expectedRevision is not null && expectedRevision.Value != original.Revision)
            throw new TaskConflictException(id);

        var target = await ResolveSpaceAsync(targetSpace, cancellationToken).ConfigureAwait(false);
        EnsureProviderSubtaskCanMoveToSpace(original, target.Id);
        if (string.Equals(original.SpaceId, target.Id, StringComparison.Ordinal))
            return original;

        if (PersonalCloudTarget() is { } cloud && Store is SqliteTaskStore sqliteStore &&
            !await sqliteStore.IsPersonalCloudTaskRecoveryCopyAsync(cloud.InstanceId, original.Id, cancellationToken).ConfigureAwait(false))
        {
            var rootVersion = await ResolvePersonalCloudEntityVersionAsync(
                sqliteStore, cloud, original.Id, cancellationToken).ConfigureAwait(false);
            var treeVersions = await ResolvePersonalCloudTreeVersionsAsync(
                sqliteStore, cloud, original, rootVersion, cancellationToken).ConfigureAwait(false);
            await sqliteStore.MoveTaskTreeToSpaceWithPersonalCloudIntentAsync(
                original.Id, target.Id, target.Name, treeVersions,
                cloud.InstanceId, cloud.DeviceId, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await Store.MoveTaskToSpaceAsync(original.Id, target.Id, cancellationToken).ConfigureAwait(false);
        }

        return await RequireTaskAsync(original.Id, cancellationToken).ConfigureAwait(false);
    }

    private static void EnsureProviderSubtaskCanMoveToSpace(TaskItem task, string targetSpaceId)
    {
        if (task.ParentId is not null && task.SpaceId != targetSpaceId && TaskFieldCapabilities.IsProviderLinked(task))
            throw new OperationRestrictedException("A linked subtask can't move to another space on its own. Move the main task, and its subtasks go with it.");
    }

    public async Task<TaskItem> SetCompletedAsync(string id, bool completed, long? expectedRevision = null, CancellationToken cancellationToken = default)
    {
        using var connectionLease = AcquirePersonalCloudAuthoringLease();
        var before = await RequireTaskAsync(id, cancellationToken).ConfigureAwait(false);
        return await WithRepeatRoundsAsync(before, () =>
            SetCompletedWriteAsync(id, completed, expectedRevision, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    private async Task<TaskItem> SetCompletedWriteAsync(string id, bool completed, long? expectedRevision, CancellationToken cancellationToken)
    {
        var original = await RequireTaskAsync(id, cancellationToken).ConfigureAwait(false);
        if (original.IsCompleted == completed)
        {
            return original;
        }
        if (expectedRevision is not null && expectedRevision.Value != original.Revision)
            throw new TaskConflictException(id);
        var now = DateTimeOffset.UtcNow;
        if (PersonalCloudTarget() is { } target && Store is SqliteTaskStore sqliteStore &&
            !await sqliteStore.IsPersonalCloudTaskRecoveryCopyAsync(target.InstanceId, original.Id, cancellationToken).ConfigureAwait(false))
        {
            var entityVersion = await ResolvePersonalCloudEntityVersionAsync(
                sqliteStore, target, original.Id, cancellationToken).ConfigureAwait(false);
            if (completed)
            {
                await sqliteStore.CompleteTaskWithPersonalCloudIntentAsync(
                    original.Id, now, entityVersion, target.InstanceId, target.DeviceId, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await sqliteStore.ReopenTaskWithPersonalCloudIntentAsync(
                    original.Id, now, entityVersion, target.InstanceId, target.DeviceId, cancellationToken).ConfigureAwait(false);
            }
            return await RequireTaskAsync(id, cancellationToken).ConfigureAwait(false);
        }
        var updated = original with
        {
            CompletionState = completed ? TaskCompletionState.Completed : TaskCompletionState.Open,
            CompletedAt = completed ? original.CompletedAt ?? now : null,
            UpdatedAt = now,
        };
        var pending = ProviderWriteBackPlanner.CreateCompletion(original, completed, now);
        if (!await Store.TryUpsertTaskWithPendingUpdatesAsync(updated, expectedRevision ?? original.Revision, pending, null, null, cancellationToken).ConfigureAwait(false))
        {
            throw new TaskConflictException(id);
        }
        return await RequireTaskAsync(id, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TaskDeletionPreview> GetTaskDeletionPreviewAsync(string id, long? expectedRevision = null, CancellationToken cancellationToken = default)
    {
        using var connectionLease = AcquirePersonalCloudAuthoringLease();
        var plan = await PrepareTaskSubtreeDeletionAsync(id, expectedRevision, cancellationToken).ConfigureAwait(false);
        return plan.Preview;
    }

    public async Task DeleteTaskAsync(string id, long? expectedRevision = null, CancellationToken cancellationToken = default)
    {
        _ = await DeleteTaskSubtreeWithSummaryAsync(id, expectedRevision, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TaskDeletionPreview> DeleteTaskSubtreeWithSummaryAsync(string id, long? expectedRevision = null, CancellationToken cancellationToken = default,
        bool permanently = false)
    {
        using var connectionLease = AcquirePersonalCloudAuthoringLease();
        var plan = await PrepareTaskSubtreeDeletionAsync(id, expectedRevision, cancellationToken).ConfigureAwait(false);
        var linked = plan.Tasks.Where(IsRemovableFromConnectedApp).ToArray();
        if (linked.Length == 0 || Store is not SqliteTaskStore linkedStore)
            return await DeletePreparedSubtreeAsync(id, plan, permanently, cancellationToken).ConfigureAwait(false);
        // The connected app keeps its task: unlinked here first, then deleted in Openza, both or neither.
        return await linkedStore.ExecuteInTransactionAsync(async () =>
        {
            foreach (var task in linked)
                await linkedStore.UnlinkFromConnectedAppAsync(task.Id, PersonalCloudTarget()?.InstanceId, cancellationToken).ConfigureAwait(false);
            if (PersonalCloudTarget() is { } cloud)
                await linkedStore.PrepareSourceUnlinksAsync(cloud.InstanceId, cloud.DeviceId, artifactVersion: null, cancellationToken).ConfigureAwait(false);
            var unlinked = await PrepareTaskSubtreeDeletionAsync(id, expectedRevision: null, cancellationToken).ConfigureAwait(false);
            return await DeletePreparedSubtreeAsync(id, unlinked, permanently, cancellationToken).ConfigureAwait(false);
        }, cancellationToken, immediate: true).ConfigureAwait(false);
    }

    /// <summary>A task from Microsoft To Do or Todoist, which Delete removes from Openza only.</summary>
    private static bool IsRemovableFromConnectedApp(TaskItem task) =>
        task.IntegrationId == IntegrationIds.Local &&
        task.SourceIntegrationId is IntegrationIds.MicrosoftToDo or IntegrationIds.Todoist;

    private async Task<TaskDeletionPreview> DeletePreparedSubtreeAsync(string id, TaskSubtreeDeletionPlan plan, bool permanently,
        CancellationToken cancellationToken)
    {
        if (PersonalCloudTarget() is { } target && Store is SqliteTaskStore sqliteStore &&
            !await sqliteStore.IsPersonalCloudTaskRecoveryCopyAsync(target.InstanceId, id, cancellationToken).ConfigureAwait(false))
        {
            // A link that the cloud still has to drop goes first, or it could never restore the task.
            await sqliteStore.PrepareSourceUnlinksAsync(target.InstanceId, target.DeviceId, artifactVersion: null, cancellationToken).ConfigureAwait(false);
            var entityVersions = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var task in plan.Tasks)
            {
                entityVersions[task.Id] = await ResolvePersonalCloudEntityVersionAsync(
                    sqliteStore, target, task.Id, cancellationToken).ConfigureAwait(false);
            }
            try
            {
                await sqliteStore.DeleteTaskSubtreeWithPersonalCloudIntentAsync(
                    id, plan.Tasks, entityVersions, DateTimeOffset.UtcNow, target.InstanceId, target.DeviceId, cancellationToken, permanently).ConfigureAwait(false);
            }
            catch (PersonalCloudK0ContractException exception) when (exception.Code == "version_conflict")
            {
                throw new TaskConflictException(id);
            }
        }
        else if (Store is SqliteTaskStore local
            ? !await local.ChangeTaskSubtreeDeletionAsync(id, plan.Tasks, permanently, cancellationToken).ConfigureAwait(false)
            : !await Store.TryDeleteTaskSubtreeAsync(id, plan.Tasks, cancellationToken).ConfigureAwait(false))
        {
            throw new TaskConflictException(id);
        }
        return plan.Preview;
    }

    public async Task<(int Count, string? DestinationNotice)> RestoreRecentlyDeletedTaskAsync(string id, CancellationToken cancellationToken = default)
    {
        var count = await ChangeRecentlyDeletedAsync(id, permanently: false, cancellationToken).ConfigureAwait(false);
        var restored = await Store.GetTaskAsync(id, cancellationToken).ConfigureAwait(false);
        var destination = restored?.ProjectId is { } projectId
            ? await Store.GetProjectAsync(projectId, cancellationToken).ConfigureAwait(false)
            : null;
        return (count, destination?.EffectiveStatus == ProjectLifecycleStates.Archived
            ? $"Restored to {destination.Name} (archived)"
            : null);
    }

    public async Task<int> ChangeRecentlyDeletedAsync(string? id, bool permanently, CancellationToken cancellationToken = default,
        IReadOnlyList<string>? visibleIds = null, ICollection<string>? keptIds = null)
    {
        using var connectionLease = AcquirePersonalCloudAuthoringLease();
        if (Store is not SqliteTaskStore sqlite) throw new NotSupportedException("Recently deleted requires the Tasks database.");
        var target = PersonalCloudTarget();
        var count = await sqlite.ChangeRecentlyDeletedAsync(id, permanently, target?.InstanceId, target?.DeviceId, cancellationToken, visibleIds, keptIds).ConfigureAwait(false);
        if (id is not null && count == 0)
            throw new KeyNotFoundException($"Task '{id}' is not in Recently deleted.");
        return count;
    }

    private async Task<TaskSubtreeDeletionPlan> PrepareTaskSubtreeDeletionAsync(string id, long? expectedRevision, CancellationToken cancellationToken)
    {
        var root = await RequireTaskAsync(id, cancellationToken).ConfigureAwait(false);
        if (expectedRevision is not null && expectedRevision.Value != root.Revision)
            throw new TaskConflictException(id);

        var tasks = await Store.GetTasksAsync(new TaskQuery
        {
            Kind = TaskListKind.All,
            IncludeSubtasks = true,
        }, cancellationToken).ConfigureAwait(false);
        var children = tasks
            .Where(candidate => !string.IsNullOrWhiteSpace(candidate.ParentId))
            .GroupBy(candidate => candidate.ParentId!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group
                .OrderByDescending(candidate => candidate.CreatedAt)
                .ThenByDescending(candidate => candidate.Id, StringComparer.Ordinal)
                .ToArray(), StringComparer.Ordinal);
        var subtree = new List<TaskItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<(TaskItem Task, bool Visited)>();
        pending.Push((root, false));
        while (pending.TryPop(out var item))
        {
            if (item.Visited)
            {
                subtree.Add(item.Task);
                continue;
            }
            if (!seen.Add(item.Task.Id))
                continue;
            pending.Push((item.Task, true));
            if (!children.TryGetValue(item.Task.Id, out var childTasks))
                continue;
            foreach (var child in childTasks)
                pending.Push((child, false));
        }

        foreach (var task in subtree)
            await ValidateTaskDeletionAllowedAsync(task, cancellationToken).ConfigureAwait(false);

        return new TaskSubtreeDeletionPlan(root, subtree,
            new TaskDeletionPreview(root.Id, root.Title, root.Revision, subtree.Count - 1));
    }

    private async Task ValidateTaskDeletionAllowedAsync(TaskItem task, CancellationToken cancellationToken)
    {
        if (IsRemovableFromConnectedApp(task)) return;
        if (PersonalCloudTarget() is { } cloud && Store is SqliteTaskStore sqliteStore &&
            !await sqliteStore.IsPersonalCloudTaskRecoveryCopyAsync(cloud.InstanceId, task.Id, cancellationToken).ConfigureAwait(false))
        {
            if (task.IntegrationId != IntegrationIds.Local || task.ProviderConnectionId is not null ||
                task.SourceIntegrationId is not null || task.SourceExternalId is not null)
            {
                var provider = !string.IsNullOrWhiteSpace(task.SourceIntegrationId)
                    ? task.SourceIntegrationId
                    : task.IntegrationId != IntegrationIds.Local ? task.IntegrationId
                    : task.ProviderConnectionId ?? "external provider";
                throw new ProviderLinkedTaskDeleteException(task.Id, provider);
            }
            return;
        }

        var adoptedSource = (await Store.GetProviderSourceItemsAsync(includeAdopted: true, cancellationToken: cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(source => source.AdoptedTaskId == task.Id && source.AdoptionState == ProviderSourceAdoptionStates.Adopted);
        if (adoptedSource is not null)
            throw new ProviderLinkedTaskDeleteException(task.Id, adoptedSource.IntegrationId);
    }

    private sealed record TaskSubtreeDeletionPlan(TaskItem Task, IReadOnlyList<TaskItem> Tasks, TaskDeletionPreview Preview);

    private async Task<TaskItem> RequireTaskAsync(string id, CancellationToken cancellationToken) =>
        await Store.GetTaskAsync(id, cancellationToken).ConfigureAwait(false)
        ?? throw new KeyNotFoundException($"Task '{id}' was not found.");

    private static bool HasCloudFieldEdits(UpdateTaskRequest request) =>
        request.Title.IsSpecified || request.Status.IsSpecified || request.Priority.IsSpecified ||
        request.PlannedOn.IsSpecified || request.Notes.IsSpecified || request.DeadlineOn.IsSpecified ||
        request.Completed.IsSpecified || request.Space.IsSpecified || request.Project.IsSpecified || request.Labels.IsSpecified ||
        request.ScheduledStart.IsSpecified || request.ScheduledEnd.IsSpecified || request.DurationMinutes.IsSpecified ||
        request.ParentId.IsSpecified || request.RecurrenceRule.IsSpecified;

    private static (DateTimeOffset? Start, DateTimeOffset? End, int? DurationMinutes) ResolveSchedule(UpdateTaskRequest request, TaskItem original)
    {
        var start = request.ScheduledStart.IsSpecified ? TruncateToMilliseconds(request.ScheduledStart.Value) : original.ScheduledStart;
        var end = request.ScheduledEnd.IsSpecified ? TruncateToMilliseconds(request.ScheduledEnd.Value) : original.ScheduledEnd;
        var duration = request.DurationMinutes.IsSpecified ? request.DurationMinutes.Value : original.DurationMinutes;
        if (request.ScheduledEnd.IsSpecified && !request.DurationMinutes.IsSpecified)
            duration = start is not null && end is not null
                ? (int)Math.Clamp(Math.Round((end.Value - start.Value).TotalMinutes), 1, int.MaxValue)
                : null;
        if (duration is <= 0)
            throw new ArgumentOutOfRangeException(nameof(request), "Duration must be greater than zero.");
        if (request.DurationMinutes.IsSpecified && duration is not null)
        {
            if (start is null)
                throw new ArgumentException("A duration requires a scheduled start.", nameof(request));
            end = start.Value.AddMinutes(duration.Value);
        }
        else if (request.ScheduledStart.IsSpecified && !request.ScheduledEnd.IsSpecified && start is not null)
        {
            if (duration is null && original.ScheduledStart is { } originalStart &&
                original.ScheduledEnd is { } originalEnd && originalEnd > originalStart)
                duration = (int)Math.Clamp(Math.Round((originalEnd - originalStart).TotalMinutes), 1, int.MaxValue);
            if (duration is > 0)
                end = start.Value.AddMinutes(duration.Value);
        }
        if (!request.ScheduledStart.IsSpecified && !request.ScheduledEnd.IsSpecified && !request.DurationMinutes.IsSpecified)
            return (start, end, duration);
        if (end is not null && start is null)
            throw new ArgumentException("A scheduled end requires a scheduled start.", nameof(request));
        if (start is not null && end is not null && end <= start)
            throw new ArgumentException("The scheduled end must be after the scheduled start.", nameof(request));
        if (!ReminderValues.IsInRange(start) || !ReminderValues.IsInRange(end))
            throw new ArgumentOutOfRangeException(nameof(request), "The scheduled time is out of range.");
        return (start, end, duration);
    }

    private static DateTimeOffset? TruncateToMilliseconds(DateTimeOffset? value) =>
        value is { } moment ? DateTimeOffset.FromUnixTimeMilliseconds(moment.ToUnixTimeMilliseconds()) : null;

    private static Dictionary<string, object?> ScheduleCloudFields(TaskItem original, DateTimeOffset? start, DateTimeOffset? end, int? durationMinutes)
    {
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (original.ScheduledStart != start) fields["scheduledStart"] = CloudMoment(start);
        if (original.ScheduledEnd != end) fields["scheduledEnd"] = CloudMoment(end);
        if (original.DurationMinutes != durationMinutes) fields["durationMinutes"] = durationMinutes;
        return fields;
    }

    private static string? CloudMoment(DateTimeOffset? value) => value?.ToUniversalTime().ToString(
        "yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Keeps a task that the connected app no longer has, as an ordinary Openza task. A repeat set
    /// in Todoist carries over as an Openza repeat when it can be read.
    /// </summary>
    public async Task<TaskItem?> KeepMissingProviderTaskAsync(string taskId, CancellationToken cancellationToken = default) =>
        (await KeepMissingProviderTaskWithRepeatAsync(taskId, cancellationToken).ConfigureAwait(false))?.Task;

    /// <summary>
    /// Like <see cref="KeepMissingProviderTaskAsync"/>, and also says what happened to a repeat
    /// the task had in the connected app.
    /// </summary>
    public async Task<KeptMissingTask?> KeepMissingProviderTaskWithRepeatAsync(string taskId, CancellationToken cancellationToken = default)
    {
        if (Store is not SqliteTaskStore) return null;
        using var lease = AcquirePersonalCloudAuthoringLease();
        var before = await Store.GetTaskAsync(taskId, cancellationToken).ConfigureAwait(false);
        var sourceRepeat = before is null || !string.IsNullOrWhiteSpace(before.RecurrenceRule) ? null : before.SourceRecurrenceRule;
        if (await KeepMissingProviderTaskCoreAsync(taskId, cancellationToken).ConfigureAwait(false) is not { } kept) return null;
        if (string.IsNullOrWhiteSpace(sourceRepeat)) return new(kept, null, null);

        var anchor = kept.PlannedOn ?? LocalDay(kept.PlannedAt) ?? kept.DeadlineOn ?? LocalDay(kept.DeadlineAt);
        if (before!.SourceIntegrationId != IntegrationIds.Todoist ||
            !TodoistRepeatTranslator.TryTranslate(sourceRepeat, anchor, out var rule))
            return new(kept, null, sourceRepeat);
        try
        {
            var repeating = await UpdateTaskAsync(new UpdateTaskRequest
            {
                TaskId = kept.Id,
                ExpectedRevision = kept.Revision,
                RecurrenceRule = OptionalValue<string?>.Set(rule.ToString()),
            }, cancellationToken).ConfigureAwait(false);
            return new(repeating, rule, null);
        }
        catch (Exception error) when (error is OperationRestrictedException or TaskConflictException or ArgumentException)
        {
            return new(await RequireTaskAsync(kept.Id, cancellationToken).ConfigureAwait(false), null, sourceRepeat);
        }
    }

    private async Task<TaskItem?> KeepMissingProviderTaskCoreAsync(string taskId, CancellationToken cancellationToken)
    {
        if (Store is not SqliteTaskStore sqlite) return null;
        using var lease = AcquirePersonalCloudAuthoringLease();
        if (!await sqlite.KeepMissingProviderTaskAsync(taskId, cancellationToken).ConfigureAwait(false)) return null;
        // Queued now, ahead of later changes: the cloud refuses to delete a task that still belongs to a connected app.
        if (PersonalCloudTarget() is { } cloud)
            await sqlite.PrepareSourceUnlinksAsync(cloud.InstanceId, cloud.DeviceId, artifactVersion: null, cancellationToken).ConfigureAwait(false);
        return await RequireTaskAsync(taskId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes a task that the connected app no longer has. If it can't be deleted, it stays linked and in review.</summary>
    public async Task<bool> DeleteMissingProviderTaskAsync(string taskId, CancellationToken cancellationToken = default)
    {
        if (Store is not SqliteTaskStore sqlite) return false;
        using var lease = AcquirePersonalCloudAuthoringLease();
        return await sqlite.ExecuteInTransactionAsync(async () =>
        {
            if (await KeepMissingProviderTaskCoreAsync(taskId, cancellationToken).ConfigureAwait(false) is not { } task) return false;
            await DeleteTaskFromSnapshotAsync(task, cancellationToken).ConfigureAwait(false);
            return true;
        }, cancellationToken, immediate: true).ConfigureAwait(false);
    }

    // While a computer that had tasks waits for the user's choice, edits are saved only here, as without
    // Personal Cloud. The choice decides what happens to them.
    private PersonalCloudConnectionProfile? PersonalCloudTarget() =>
        personalCloudConnection?.Invoke() is { } target &&
        !(Store is SqliteTaskStore sqlite && sqlite.IsPersonalCloudUploadHeldForPairing(target.InstanceId, target.DeviceId)) ? target : null;

    /// <summary>
    /// After "Combine both": applies again, as ordinary edits, what the user changed here before the choice on
    /// tasks that are in both places. Only fields changed since pairing are sent, so the cloud's other changes
    /// stay. A task the cloud deleted is left out. Returns how many tasks were edited.
    /// </summary>
    public async Task<int> ApplyEditsMadeBeforePairingChoiceAsync(IReadOnlyList<PersonalCloudPairingEdit> edits, CancellationToken cancellationToken = default)
    {
        var applied = 0;
        foreach (var edit in edits)
        {
            if (await Store.GetTaskAsync(edit.TaskId, cancellationToken).ConfigureAwait(false) is not { } cloud) continue;
            var (before, after) = (edit.AtPairing, edit.BeforeChoice);
            OptionalValue<T> Changed<T>(T was, T now) => EqualityComparer<T>.Default.Equals(was, now) ? default : OptionalValue<T>.Set(now);
            var labelsBefore = before.Labels.Select(label => label.Name).Order(StringComparer.Ordinal).ToArray();
            var labelsAfter = after.Labels.Select(label => label.Name).Order(StringComparer.Ordinal).ToArray();
            var request = new UpdateTaskRequest
            {
                TaskId = edit.TaskId,
                ExpectedRevision = cloud.Revision,
                Title = Changed<string?>(before.Title, after.Title),
                Notes = Changed(before.Notes, after.Notes),
                Project = Changed(before.ProjectId, after.ProjectId),
                Status = Changed(before.WorkflowStatus, after.WorkflowStatus),
                Completed = Changed(before.IsCompleted, after.IsCompleted),
                Priority = Changed(before.Priority, after.Priority),
                PlannedOn = Changed(before.PlannedOn, after.PlannedOn),
                DeadlineOn = Changed(before.DeadlineOn, after.DeadlineOn),
                RecurrenceRule = Changed(before.RecurrenceRule, after.RecurrenceRule),
                Labels = labelsBefore.SequenceEqual(labelsAfter, StringComparer.Ordinal) ? default : OptionalValue<IReadOnlyList<string>>.Set(labelsAfter),
            };
            if (!request.Title.IsSpecified && !request.Notes.IsSpecified && !request.Project.IsSpecified && !request.Status.IsSpecified &&
                !request.Completed.IsSpecified && !request.Priority.IsSpecified && !request.PlannedOn.IsSpecified && !request.DeadlineOn.IsSpecified &&
                !request.RecurrenceRule.IsSpecified && !request.Labels.IsSpecified) continue;
            await UpdateTaskAsync(request, cancellationToken).ConfigureAwait(false);
            applied++;
        }
        return applied;
    }

    private PersonalCloudConnectionLease? AcquirePersonalCloudAuthoringLease() => Store is SqliteTaskStore sqlite
        ? PersonalCloudConnectionLease.AcquireAuthoring(sqlite.DatabasePath) : null;

    private static async Task<long> ResolvePersonalCloudEntityVersionAsync(
        SqliteTaskStore store,
        PersonalCloudConnectionProfile target,
        string taskId,
        CancellationToken cancellationToken)
    {
        var version = await store.GetPersonalCloudEntityVersionAsync(
            target.InstanceId, taskId, cancellationToken).ConfigureAwait(false);
        if (version is not null)
            return version.Value;

        await store.EnqueueExistingTaskForPersonalCloudAsync(
            taskId, target.InstanceId, target.DeviceId, cancellationToken).ConfigureAwait(false);
        return await store.GetPersonalCloudEntityVersionAsync(
            target.InstanceId, taskId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The staged task has no Personal Cloud entity version.");
    }

    private async Task<IReadOnlyDictionary<string, long>> ResolvePersonalCloudTreeVersionsAsync(
        SqliteTaskStore store,
        PersonalCloudConnectionProfile target,
        TaskItem root,
        long rootVersion,
        CancellationToken cancellationToken)
    {
        if (await store.SupportsPersonalCloudWorkspaceAsync(target.InstanceId, cancellationToken).ConfigureAwait(false))
            return new Dictionary<string, long>(StringComparer.Ordinal) { [root.Id] = rootVersion };
        var tasks = await Store.GetTasksAsync(new TaskQuery
        {
            SpaceId = root.SpaceId,
            Kind = TaskListKind.All,
            IncludeSubtasks = true,
        }, cancellationToken).ConfigureAwait(false);
        var children = tasks
            .Where(task => !string.IsNullOrWhiteSpace(task.ParentId))
            .GroupBy(task => task.ParentId!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var ordered = new List<TaskItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<TaskItem>();
        pending.Enqueue(root);
        while (pending.Count > 0)
        {
            var task = pending.Dequeue();
            if (!seen.Add(task.Id))
                throw new InvalidOperationException("The task hierarchy contains a cycle.");
            ordered.Add(task);
            if (children.TryGetValue(task.Id, out var childTasks))
            {
                foreach (var child in childTasks.OrderBy(item => item.CreatedAt).ThenBy(item => item.Id, StringComparer.Ordinal))
                    pending.Enqueue(child);
            }
        }

        var versions = new Dictionary<string, long>(StringComparer.Ordinal)
        {
            [root.Id] = rootVersion,
        };
        foreach (var task in ordered.Skip(1))
        {
            versions[task.Id] = await ResolvePersonalCloudEntityVersionAsync(
                store, target, task.Id, cancellationToken).ConfigureAwait(false);
        }
        return versions;
    }

    private async Task<SpaceItem> ResolveSpaceAsync(string? value, CancellationToken cancellationToken)
    {
        var spaces = await Store.GetSpacesAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(value))
        {
            return spaces.FirstOrDefault(space => space.Id == SpaceIds.Default)
                ?? spaces.FirstOrDefault()
                ?? throw new ReferenceResolutionException("No active space is available.");
        }
        return Resolve(value, spaces, item => item.Id, item => item.Name, "space");
    }

    private async Task<ProjectItem?> ResolveProjectAsync(string? value, string spaceId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        var projects = await Store.GetProjectsAsync(spaceId, cancellationToken: cancellationToken).ConfigureAwait(false);
        return Resolve(value, projects, item => item.Id, item => item.Name, "project");
    }

    private async Task<IReadOnlyList<LabelItem>> ResolveLabelsAsync(IReadOnlyList<string> values, string spaceId, CancellationToken cancellationToken)
    {
        var existing = (await Store.GetLabelsAsync(cancellationToken).ConfigureAwait(false)).Where(label => label.IsVisibleIn(spaceId)).ToArray();
        var labels = new List<LabelItem>();
        foreach (var value in values.Select(value => value.Trim()).Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var exactId = existing.FirstOrDefault(label => string.Equals(label.Id, value, StringComparison.Ordinal));
            if (exactId is not null)
            {
                labels.Add(exactId);
                continue;
            }

            var nameMatches = existing
                .Where(label => string.Equals(label.Name, value, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (nameMatches.Count > 1)
            {
                throw new ReferenceResolutionException($"More than one label matches '{value}'. Use its exact id.");
            }

            // A value that is neither an existing id nor name intentionally creates a local label.
            labels.Add(nameMatches.Count == 1
                ? nameMatches[0]
                : new LabelItem { Id = $"label_{Guid.NewGuid():N}", Name = value, IntegrationId = IntegrationIds.Local, SpaceId = spaceId });
        }
        return labels;
    }

    private static T Resolve<T>(string value, IReadOnlyList<T> items, Func<T, string> id, Func<T, string> name, string kind)
    {
        var exact = items.FirstOrDefault(item => string.Equals(id(item), value, StringComparison.Ordinal));
        if (exact is not null)
        {
            return exact;
        }
        var matches = items.Where(item => string.Equals(name(item), value, StringComparison.CurrentCultureIgnoreCase)).ToList();
        return matches.Count switch
        {
            1 => matches[0],
            0 => throw new ReferenceResolutionException($"No {kind} matches '{value}'."),
            _ => throw new ReferenceResolutionException($"More than one {kind} matches '{value}'. Use its exact id."),
        };
    }

    private static int ValidatePriority(int value) => value is >= 1 and <= 4
        ? value
        : throw new ArgumentOutOfRangeException(nameof(value), "Priority must be between 1 and 4.");
    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
