using System.Security.Cryptography;
using System.Text;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Application.Tasks;

/// <summary>
/// Openza's own repeating tasks. Finishing a round files it in Completed and creates the next
/// round in the same transaction. Reopening that round takes back the next round while it is
/// still exactly as it was made. Provider-owned repeats (Todoist, Microsoft To Do) are untouched.
/// </summary>
public sealed partial class TaskApplicationService
{
    private const int NextRoundIdAttempts = 8;

    /// <summary>Whether this task carries an Openza repeat that Openza runs.</summary>
    public static bool HasOpenzaRepeat(TaskItem task) =>
        task.IntegrationId == IntegrationIds.Local && !TaskFieldCapabilities.IsProviderLinked(task) &&
        RepeatRule.TryParse(task.RecurrenceRule, out _);

    /// <summary>
    /// For leaving Microsoft To Do: each open task whose repeat Openza can run is unlinked from To Do
    /// and repeats in Openza from then on. The others stay as they are. Returns how many were taken over.
    /// </summary>
    public async Task<int> TakeOverMicrosoftToDoRepeatsAsync(CancellationToken cancellationToken = default)
    {
        if (Store is not SqliteTaskStore sqlite) return 0;
        using var lease = AcquirePersonalCloudAuthoringLease();
        var items = await sqlite.GetProviderSourceItemsAsync(IntegrationIds.MicrosoftToDo, includeAdopted: true, cancellationToken: cancellationToken).ConfigureAwait(false);
        var taken = 0;
        foreach (var item in items)
        {
            if (item.AdoptionState != ProviderSourceAdoptionStates.Adopted || item.AdoptedTaskId is not { } taskId ||
                !RepeatRule.TryParse(item.RecurrenceRule, out var rule)) continue;
            if (await Store.GetTaskAsync(taskId, cancellationToken).ConfigureAwait(false) is not { IsOpen: true } task ||
                task.SourceIntegrationId != IntegrationIds.MicrosoftToDo) continue;
            try
            {
                // Both or neither: a task must not lose its link without getting its repeat.
                await sqlite.ExecuteInTransactionAsync(async () =>
                {
                    await sqlite.UnlinkTakenOverTaskAsync(item.Id, taskId, PersonalCloudTarget()?.InstanceId, cancellationToken).ConfigureAwait(false);
                    if (PersonalCloudTarget() is { } cloud)
                        await sqlite.PrepareSourceUnlinksAsync(cloud.InstanceId, cloud.DeviceId, artifactVersion: null, cancellationToken).ConfigureAwait(false);
                    var unlinked = await RequireTaskAsync(taskId, cancellationToken).ConfigureAwait(false);
                    return await UpdateTaskAsync(new UpdateTaskRequest
                    {
                        TaskId = taskId,
                        ExpectedRevision = unlinked.Revision,
                        RecurrenceRule = OptionalValue<string?>.Set(rule.ToString()),
                    }, cancellationToken).ConfigureAwait(false);
                }, cancellationToken, immediate: true).ConfigureAwait(false);
                taken++;
            }
            catch (Exception error) when (error is OperationRestrictedException or TaskConflictException or ArgumentException)
            {
                // It stays linked, as before. For example, an older Personal Cloud cannot keep a repeat.
            }
        }
        return taken;
    }

