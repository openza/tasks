using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Runtime.ExceptionServices;
using System.Text;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Core.Sync;

public sealed class TaskSyncEngine(ITaskStore store)
{
    // Existing failed-write rows interpret retry_count against this persisted threshold.
    public const int MaxProviderWriteAttempts = 5;

    public async Task<SyncSummary> SyncAsync(ISyncProvider provider, CancellationToken cancellationToken = default,
        Action<int, int>? snapshotProgress = null)
    {
        var dateUpdateOutcome = new ProviderWriteSyncOutcome(0, false);
        var titleUpdateOutcome = new ProviderWriteSyncOutcome(0, false);
        var completionOutcome = new ProviderWriteSyncOutcome(0, false);
        try
        {
            await store.ClearOrphanedProviderWriteDiagnosticsAsync(provider.IntegrationId, cancellationToken).ConfigureAwait(false);
            dateUpdateOutcome = await SyncPendingTaskDateUpdatesCoreAsync(provider, cancellationToken).ConfigureAwait(false);
            titleUpdateOutcome = await SyncPendingTaskTitleUpdatesCoreAsync(provider, cancellationToken).ConfigureAwait(false);
            completionOutcome = await SyncPendingCompletionsCoreAsync(
                provider, cancellationToken,
                MergeBlockedProviderTaskIds(dateUpdateOutcome.BlockedProviderTaskIds, titleUpdateOutcome.BlockedProviderTaskIds)).ConfigureAwait(false);
            var providerWriteFailed = dateUpdateOutcome.HasFailures || titleUpdateOutcome.HasFailures || completionOutcome.HasFailures;
            var providerReadStartedAt = DateTimeOffset.UtcNow;
            var snapshot = await provider.FetchSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var sqlite = store as SqliteTaskStore;
            // Null: the provider cannot look up single tasks, so a missing one is unlinked as before.
            var lookups = sqlite is not null && provider is ITaskLookupProvider lookupProvider
                ? await LookUpAbsentTasksAsync(sqlite, lookupProvider, snapshot, cancellationToken).ConfigureAwait(false)
                : null;
            if (sqlite is null)
                return await ApplySnapshotAsync().ConfigureAwait(false);

            ExceptionDispatchInfo? applyFailure = null;
            var summary = await sqlite.ExecuteInTransactionAsync(async () =>
            {
                try { return await ApplySnapshotAsync().ConfigureAwait(false); }
                catch (Exception exception) when (exception is not OperationCanceledException && !cancellationToken.IsCancellationRequested)
                {
                    applyFailure = ExceptionDispatchInfo.Capture(exception);
                    return null;
                }
            }, cancellationToken, immediate: true).ConfigureAwait(false);
            applyFailure?.Throw();
            return summary!;

            async Task<SyncSummary> ApplySnapshotAsync()
            {
                async Task SaveSourceAsync(ProviderSourceItem source)
                {
                    await store.UpsertProviderSourceItemAsync(source with { LastSeenAt = providerReadStartedAt }, cancellationToken).ConfigureAwait(false);
                }
                var providerConnectionId = provider.ProviderConnectionId;
                var existing = await store.GetProviderSourceItemsAsync(provider.IntegrationId, includeAdopted: true, includeIgnored: true, cancellationToken: cancellationToken).ConfigureAwait(false);
                var existingByExternalId = existing
                    .Where(t => ProviderConnectionMatches(t.ProviderConnectionId, providerConnectionId, provider.IntegrationId))
                    .ToDictionary(t => t.ExternalId, StringComparer.Ordinal);
                var projectNames = snapshot.Projects.ToDictionary(project => project.Id, project => project.Name, StringComparer.Ordinal);
                var remoteExternalIds = new HashSet<string>(StringComparer.Ordinal);
                var routingPolicy = ProviderSourceRoutingPolicy.FromRoutes(
                    await store.GetSyncRoutesAsync(cancellationToken).ConfigureAwait(false),
                    providerConnectionId,
                    provider.IntegrationId);
                var total = snapshot.Projects.Count + snapshot.Labels.Count + snapshot.Tasks.Count + snapshot.CompletedTasks.Count;
                var processed = 0;
                void ReportProgress()
                {
                    if (++processed % 50 == 0 || processed == total) snapshotProgress?.Invoke(processed, total);
                    cancellationToken.ThrowIfCancellationRequested();
                }
                if (total > 0) snapshotProgress?.Invoke(0, total);
                var projectsSynced = 0;
                foreach (var project in snapshot.Projects)
                {
                    await store.UpsertProjectAsync(WithProviderConnection(project, providerConnectionId), cancellationToken).ConfigureAwait(false);
                    projectsSynced++;
                    ReportProgress();
                }

                var labelsSynced = 0;
                foreach (var label in snapshot.Labels)
                {
                    await store.UpsertLabelAsync(WithProviderConnection(label, providerConnectionId), cancellationToken).ConfigureAwait(false);
                    labelsSynced++;
                    ReportProgress();
                }

                var sourceItemsAdded = 0;
                var sourceItemsUpdated = 0;

                foreach (var incomingTask in SortParentsFirst(snapshot.Tasks))
                {
                    ReportProgress();
                    var task = string.IsNullOrWhiteSpace(incomingTask.ProviderConnectionId)
                        ? incomingTask with { ProviderConnectionId = providerConnectionId }
                        : incomingTask;
                    if (string.IsNullOrWhiteSpace(task.ExternalId))
                    {
                        continue;
                    }

                    remoteExternalIds.Add(task.ExternalId);
                    var isNewSourceItem = !existingByExternalId.ContainsKey(task.ExternalId);
                    var routeMatch = routingPolicy.Match(task);
                    var routedTask = ApplyRouting(task, routeMatch);

                    await SaveSourceAsync(ToProviderSourceItem(routedTask, providerConnectionId, projectNames)).ConfigureAwait(false);
                    if (!isNewSourceItem)
                    {
                        sourceItemsUpdated++;
                        continue;
                    }

                    sourceItemsAdded++;
                }

                foreach (var incomingCompletedTask in snapshot.CompletedTasks)
                {
                    ReportProgress();
                    var completedTask = string.IsNullOrWhiteSpace(incomingCompletedTask.ProviderConnectionId)
                        ? incomingCompletedTask with { ProviderConnectionId = providerConnectionId }
                        : incomingCompletedTask;
                    if (string.IsNullOrWhiteSpace(completedTask.ExternalId) ||
                        remoteExternalIds.Contains(completedTask.ExternalId) ||
                        !existingByExternalId.TryGetValue(completedTask.ExternalId, out var existingSource) ||
                        existingSource.AdoptionState != ProviderSourceAdoptionStates.Adopted)
                    {
                        continue;
                    }

                    var mergedTask = MergeCompletedTask(completedTask, existingSource, providerConnectionId);
                    await SaveSourceAsync(ToProviderSourceItem(mergedTask, providerConnectionId, projectNames)).ConfigureAwait(false);
                    remoteExternalIds.Add(completedTask.ExternalId);
                    sourceItemsUpdated++;
                }

                var sourceItemsRemoved = 0;
                foreach (var orphan in existingByExternalId.Values.Where(t =>
                    t.AdoptionState != ProviderSourceAdoptionStates.Ignored &&
                    !remoteExternalIds.Contains(t.ExternalId)))
                {
                    if (orphan.AdoptionState == ProviderSourceAdoptionStates.Adopted && lookups is not null)
                    {
                        switch (lookups.GetValueOrDefault(orphan.ExternalId))
                        {
                            case ProviderTaskState.Completed:
                                await SaveSourceAsync(orphan with { CompletionState = TaskCompletionState.Completed }).ConfigureAwait(false);
                                sourceItemsUpdated++;
                                break;
                            case ProviderTaskState.Gone:
                                await sqlite!.MarkProviderSourceItemMissingAsync(orphan.Id, providerReadStartedAt, cancellationToken).ConfigureAwait(false);
                                break;
                        }
                        continue;
                    }

                    if (orphan.AdoptionState == ProviderSourceAdoptionStates.Adopted)
                    {
                        // Keep the local wrapper; detach the stale source link so local cleanup can proceed.
                        await store.DetachProviderSourceItemAsync(orphan.Id, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    if (await store.DeleteProviderSourceItemAsync(orphan.Id, cancellationToken).ConfigureAwait(false))
                    {
                        sourceItemsRemoved++;
                    }
                }

                await store.UpdateIntegrationSyncAsync(provider.IntegrationId, DateTimeOffset.UtcNow, snapshot.SyncToken, cancellationToken).ConfigureAwait(false);
                return new SyncSummary(
                    provider.IntegrationId,
                    !providerWriteFailed,
                    sourceItemsAdded,
                    sourceItemsUpdated,
                    sourceItemsRemoved,
                    projectsSynced,
                    labelsSynced,
                    completionOutcome.Synced,
                    providerWriteFailed ? "One or more provider writes failed; retry or review failed changes." : null,
                    NewSyncToken: snapshot.SyncToken,
                    DateUpdatesSynced: dateUpdateOutcome.Synced,
                    TitleUpdatesSynced: titleUpdateOutcome.Synced)
                {
                    ReopensSynced = completionOutcome.ReopensSynced,
                    MissingTasks = sqlite is null ? 0 : (await sqlite.GetMissingProviderTasksAsync(cancellationToken).ConfigureAwait(false))
                        .Count(task => task.Provider == provider.IntegrationId),
                    MicrosoftToDoListIds = provider.IntegrationId == IntegrationIds.MicrosoftToDo
                        ? snapshot.Projects.Select(project => project.Id).ToArray()
                        : [],
                };
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return SyncSummary.Failed(provider.IntegrationId, exception) with
            {
                CompletionsSynced = completionOutcome.Synced,
                ReopensSynced = completionOutcome.ReopensSynced,
                DateUpdatesSynced = dateUpdateOutcome.Synced,
                TitleUpdatesSynced = titleUpdateOutcome.Synced,
            };
        }
    }

    // Asks about linked open tasks that are in neither list of the snapshot: completed long ago, deleted, or archived with their project.
    private static async Task<IReadOnlyDictionary<string, ProviderTaskState>> LookUpAbsentTasksAsync(SqliteTaskStore store,
        ITaskLookupProvider provider, ProviderSnapshot snapshot, CancellationToken cancellationToken)
    {
        var present = snapshot.Tasks.Concat(snapshot.CompletedTasks).Select(task => task.ExternalId).ToHashSet(StringComparer.Ordinal);
        var underReview = (await store.GetMissingProviderTasksAsync(cancellationToken).ConfigureAwait(false)).Select(task => task.SourceItemId).ToHashSet(StringComparer.Ordinal);
        var absent = (await store.GetProviderSourceItemsAsync(provider.IntegrationId, includeAdopted: true, cancellationToken: cancellationToken).ConfigureAwait(false))
            .Where(item => item.AdoptionState == ProviderSourceAdoptionStates.Adopted && item.CompletionState == TaskCompletionState.Open &&
                ProviderConnectionMatches(item.ProviderConnectionId, provider.ProviderConnectionId, provider.IntegrationId) &&
                !present.Contains(item.ExternalId) && !underReview.Contains(item.Id))
            .Select(item => new ProviderTaskLookup(item.ExternalId, item.LastSeenAt)).ToArray();
        return absent.Length == 0 ? new Dictionary<string, ProviderTaskState>()
            : await provider.LookUpTasksAsync(absent, cancellationToken).ConfigureAwait(false);
    }

    private static TaskItem MergeCompletedTask(TaskItem completedTask, ProviderSourceItem existingSource, string providerConnectionId)
    {
        var title = string.IsNullOrWhiteSpace(completedTask.Title) ? existingSource.Title : completedTask.Title;
        return completedTask with
        {
            IntegrationId = string.IsNullOrWhiteSpace(completedTask.IntegrationId) ? existingSource.IntegrationId : completedTask.IntegrationId,
            ProviderConnectionId = providerConnectionId,
            Title = title,
            Description = completedTask.Description ?? existingSource.Description,
            ProjectId = completedTask.ProjectId ?? existingSource.SourceProjectId,
            ParentId = completedTask.ParentId,
            Priority = completedTask.Priority,
            CompletionState = TaskCompletionState.Completed,
            PlannedOn = completedTask.PlannedOn ?? existingSource.PlannedOn,
            PlannedAt = completedTask.PlannedAt ?? existingSource.PlannedAt,
            DeadlineOn = completedTask.DeadlineOn ?? existingSource.DeadlineOn,
            DeadlineAt = completedTask.DeadlineAt ?? existingSource.DeadlineAt,
            RecurrenceRule = completedTask.RecurrenceRule ?? existingSource.RecurrenceRule,
            ProviderMetadataJson = completedTask.ProviderMetadataJson ?? existingSource.SnapshotJson,
        };
    }

    private static TaskItem ApplyRouting(TaskItem task, ProviderSourceRouteMatch match)
    {
        return string.IsNullOrWhiteSpace(match.SpaceId) ? task : task with { SpaceId = match.SpaceId };
    }

    private static ProjectItem WithProviderConnection(ProjectItem project, string providerConnectionId)
    {
        return string.IsNullOrWhiteSpace(project.ProviderConnectionId)
            ? project with { ProviderConnectionId = providerConnectionId }
            : project;
    }

    private static LabelItem WithProviderConnection(LabelItem label, string providerConnectionId)
    {
        return string.IsNullOrWhiteSpace(label.ProviderConnectionId)
            ? label with { ProviderConnectionId = providerConnectionId }
            : label;
    }

    public async Task<int> SyncPendingCompletionsAsync(ISyncProvider provider, CancellationToken cancellationToken = default)
    {
        await store.ClearOrphanedProviderWriteDiagnosticsAsync(provider.IntegrationId, cancellationToken).ConfigureAwait(false);
        var outcome = await SyncPendingCompletionsCoreAsync(provider, cancellationToken).ConfigureAwait(false);
        return outcome.Synced;
    }

    private async Task<ProviderWriteSyncOutcome> SyncPendingCompletionsCoreAsync(
        ISyncProvider provider,
        CancellationToken cancellationToken,
        IReadOnlySet<string>? providerTaskIdsBlockedByPriorWrites = null)
    {
        var completions = await store.GetPendingCompletionsAsync(provider.IntegrationId, cancellationToken).ConfigureAwait(false);
        var synced = 0;
        var reopensSynced = 0;
        var hasFailures = false;
        var pendingDateUpdates = await store.GetPendingTaskDateUpdatesAsync(provider.IntegrationId, cancellationToken).ConfigureAwait(false);
        var blockedProviderTaskIds = providerTaskIdsBlockedByPriorWrites is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>(providerTaskIdsBlockedByPriorWrites, StringComparer.Ordinal);
        blockedProviderTaskIds.UnionWith(pendingDateUpdates
            .Where(update => update.RetryCount > 0)
            .Select(update => update.ProviderTaskId)
            .ToHashSet(StringComparer.Ordinal));
        foreach (var completion in completions)
        {
            if (!(await store.GetPendingCompletionsAsync(provider.IntegrationId, cancellationToken).ConfigureAwait(false))
                    .Contains(completion))
                continue;
            if (blockedProviderTaskIds.Contains(completion.ProviderTaskId))
                continue;
            // Preserve pre-bridge queue rows for recovery, but never let them bypass
            // the cloud claim or replay an uncertain recurring-provider action.
            if (store is SqliteTaskStore sqlite && await sqlite.IsPersonalCloudCompletionManagedAsync(completion.TaskId, cancellationToken).ConfigureAwait(false))
                continue;
            // A date edited while this network request is in flight belongs to a
            // later user action; acknowledge only the updates present beforehand.
            var obsoleteDateUpdates = completion.Completed
                ? (await store.GetPendingTaskDateUpdatesAsync(provider.IntegrationId, cancellationToken).ConfigureAwait(false))
                    .Where(update => update.ProviderTaskId == completion.ProviderTaskId && update.RetryCount == 0).ToArray()
                : [];
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                // A Todoist close can advance a recurring task before the response arrives.
                // Let the HTTP timeout bound the call rather than canceling a dispatched close.
                var requestToken = completion.Completed && provider.IntegrationId == IntegrationIds.Todoist
                    ? CancellationToken.None
                    : cancellationToken;
                await provider.CompleteTaskAsync(completion, requestToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (HttpRequestException exception) when (IsMissingProviderTask(exception))
            {
                await store.TryDropPendingCompletionAsync(completion, cancellationToken).ConfigureAwait(false);
                continue;
            }
            catch (Exception exception)
            {
                if (GetAuthorizationFailureMessage(exception) is { } authorizationError)
                    await RecordAuthorizationFailureAsync(completion, authorizationError, cancellationToken).ConfigureAwait(false);
                else
                {
                    await store.ClearPendingProviderWriteErrorAsync(new FailedProviderWrite
                    {
                        Id = completion.Id, Type = ProviderWriteTypes.Completion, TaskId = completion.TaskId,
                        Provider = completion.Provider, ProviderTaskId = completion.ProviderTaskId,
                        Completed = completion.Completed, CompletedAt = completion.CompletedAt,
                        CreatedAt = completion.CreatedAt, RetryCount = completion.RetryCount,
                    }, cancellationToken).ConfigureAwait(false);
                    if (ShouldCountProviderWriteAttempt(exception))
                        await RecordCompletionFailureAsync(completion, exception, cancellationToken).ConfigureAwait(false);
                }
                blockedProviderTaskIds.Add(completion.ProviderTaskId);
                hasFailures = true;
                continue;
            }
            await store.TryMarkCompletionSyncedAsync(completion, CancellationToken.None).ConfigureAwait(false);
            foreach (var update in obsoleteDateUpdates)
                await store.TryMarkTaskDateUpdateSyncedAsync(update, CancellationToken.None).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            synced++;
            if (!completion.Completed) reopensSynced++;
        }

        return new ProviderWriteSyncOutcome(synced, hasFailures, reopensSynced);
    }

    public async Task<int> SyncPendingTaskDateUpdatesAsync(ISyncProvider provider, CancellationToken cancellationToken = default)
    {
        await store.ClearOrphanedProviderWriteDiagnosticsAsync(provider.IntegrationId, cancellationToken).ConfigureAwait(false);
        var outcome = await SyncPendingTaskDateUpdatesCoreAsync(provider, cancellationToken).ConfigureAwait(false);
        return outcome.Synced;
    }

    public async Task<int> SyncPendingTaskTitleUpdatesAsync(ISyncProvider provider, CancellationToken cancellationToken = default)
    {
        await store.ClearOrphanedProviderWriteDiagnosticsAsync(provider.IntegrationId, cancellationToken).ConfigureAwait(false);
        var outcome = await SyncPendingTaskTitleUpdatesCoreAsync(provider, cancellationToken).ConfigureAwait(false);
        return outcome.Synced;
    }

    public async Task<PendingProviderWriteSummary> SyncPendingProviderWritesAsync(
        ISyncProvider provider,
        CancellationToken cancellationToken = default)
    {
        var outcome = await SyncPendingProviderWritesWithOutcomeAsync(provider, cancellationToken).ConfigureAwait(false);
        return outcome.Applied;
    }

    public async Task<(PendingProviderWriteSummary Applied, bool HasFailures)> SyncPendingProviderWritesWithOutcomeAsync(
        ISyncProvider provider,
        CancellationToken cancellationToken = default)
    {
        await store.ClearOrphanedProviderWriteDiagnosticsAsync(provider.IntegrationId, cancellationToken).ConfigureAwait(false);
        var dateUpdates = await SyncPendingTaskDateUpdatesCoreAsync(provider, cancellationToken).ConfigureAwait(false);
        var titleUpdates = await SyncPendingTaskTitleUpdatesCoreAsync(provider, cancellationToken).ConfigureAwait(false);
        var completions = await SyncPendingCompletionsCoreAsync(
            provider, cancellationToken,
            MergeBlockedProviderTaskIds(dateUpdates.BlockedProviderTaskIds, titleUpdates.BlockedProviderTaskIds)).ConfigureAwait(false);
        return (
            new PendingProviderWriteSummary(
                completions.Synced - completions.ReopensSynced,
                completions.ReopensSynced,
                dateUpdates.Synced,
                titleUpdates.Synced),
            dateUpdates.HasFailures || titleUpdates.HasFailures || completions.HasFailures);
    }

    private async Task<ProviderWriteSyncOutcome> SyncPendingTaskDateUpdatesCoreAsync(ISyncProvider provider, CancellationToken cancellationToken)
    {
        if (provider is not ITaskDateUpdateProvider dateUpdateProvider)
        {
            return new ProviderWriteSyncOutcome(0, false);
        }

        var updates = await store.GetPendingTaskDateUpdatesAsync(provider.IntegrationId, cancellationToken).ConfigureAwait(false);
        var synced = 0;
        var hasFailures = false;
        var blockedProviderTaskIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var update in updates)
        {
            if (!(await store.GetPendingTaskDateUpdatesAsync(provider.IntegrationId, cancellationToken).ConfigureAwait(false))
                    .Contains(update))
                continue;
            try
            {
                await dateUpdateProvider.UpdateTaskDateAsync(update, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (HttpRequestException exception) when (IsMissingProviderTask(exception))
            {
                await store.TryDropPendingTaskDateUpdateAsync(update, cancellationToken).ConfigureAwait(false);
                continue;
            }
            catch (Exception exception)
            {
                if (GetAuthorizationFailureMessage(exception) is { } authorizationError)
                    await RecordAuthorizationFailureAsync(update, authorizationError, cancellationToken).ConfigureAwait(false);
                else
                {
                    await store.ClearPendingProviderWriteErrorAsync(new FailedProviderWrite
                    {
                        Id = update.Id, Type = ProviderWriteTypes.DateUpdate, TaskId = update.TaskId,
                        Provider = update.Provider, ProviderTaskId = update.ProviderTaskId,
                        PlannedOn = update.PlannedOn, PlannedAt = update.PlannedAt,
                        CreatedAt = update.CreatedAt, RetryCount = update.RetryCount,
                    }, cancellationToken).ConfigureAwait(false);
                    if (ShouldCountProviderWriteAttempt(exception))
                        await RecordDateUpdateFailureAsync(update, exception, cancellationToken).ConfigureAwait(false);
                }
                blockedProviderTaskIds.Add(update.ProviderTaskId);
                hasFailures = true;
                continue;
            }
            await store.TryMarkTaskDateUpdateSyncedAsync(update, cancellationToken).ConfigureAwait(false);
            synced++;
        }

        return new ProviderWriteSyncOutcome(synced, hasFailures, BlockedProviderTaskIds: blockedProviderTaskIds);
    }

    private async Task<ProviderWriteSyncOutcome> SyncPendingTaskTitleUpdatesCoreAsync(ISyncProvider provider, CancellationToken cancellationToken)
    {
        if (provider is not ITaskTitleUpdateProvider titleUpdateProvider)
            return new ProviderWriteSyncOutcome(0, false);

        var updates = await store.GetPendingTaskTitleUpdatesAsync(provider.IntegrationId, cancellationToken).ConfigureAwait(false);
        var synced = 0;
        var hasFailures = false;
        var blockedProviderTaskIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var update in updates)
        {
            if (!(await store.GetPendingTaskTitleUpdatesAsync(provider.IntegrationId, cancellationToken).ConfigureAwait(false))
                    .Contains(update))
                continue;
            try
            {
                await titleUpdateProvider.UpdateTaskTitleAsync(update, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (HttpRequestException exception) when (IsMissingProviderTask(exception))
            {
                await store.TryDropPendingTaskTitleUpdateAsync(update, cancellationToken).ConfigureAwait(false);
                continue;
            }
            catch (Exception exception)
            {
                if (GetAuthorizationFailureMessage(exception) is { } authorizationError)
                    await RecordAuthorizationFailureAsync(update, authorizationError, cancellationToken).ConfigureAwait(false);
                else
                {
                    await store.ClearPendingProviderWriteErrorAsync(new FailedProviderWrite
                    {
                        Id = update.Id, Type = ProviderWriteTypes.TitleUpdate, TaskId = update.TaskId,
                        Provider = update.Provider, ProviderTaskId = update.ProviderTaskId,
                        Title = update.Title, CreatedAt = update.CreatedAt, RetryCount = update.RetryCount,
                    }, cancellationToken).ConfigureAwait(false);
                    if (ShouldCountProviderWriteAttempt(exception))
                        await RecordTitleUpdateFailureAsync(update, exception, cancellationToken).ConfigureAwait(false);
                }
                blockedProviderTaskIds.Add(update.ProviderTaskId);
                hasFailures = true;
                continue;
            }
            await store.TryMarkTaskTitleUpdateSyncedAsync(update, cancellationToken).ConfigureAwait(false);
            synced++;
        }

        return new ProviderWriteSyncOutcome(synced, hasFailures, BlockedProviderTaskIds: blockedProviderTaskIds);
    }

    private static IReadOnlySet<string>? MergeBlockedProviderTaskIds(
        IReadOnlySet<string>? first,
        IReadOnlySet<string>? second)
    {
        if (first is null && second is null)
            return null;
        var combined = first is null ? new HashSet<string>(StringComparer.Ordinal) : new HashSet<string>(first, StringComparer.Ordinal);
        if (second is not null)
            combined.UnionWith(second);
        return combined;
    }

    private sealed record ProviderWriteSyncOutcome(
        int Synced,
        bool HasFailures,
        int ReopensSynced = 0,
        IReadOnlySet<string>? BlockedProviderTaskIds = null);

    private static bool IsMissingProviderTask(HttpRequestException exception) =>
        exception.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone;

    private static bool ShouldCountProviderWriteAttempt(Exception exception) => exception switch
    {
        TimeoutException or OperationCanceledException => false,
        HttpRequestException requestException => requestException.StatusCode is not null and not
            (HttpStatusCode.RequestTimeout or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests),
        _ => true,
    };

    private static string? GetAuthorizationFailureMessage(Exception exception) => exception is HttpRequestException requestException
        ? requestException.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "Authentication required (HTTP 401). Reconnect the provider account.",
            HttpStatusCode.Forbidden => "Permission denied (HTTP 403). Check provider access.",
            _ => null,
        }
        : null;

    private Task<bool> RecordAuthorizationFailureAsync(
        PendingCompletion completion,
        string errorMessage,
        CancellationToken cancellationToken) =>
        store.RecordPendingProviderWriteErrorAsync(new FailedProviderWrite
        {
            Id = completion.Id,
            Type = ProviderWriteTypes.Completion,
            TaskId = completion.TaskId,
            Provider = completion.Provider,
            ProviderTaskId = completion.ProviderTaskId,
            Completed = completion.Completed,
            CompletedAt = completion.CompletedAt,
            CreatedAt = completion.CreatedAt,
            FailedAt = DateTimeOffset.UtcNow,
            RetryCount = completion.RetryCount,
            ErrorMessage = errorMessage,
        }, cancellationToken);

    private Task<bool> RecordAuthorizationFailureAsync(
        PendingTaskDateUpdate update,
        string errorMessage,
        CancellationToken cancellationToken) =>
        store.RecordPendingProviderWriteErrorAsync(new FailedProviderWrite
        {
            Id = update.Id,
            Type = ProviderWriteTypes.DateUpdate,
            TaskId = update.TaskId,
            Provider = update.Provider,
            ProviderTaskId = update.ProviderTaskId,
            PlannedOn = update.PlannedOn,
            PlannedAt = update.PlannedAt,
            CreatedAt = update.CreatedAt,
            FailedAt = DateTimeOffset.UtcNow,
            RetryCount = update.RetryCount,
            ErrorMessage = errorMessage,
        }, cancellationToken);

    private Task<bool> RecordAuthorizationFailureAsync(
        PendingTaskTitleUpdate update,
        string errorMessage,
        CancellationToken cancellationToken) =>
        store.RecordPendingProviderWriteErrorAsync(new FailedProviderWrite
        {
            Id = update.Id,
            Type = ProviderWriteTypes.TitleUpdate,
            TaskId = update.TaskId,
            Provider = update.Provider,
            ProviderTaskId = update.ProviderTaskId,
            Title = update.Title,
            CreatedAt = update.CreatedAt,
            FailedAt = DateTimeOffset.UtcNow,
            RetryCount = update.RetryCount,
            ErrorMessage = errorMessage,
        }, cancellationToken);

    private async Task RecordCompletionFailureAsync(PendingCompletion completion, Exception exception, CancellationToken cancellationToken)
    {
        var retryCount = completion.RetryCount + 1;
        if (retryCount >= MaxProviderWriteAttempts)
        {
            if (!await store.TryUpdatePendingCompletionRetryCountAsync(completion, retryCount, cancellationToken).ConfigureAwait(false))
                return;
            await store.MovePendingCompletionToFailedAsync(
                completion with { RetryCount = retryCount }, exception.Message, DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
            return;
        }
        await store.TryUpdatePendingCompletionRetryCountAsync(completion, retryCount, cancellationToken).ConfigureAwait(false);
    }

    private async Task RecordDateUpdateFailureAsync(PendingTaskDateUpdate update, Exception exception, CancellationToken cancellationToken)
    {
        var retryCount = update.RetryCount + 1;
        if (retryCount >= MaxProviderWriteAttempts)
        {
            if (!await store.TryUpdatePendingTaskDateUpdateRetryCountAsync(update, retryCount, cancellationToken).ConfigureAwait(false))
                return;
            await store.MovePendingTaskDateUpdateToFailedAsync(
                update with { RetryCount = retryCount }, exception.Message, DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
            return;
        }
        await store.TryUpdatePendingTaskDateUpdateRetryCountAsync(update, retryCount, cancellationToken).ConfigureAwait(false);
    }

    private async Task RecordTitleUpdateFailureAsync(PendingTaskTitleUpdate update, Exception exception, CancellationToken cancellationToken)
    {
        var retryCount = update.RetryCount + 1;
        if (retryCount >= MaxProviderWriteAttempts)
        {
            if (!await store.TryUpdatePendingTaskTitleUpdateRetryCountAsync(update, retryCount, cancellationToken).ConfigureAwait(false))
                return;
            await store.MovePendingTaskTitleUpdateToFailedAsync(
                update with { RetryCount = retryCount }, exception.Message, DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
            return;
        }
        await store.TryUpdatePendingTaskTitleUpdateRetryCountAsync(update, retryCount, cancellationToken).ConfigureAwait(false);
    }

    public static ProviderSourceItem ToProviderSourceItem(
        TaskItem task,
        string providerConnectionId,
        IReadOnlyDictionary<string, string> projectNames)
    {
        var sourceProjectName = task.ProjectId is not null && projectNames.TryGetValue(task.ProjectId, out var projectName)
            ? projectName
            : null;

        return new ProviderSourceItem
        {
            IntegrationId = task.IntegrationId,
            ProviderConnectionId = providerConnectionId,
            ExternalId = task.ExternalId!,
            ProviderTaskId = BuildProviderTaskId(task),
            Title = task.Title,
            Description = task.Description,
            SourceProjectId = task.ProjectId,
            SourceProjectName = sourceProjectName,
            ParentExternalId = BuildParentExternalId(task),
            SuggestedSpaceId = task.SpaceId,
            Priority = task.Priority,
            CompletionState = task.CompletionState,
            PlannedOn = task.PlannedOn,
            PlannedAt = task.PlannedAt,
            DeadlineOn = task.DeadlineOn,
            DeadlineAt = task.DeadlineAt,
            RecurrenceRule = task.RecurrenceRule,
            SourceUrl = BuildSourceUrl(task),
            SnapshotJson = task.ProviderMetadataJson,
            LastSeenAt = DateTimeOffset.UtcNow,
        };
    }

    private static bool ProviderConnectionMatches(string? taskConnectionId, string providerConnectionId, string integrationId)
    {
        if (string.IsNullOrWhiteSpace(taskConnectionId))
        {
            return string.Equals(providerConnectionId, integrationId, StringComparison.Ordinal) ||
                string.Equals(providerConnectionId, DefaultProviderConnectionId(integrationId), StringComparison.Ordinal);
        }

        return string.Equals(taskConnectionId, providerConnectionId, StringComparison.Ordinal);
    }

    private static string DefaultProviderConnectionId(string integrationId) => integrationId switch
    {
        IntegrationIds.Local => "local_default",
        IntegrationIds.Todoist => "todoist_default",
        IntegrationIds.MicrosoftToDo => "mstodo_default",
        _ => integrationId,
    };

    private static string BuildProviderTaskId(TaskItem task)
    {
        if (task.IntegrationId == IntegrationIds.MicrosoftToDo &&
            task.ProjectId?.StartsWith("mstodo_", StringComparison.Ordinal) == true &&
            !string.IsNullOrWhiteSpace(task.ExternalId))
        {
            return $"{task.ProjectId["mstodo_".Length..]}|{task.ExternalId}";
        }

        return task.ExternalId ?? task.Id;
    }

    private static string? BuildSourceUrl(TaskItem task)
    {
        return task.IntegrationId == IntegrationIds.Todoist && !string.IsNullOrWhiteSpace(task.ExternalId)
            ? $"https://app.todoist.com/app/task/{BuildTodoistTaskSlug(task.Title)}-{Uri.EscapeDataString(task.ExternalId)}"
            : null;
    }

    private static string BuildTodoistTaskSlug(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return "task";
        }

        var builder = new StringBuilder(title.Length);
        var previousWasSeparator = false;
        foreach (var character in title.ToLower(CultureInfo.InvariantCulture).Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (char.IsAsciiLetterOrDigit(character))
            {
                builder.Append(character);
                previousWasSeparator = false;
            }
            else if (!previousWasSeparator && builder.Length > 0)
            {
                builder.Append('-');
                previousWasSeparator = true;
            }
        }

        return builder.ToString().Trim('-') is { Length: > 0 } slug ? slug : "task";
    }

    private static string? BuildParentExternalId(TaskItem task)
    {
        if (string.IsNullOrWhiteSpace(task.ParentId))
        {
            return null;
        }

        var prefix = task.IntegrationId switch
        {
            IntegrationIds.Todoist => "todoist_",
            IntegrationIds.MicrosoftToDo => "mstodo_",
            _ => string.Empty,
        };

        return !string.IsNullOrWhiteSpace(prefix) && task.ParentId.StartsWith(prefix, StringComparison.Ordinal)
            ? task.ParentId[prefix.Length..]
            : task.ParentId;
    }

    private static IEnumerable<TaskItem> SortParentsFirst(IEnumerable<TaskItem> tasks)
    {
        return tasks.OrderBy(t => t.ParentId is not null).ThenBy(t => t.CreatedAt);
    }
}
