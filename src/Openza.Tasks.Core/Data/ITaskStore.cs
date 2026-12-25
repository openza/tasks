using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Core.Data;

public interface ITaskStore
{
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SpaceItem>> GetSpacesAsync(bool includeArchived = false, CancellationToken cancellationToken = default);
    Task UpsertSpaceAsync(SpaceItem space, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<TaskItem>> GetTasksAsync(TaskQuery query, CancellationToken cancellationToken = default);
    Task<TaskListRefreshSnapshot> GetTaskListRefreshSnapshotAsync(TaskQuery query, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<GlobalSearchResult>> SearchAsync(GlobalSearchQuery query, CancellationToken cancellationToken = default);
    Task<TaskCountSummary> GetTaskCountsAsync(string? spaceId = null, CancellationToken cancellationToken = default);
    Task<TaskItem?> GetTaskAsync(string id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ProjectItem>> GetProjectsAsync(string? spaceId = null, bool includeArchived = false, CancellationToken cancellationToken = default);
    Task<ProjectItem?> GetProjectAsync(string id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<LabelItem>> GetLabelsAsync(CancellationToken cancellationToken = default);
    Task<LabelItem?> GetLabelAsync(string id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ProjectItem>> GetProviderProjectsAsync(string integrationId, bool includeArchived = false, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<LabelItem>> GetProviderLabelsAsync(string integrationId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<IntegrationInfo>> GetIntegrationsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ProviderConnectionInfo>> GetProviderConnectionsAsync(CancellationToken cancellationToken = default);
    Task UpsertProviderConnectionAsync(ProviderConnectionInfo connection, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<TaskExternalLinkInfo>> GetTaskExternalLinksAsync(string taskId, CancellationToken cancellationToken = default);
    Task UpsertTaskExternalLinkAsync(TaskExternalLinkInfo link, CancellationToken cancellationToken = default);
    Task ReplaceTaskExternalLinkAsync(TaskExternalLinkInfo link, CancellationToken cancellationToken = default);
    Task DeleteTaskExternalLinkAsync(string id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ProviderSourceItem>> GetProviderSourceItemsAsync(string? integrationId = null, string? spaceId = null, bool includeAdopted = false, bool includeIgnored = false, CancellationToken cancellationToken = default);
    /// <summary>Connected items that Personal Cloud already brought here as tasks from another computer. Connected does not offer them.</summary>
    Task<IReadOnlySet<string>> GetProviderSourceItemIdsAlreadyInPersonalCloudAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(StringComparer.Ordinal));
    Task UpsertProviderSourceItemAsync(ProviderSourceItem item, CancellationToken cancellationToken = default);
    Task DetachProviderSourceItemAsync(string sourceItemId, CancellationToken cancellationToken = default);
    Task<bool> DeleteProviderSourceItemAsync(string sourceItemId, CancellationToken cancellationToken = default);
    Task<TaskItem?> AdoptProviderSourceItemAsync(string sourceItemId, string spaceId = SpaceIds.Default, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<TaskItem?>> AdoptProviderSourceItemsAsync(
        IReadOnlyList<(string SourceItemId, string SpaceId)> items, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<TaskItem?>> AdoptProviderSourceItemsAsync(
        IReadOnlyList<ProviderSourceAdoptionRequest> items, CancellationToken cancellationToken = default);
    Task<bool> SkipProviderSourceItemAsync(string sourceItemId, CancellationToken cancellationToken = default);
    Task<bool> UnskipProviderSourceItemAsync(string sourceItemId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SyncRouteInfo>> GetSyncRoutesAsync(CancellationToken cancellationToken = default);
    Task UpsertSyncRouteAsync(SyncRouteInfo route, CancellationToken cancellationToken = default);
    Task RecordSyncRouteRunAsync(SyncRouteRunInfo run, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SyncRouteRunInfo>> GetSyncRouteRunsAsync(string? routeId = null, CancellationToken cancellationToken = default);
    Task UpsertTaskAsync(TaskItem task, CancellationToken cancellationToken = default);
    Task UpsertTaskWithPendingUpdatesAsync(TaskItem task, PendingCompletion? completion, PendingTaskDateUpdate? dateUpdate, PendingTaskTitleUpdate? titleUpdate = null, CancellationToken cancellationToken = default);
    Task<bool> TryUpsertTaskWithPendingUpdatesAsync(TaskItem task, long expectedRevision, PendingCompletion? completion, PendingTaskDateUpdate? dateUpdate, PendingTaskTitleUpdate? titleUpdate = null, CancellationToken cancellationToken = default);
    Task MoveTaskToSpaceAsync(string taskId, string targetSpaceId, CancellationToken cancellationToken = default);
    Task UpsertProjectAsync(ProjectItem project, CancellationToken cancellationToken = default);
    Task UpsertLabelAsync(LabelItem label, CancellationToken cancellationToken = default);
    Task DeleteLabelAsync(string labelId, CancellationToken cancellationToken = default);
    Task SetTaskLabelsAsync(string taskId, IReadOnlyList<LabelItem> labels, CancellationToken cancellationToken = default);
    Task DeleteTaskAsync(string taskId, CancellationToken cancellationToken = default);
    Task<bool> TryDeleteTaskAsync(string taskId, long expectedRevision, CancellationToken cancellationToken = default);
    Task<bool> TryDeleteTaskSubtreeAsync(string rootTaskId, IReadOnlyList<TaskItem> expectedTasks, CancellationToken cancellationToken = default);
    Task DeleteProjectAsync(string projectId, bool moveTasksToInbox, CancellationToken cancellationToken = default);
    Task CompleteTaskAsync(string taskId, CancellationToken cancellationToken = default);
    Task ReopenTaskAsync(string taskId, CancellationToken cancellationToken = default);
    Task SetTaskCompletionWithPendingUpdateAsync(string taskId, bool completed, PendingCompletion? completion, CancellationToken cancellationToken = default);
    Task QueueCompletionAsync(PendingCompletion completion, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PendingCompletion>> GetPendingCompletionsAsync(string provider, CancellationToken cancellationToken = default);
    Task<PendingProviderWriteSummary> GetPendingProviderWriteSummaryAsync(string provider, CancellationToken cancellationToken = default);
    Task MarkCompletionSyncedAsync(string completionId, CancellationToken cancellationToken = default);
    Task DropPendingCompletionAsync(string completionId, CancellationToken cancellationToken = default);
    Task UpdatePendingCompletionRetryCountAsync(string completionId, int retryCount, CancellationToken cancellationToken = default);
    Task<bool> TryMarkCompletionSyncedAsync(PendingCompletion expected, CancellationToken cancellationToken = default);
    Task<bool> TryDropPendingCompletionAsync(PendingCompletion expected, CancellationToken cancellationToken = default);
    Task<bool> TryUpdatePendingCompletionRetryCountAsync(PendingCompletion expected, int retryCount, CancellationToken cancellationToken = default);
    Task<bool> MovePendingCompletionToFailedAsync(PendingCompletion completion, string errorMessage, DateTimeOffset failedAt, CancellationToken cancellationToken = default);
    Task<bool> RecordPendingProviderWriteErrorAsync(FailedProviderWrite failure, CancellationToken cancellationToken = default);
    Task ClearPendingProviderWriteErrorAsync(FailedProviderWrite expected, CancellationToken cancellationToken = default);
    Task<int> ClearOrphanedProviderWriteDiagnosticsAsync(string provider, CancellationToken cancellationToken = default);
    Task QueueTaskDateUpdateAsync(PendingTaskDateUpdate update, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PendingTaskDateUpdate>> GetPendingTaskDateUpdatesAsync(string provider, CancellationToken cancellationToken = default);
    Task MarkTaskDateUpdateSyncedAsync(string updateId, CancellationToken cancellationToken = default);
    Task DropPendingTaskDateUpdateAsync(string updateId, CancellationToken cancellationToken = default);
    Task UpdatePendingTaskDateUpdateRetryCountAsync(string updateId, int retryCount, CancellationToken cancellationToken = default);
    Task<bool> TryMarkTaskDateUpdateSyncedAsync(PendingTaskDateUpdate expected, CancellationToken cancellationToken = default);
    Task<bool> TryDropPendingTaskDateUpdateAsync(PendingTaskDateUpdate expected, CancellationToken cancellationToken = default);
    Task<bool> TryUpdatePendingTaskDateUpdateRetryCountAsync(PendingTaskDateUpdate expected, int retryCount, CancellationToken cancellationToken = default);
    Task<bool> MovePendingTaskDateUpdateToFailedAsync(PendingTaskDateUpdate update, string errorMessage, DateTimeOffset failedAt, CancellationToken cancellationToken = default);
    Task QueueTaskTitleUpdateAsync(PendingTaskTitleUpdate update, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PendingTaskTitleUpdate>> GetPendingTaskTitleUpdatesAsync(string provider, CancellationToken cancellationToken = default);
    Task MarkTaskTitleUpdateSyncedAsync(string updateId, CancellationToken cancellationToken = default);
    Task DropPendingTaskTitleUpdateAsync(string updateId, CancellationToken cancellationToken = default);
    Task<bool> TryMarkTaskTitleUpdateSyncedAsync(PendingTaskTitleUpdate expected, CancellationToken cancellationToken = default);
    Task<bool> TryDropPendingTaskTitleUpdateAsync(PendingTaskTitleUpdate expected, CancellationToken cancellationToken = default);
    Task<bool> TryUpdatePendingTaskTitleUpdateRetryCountAsync(PendingTaskTitleUpdate expected, int retryCount, CancellationToken cancellationToken = default);
    Task<bool> MovePendingTaskTitleUpdateToFailedAsync(PendingTaskTitleUpdate update, string errorMessage, DateTimeOffset failedAt, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<FailedProviderWrite>> GetFailedProviderWritesAsync(string? provider = null, CancellationToken cancellationToken = default);
    Task<bool> DiscardFailedProviderWriteAsync(string id, CancellationToken cancellationToken = default);
    Task SetIntegrationConfiguredAsync(string id, bool configured, CancellationToken cancellationToken = default);
    Task SetIntegrationActiveAsync(string id, bool active, CancellationToken cancellationToken = default);
    Task UpdateIntegrationSyncAsync(string id, DateTimeOffset lastSyncAt, string? syncToken, CancellationToken cancellationToken = default);
}