    /// <summary>
    /// The ID of the round after <paramref name="roundId"/>. It is worked out from the round, so a
    /// round finished twice, or on two computers, points at the same next round.
    /// </summary>
    public static string NextRoundId(string roundId, int attempt = 0)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"openza-repeat-next/{roundId}/{attempt}"));
        return "task_" + Convert.ToHexStringLower(hash)[..32];
    }

    /// <summary>
    /// The date the next round would get if this open repeating task were finished today: its
    /// Date, or its Deadline when it has only a Deadline. Null when it does not repeat in Openza
    /// or the repeat ends with this round.
    /// </summary>
    public static DateOnly? PreviewNextRoundDate(TaskItem task)
    {
        if (!task.IsOpen || !HasOpenzaRepeat(task)) return null;
        var dates = NextRoundDates(task, RepeatRule.Parse(task.RecurrenceRule!), LocalToday());
        return dates?.PlannedOn ?? dates?.DeadlineOn;
    }

    /// <summary>
    /// Moves an open repeating task on to its next date without finishing it. The last counted
    /// round cannot be skipped: delete it or stop repeating instead.
    /// </summary>
    public async Task<TaskItem> SkipRoundAsync(string id, long? expectedRevision = null, CancellationToken cancellationToken = default)
    {
        using var connectionLease = AcquirePersonalCloudAuthoringLease();
        var task = await RequireTaskAsync(id, cancellationToken).ConfigureAwait(false);
        if (!HasOpenzaRepeat(task) || !task.IsOpen)
            throw new OperationRestrictedException("Only an open repeating task can be skipped.");
        var rule = RepeatRule.Parse(task.RecurrenceRule!);
        // An "after finishing" repeat counts from today, but a skip never moves a task earlier.
        var current = task.PlannedOn ?? LocalDay(task.PlannedAt) ?? task.DeadlineOn ?? LocalDay(task.DeadlineAt);
        var countFrom = rule.Mode == RepeatMode.AfterCompletion && current > LocalToday() ? current.Value : LocalToday();
        var next = NextRoundDates(task, rule, countFrom)
            ?? throw new OperationRestrictedException("This is the last time this task repeats. Delete it or stop repeating instead.");
        return await UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = task.Id,
            ExpectedRevision = expectedRevision ?? task.Revision,
            PlannedOn = next.PlannedOn == task.PlannedOn && task.PlannedAt is null ? default : OptionalValue<DateOnly?>.Set(next.PlannedOn),
            DeadlineOn = next.DeadlineOn == task.DeadlineOn && task.DeadlineAt is null ? default : OptionalValue<DateOnly?>.Set(next.DeadlineOn),
            ReminderAt = MoveReminder(task.ReminderAt, AnchorDay(task), next.PlannedOn ?? next.DeadlineOn) is { } moved && moved != task.ReminderAt
                ? OptionalValue<DateTimeOffset?>.Set(moved) : default,
            RecurrenceRule = rule.Count is null ? default : OptionalValue<string?>.Set(rule.ForNextRound().ToString()),
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Ends the repeat. The task itself stays as it is.</summary>
    public Task<TaskItem> StopRepeatingAsync(string id, long? expectedRevision = null, CancellationToken cancellationToken = default) =>
        UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = id,
            ExpectedRevision = expectedRevision,
            RecurrenceRule = OptionalValue<string?>.Set(null),
        }, cancellationToken);

    private static DateOnly? AnchorDay(TaskItem task) =>
        task.PlannedOn ?? LocalDay(task.PlannedAt) ?? task.DeadlineOn ?? LocalDay(task.DeadlineAt);

    /// <summary>
    /// A repeating task's reminder on its new day: the same time of day, and as many days before or
    /// after the date as before.
    /// </summary>
    internal static DateTimeOffset? MoveReminder(DateTimeOffset? reminderAt, DateOnly? from, DateOnly? to, TimeZoneInfo? zone = null)
    {
        if (reminderAt is not { } at || from is not { } old || to is not { } day) return null;
        zone ??= TimeZoneInfo.Local;
        var local = DateTime.SpecifyKind(TimeZoneInfo.ConvertTime(at, zone).DateTime.AddDays(day.DayNumber - old.DayNumber), DateTimeKind.Unspecified);
        // A time the clocks skip that night moves on by the hour that is missing.
        if (zone.IsInvalidTime(local)) local = local.AddHours(1);
        return ReminderValues.Validate(new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, zone), TimeSpan.Zero));
    }

    /// <summary>
    /// Checks a repeat being set or changed, and gives a task without a date the first matching day.
    /// </summary>
    private async Task<UpdateTaskRequest> PrepareRepeatEditAsync(UpdateTaskRequest request, TaskItem original, CancellationToken cancellationToken)
    {
        if (!request.RecurrenceRule.IsSpecified) return request;
        var text = request.RecurrenceRule.Value;
        if (string.IsNullOrWhiteSpace(text))
        {
            if (original.RecurrenceRule is not null &&
                (original.IntegrationId != IntegrationIds.Local || TaskFieldCapabilities.IsProviderLinked(original)))
                throw new OperationRestrictedException("This repeat belongs to the app the task came from; change it there.");
            return request with { RecurrenceRule = OptionalValue<string?>.Set(null) };
        }
        if (original.IntegrationId != IntegrationIds.Local || TaskFieldCapabilities.IsProviderLinked(original))
            throw new OperationRestrictedException("Repeats for tasks from another app are set in that app.");
        if (!RepeatRule.TryParse(text, out var rule))
            throw new ArgumentException("That repeat is not valid.", nameof(request));
        if (PersonalCloudTarget() is { } target && Store is SqliteTaskStore sqlite &&
            !await sqlite.SupportsPersonalCloudWorkspaceAsync(target.InstanceId, cancellationToken).ConfigureAwait(false))
            throw new OperationRestrictedException("Update Personal Cloud before setting a repeat.");
        request = request with { RecurrenceRule = OptionalValue<string?>.Set(rule.ToString()) };
        var plannedOn = request.PlannedOn.IsSpecified ? request.PlannedOn.Value : original.PlannedOn ?? LocalDay(original.PlannedAt);
        var deadlineOn = request.DeadlineOn.IsSpecified ? request.DeadlineOn.Value : original.DeadlineOn ?? LocalDay(original.DeadlineAt);
        if (plannedOn is null && deadlineOn is null)
            request = request with { PlannedOn = OptionalValue<DateOnly?>.Set(rule.FirstOnOrAfter(LocalToday())) };
        return request;
    }

    /// <summary>
    /// Runs a write to one task and, when it finishes or reopens an Openza repeating round, creates
    /// or takes back the next round in the same transaction.
    /// </summary>
    private async Task<TaskItem> WithRepeatRoundsAsync(TaskItem before, Func<Task<TaskItem>> write, CancellationToken cancellationToken)
    {
        if (!HasOpenzaRepeat(before) || Store is not SqliteTaskStore sqlite)
            return await write().ConfigureAwait(false);
        return await sqlite.ExecuteInTransactionAsync(async () =>
        {
            var after = await write().ConfigureAwait(false);
            if (before.IsOpen && after.IsCompleted)
                await CreateNextRoundAsync(sqlite, after, cancellationToken).ConfigureAwait(false);
            else if (before.IsCompleted && after.IsOpen)
                await TakeBackNextRoundAsync(sqlite, before, cancellationToken).ConfigureAwait(false);
            return after;
        }, cancellationToken, immediate: true).ConfigureAwait(false);
    }

    private async Task CreateNextRoundAsync(SqliteTaskStore sqlite, TaskItem round, CancellationToken cancellationToken)
    {
        if (!HasOpenzaRepeat(round)) return;
        var expected = ExpectedNextRound(round);
        if (expected is null) return;
        var cloud = PersonalCloudTarget();
        for (var attempt = 0; attempt < NextRoundIdAttempts; attempt++)
        {
            var id = NextRoundId(round.Id, attempt);
            switch (await sqlite.GetTaskIdUseAsync(id, cloud?.InstanceId, cancellationToken).ConfigureAwait(false))
            {
                case TaskIdUse.Active:
                    // Already made, for example by finishing this round before.
                    return;
                case TaskIdUse.Free:
                    var now = DateTimeOffset.UtcNow;
                    var next = expected with { Id = id, CreatedAt = now, UpdatedAt = now };
                    if (cloud is not null && !await sqlite.SupportsPersonalCloudWorkspaceAsync(cloud.InstanceId, cancellationToken).ConfigureAwait(false))
                        return;
                    await CreateRoundTaskAsync(sqlite, next, cancellationToken).ConfigureAwait(false);
                    await CopySubtasksAsync(sqlite, round.Id, next, cancellationToken).ConfigureAwait(false);
                    return;
                default:
                    // In Recently deleted or used before: leave it and use the next ID.
                    continue;
            }
        }
        // Every derived ID is taken, for example after finishing and undoing many times with
        // Personal Cloud. Still make the next round; it just can't be taken back automatically.
        if (cloud is not null && !await sqlite.SupportsPersonalCloudWorkspaceAsync(cloud.InstanceId, cancellationToken).ConfigureAwait(false))
            return;
        var fallbackNow = DateTimeOffset.UtcNow;
        var fallback = expected with { Id = "task_" + Guid.NewGuid().ToString("N"), CreatedAt = fallbackNow, UpdatedAt = fallbackNow };
        await CreateRoundTaskAsync(sqlite, fallback, cancellationToken).ConfigureAwait(false);
        await CopySubtasksAsync(sqlite, round.Id, fallback, cancellationToken).ConfigureAwait(false);
    }

    private async Task TakeBackNextRoundAsync(SqliteTaskStore sqlite, TaskItem round, CancellationToken cancellationToken)
    {
        var expected = ExpectedNextRound(round);
        if (expected is null) return;
        var cloud = PersonalCloudTarget();
        for (var attempt = 0; attempt < NextRoundIdAttempts; attempt++)
        {
            var id = NextRoundId(round.Id, attempt);
            var use = await sqlite.GetTaskIdUseAsync(id, cloud?.InstanceId, cancellationToken).ConfigureAwait(false);
            if (use == TaskIdUse.Free) return;
            if (use != TaskIdUse.Active) continue;
            var next = await RequireTaskAsync(id, cancellationToken).ConfigureAwait(false);
            // Only a next round that is still exactly as it was made, subtasks included, goes; any change keeps it.
            // Personal Cloud can only purge a task once it has synced, so there it goes to Recently deleted.
            if (IsUnchangedNextRound(next, expected) && await HasUnchangedSubtaskCopiesAsync(round.Id, next, cancellationToken).ConfigureAwait(false))
                await DeleteTaskSubtreeWithSummaryAsync(id, next.Revision, cancellationToken, permanently: cloud is null).ConfigureAwait(false);
            return;
        }
    }

    private async Task CreateRoundTaskAsync(SqliteTaskStore sqlite, TaskItem task, CancellationToken cancellationToken)
    {
        if (PersonalCloudTarget() is { } cloud)
            await sqlite.CreateRichTaskWithPersonalCloudIntentAsync(task, cloud.InstanceId, cloud.DeviceId, cancellationToken: cancellationToken).ConfigureAwait(false);
        else
            await Store.UpsertTaskAsync(task, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Copies the finished round's subtasks, at every level, onto the next round. Every copy starts
    /// unticked. Each copy's ID is worked out from its source subtask, like the next round's.
    /// </summary>
    private async Task CopySubtasksAsync(SqliteTaskStore sqlite, string roundId, TaskItem next, CancellationToken cancellationToken)
    {
        var cloud = PersonalCloudTarget();
        var newIds = new Dictionary<string, string>(StringComparer.Ordinal) { [roundId] = next.Id };
        foreach (var source in await ReadDescendantsAsync(roundId, cancellationToken).ConfigureAwait(false))
        {
            if (source.ParentId is null || !newIds.TryGetValue(source.ParentId, out var parentId)) continue;
            string? copyId = null;
            for (var attempt = 0; attempt < NextRoundIdAttempts && copyId is null; attempt++)
            {
                var id = NextRoundId(source.Id, attempt);
                var use = await sqlite.GetTaskIdUseAsync(id, cloud?.InstanceId, cancellationToken).ConfigureAwait(false);
                // Already made under this round, for example by another computer.
                if (use == TaskIdUse.Active && (await Store.GetTaskAsync(id, cancellationToken).ConfigureAwait(false))?.ParentId == parentId)
                    copyId = id;
                else if (use == TaskIdUse.Free)
                    copyId = await CreateSubtaskCopyAsync(sqlite, source, next, parentId, id, cancellationToken).ConfigureAwait(false);
            }
            newIds[source.Id] = copyId ?? await CreateSubtaskCopyAsync(sqlite, source, next, parentId,
                "task_" + Guid.NewGuid().ToString("N"), cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<string> CreateSubtaskCopyAsync(SqliteTaskStore sqlite, TaskItem source, TaskItem next, string parentId, string id,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        await CreateRoundTaskAsync(sqlite, SubtaskCopy(source, next, parentId) with { Id = id, CreatedAt = now, UpdatedAt = now },
            cancellationToken).ConfigureAwait(false);
        return id;
    }

    private async Task<bool> HasUnchangedSubtaskCopiesAsync(string roundId, TaskItem next, CancellationToken cancellationToken)
    {
        var sources = await ReadDescendantsAsync(roundId, cancellationToken).ConfigureAwait(false);
        var copies = await ReadDescendantsAsync(next.Id, cancellationToken).ConfigureAwait(false);
        if (sources.Count != copies.Count) return false;
        var sourceByCopyId = new Dictionary<string, TaskItem>(StringComparer.Ordinal);
        foreach (var source in sources)
            for (var attempt = 0; attempt < NextRoundIdAttempts; attempt++)
                sourceByCopyId.TryAdd(NextRoundId(source.Id, attempt), source);
        var newIds = new Dictionary<string, string>(StringComparer.Ordinal) { [roundId] = next.Id };
        foreach (var copy in copies)
            if (sourceByCopyId.TryGetValue(copy.Id, out var source)) newIds[source.Id] = copy.Id;
        foreach (var copy in copies)
        {
            if (!sourceByCopyId.TryGetValue(copy.Id, out var source) || source.ParentId is null ||
                !newIds.TryGetValue(source.ParentId, out var parentId))
                return false;
            var expected = SubtaskCopy(source, next, parentId);
            if (!copy.IsOpen || copy.Title != expected.Title || copy.Notes != expected.Notes || copy.ParentId != expected.ParentId ||
                copy.ProjectId != expected.ProjectId || copy.Priority != expected.Priority || copy.WorkflowStatus != expected.WorkflowStatus ||
                copy.PlannedOn is not null || copy.PlannedAt is not null || copy.DeadlineOn is not null || copy.DeadlineAt is not null ||
                copy.RecurrenceRule is not null || copy.ReminderAt is not null || copy.ScheduledStart is not null ||
                copy.DurationMinutes != expected.DurationMinutes ||
                !copy.Labels.Select(label => label.Id).ToHashSet(StringComparer.Ordinal).SetEquals(expected.Labels.Select(label => label.Id)))
                return false;
        }
        return true;
    }

    /// <summary>A subtask as the next round gets it: unticked, without dates or its own repeat.</summary>
    private static TaskItem SubtaskCopy(TaskItem source, TaskItem next, string parentId) => new()
    {
        SpaceId = next.SpaceId,
        IntegrationId = IntegrationIds.Local,
        Title = source.Title,
        Notes = source.Notes,
        ProjectId = next.ProjectId,
        ParentId = parentId,
        Priority = source.Priority,
        WorkflowStatus = source.WorkflowStatus,
        CompletionState = TaskCompletionState.Open,
        DurationMinutes = source.DurationMinutes,
        ChecklistOrder = source.ChecklistOrder,
        Labels = source.Labels,
    };

    /// <summary>All subtasks under a task, parents before their children.</summary>
    private async Task<List<TaskItem>> ReadDescendantsAsync(string rootId, CancellationToken cancellationToken)
    {
        var tasks = await Store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All, IncludeSubtasks = true }, cancellationToken).ConfigureAwait(false);
        var children = tasks.Where(task => task.ParentId is not null).ToLookup(task => task.ParentId!, StringComparer.Ordinal);
        var result = new List<TaskItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { rootId };
        var queue = new Queue<string>([rootId]);
        while (queue.TryDequeue(out var parent))
            foreach (var child in children[parent].Order(ChecklistOrdering.Comparer))
                if (seen.Add(child.Id)) { result.Add(child); queue.Enqueue(child.Id); }
        return result;
    }

    /// <summary>The next round as finishing <paramref name="round"/> makes it, without ID or times.</summary>
    private static TaskItem? ExpectedNextRound(TaskItem round)
    {
        if (!RepeatRule.TryParse(round.RecurrenceRule, out var rule)) return null;
        var finishedOn = LocalDay(round.CompletedAt) ?? LocalToday();
        var dates = NextRoundDates(round, rule, finishedOn);
        if (dates is null) return null;
        return new TaskItem
        {
            SpaceId = round.SpaceId,
            IntegrationId = IntegrationIds.Local,
            Title = round.Title,
            Notes = round.Notes,
            ProjectId = round.ProjectId,
            ParentId = round.ParentId,
            Priority = round.Priority,
            WorkflowStatus = round.WorkflowStatus,
            CompletionState = TaskCompletionState.Open,
            PlannedOn = dates.Value.PlannedOn,
            DeadlineOn = dates.Value.DeadlineOn,
            ReminderAt = MoveReminder(round.ReminderAt, AnchorDay(round), dates.Value.PlannedOn ?? dates.Value.DeadlineOn),
            DurationMinutes = round.DurationMinutes,
            RecurrenceRule = rule.ForNextRound().ToString(),
            Labels = round.Labels,
        };
    }

    private static bool IsUnchangedNextRound(TaskItem next, TaskItem expected) =>
        next.IsOpen && next.Title == expected.Title && next.Notes == expected.Notes && next.ProjectId == expected.ProjectId &&
        next.ParentId == expected.ParentId && next.SpaceId == expected.SpaceId && next.Priority == expected.Priority &&
        next.WorkflowStatus == expected.WorkflowStatus && next.PlannedOn == expected.PlannedOn && next.PlannedAt is null &&
        next.DeadlineOn == expected.DeadlineOn && next.DeadlineAt is null && next.DurationMinutes == expected.DurationMinutes &&
        next.RecurrenceRule == expected.RecurrenceRule && next.ReminderAt == expected.ReminderAt &&
        next.ScheduledStart is null && next.ScheduledEnd is null &&
        next.Labels.Select(label => label.Id).ToHashSet(StringComparer.Ordinal)
            .SetEquals(expected.Labels.Select(label => label.Id));

    /// <summary>
    /// The next round's Date and Deadline. The Date follows the repeat; a Deadline keeps its
    /// distance from the Date. A task with only a Deadline repeats the Deadline. Null when the
    /// repeat has ended.
    /// </summary>
    private static (DateOnly? PlannedOn, DateOnly? DeadlineOn)? NextRoundDates(TaskItem round, RepeatRule rule, DateOnly finishedOn)
    {
        var planned = round.PlannedOn ?? LocalDay(round.PlannedAt);
        var deadline = round.DeadlineOn ?? LocalDay(round.DeadlineAt);
        if (planned is null && deadline is not null)
            return rule.NextDate(deadline, finishedOn) is { } nextDeadline ? (null, nextDeadline) : null;
        if (rule.NextDate(planned, finishedOn) is not { } nextPlanned) return null;
        return (nextPlanned, deadline is { } due && planned is { } from ? nextPlanned.AddDays(due.DayNumber - from.DayNumber) : null);
    }

    private static DateOnly? LocalDay(DateTimeOffset? moment) =>
        moment is { } value ? DateOnly.FromDateTime(value.ToLocalTime().DateTime) : null;

    private static DateOnly LocalToday() => DateOnly.FromDateTime(DateTime.Now);
}
