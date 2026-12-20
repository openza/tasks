using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Core.Data;

public sealed partial class SqliteTaskStore
{
    public async Task<bool> TryDeleteTaskSubtreeAsync(
        string rootTaskId,
        IReadOnlyList<TaskItem> expectedTasks,
        CancellationToken cancellationToken = default) =>
        await ChangeTaskSubtreeDeletionAsync(rootTaskId, expectedTasks, permanently: true, cancellationToken).ConfigureAwait(false);

    public async Task<bool> ChangeTaskSubtreeDeletionAsync(
        string rootTaskId,
        IReadOnlyList<TaskItem> expectedTasks,
        bool permanently,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var subtree = await ReadMatchingTaskSubtreeAsync(connection, rootTaskId, expectedTasks, cancellationToken).ConfigureAwait(false);
        if (subtree is null)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return false;
        }

        foreach (var task in subtree)
            await EnsureTaskCanBeDeletedAsync(connection, task, cancellationToken).ConfigureAwait(false);

        var deletedAt = _timeProvider.GetUtcNow();
        foreach (var task in subtree)
        {
            var linkCommand = connection.CreateCommand();
            linkCommand.CommandText = "UPDATE sync_item_links SET local_task_id = NULL, updated_at = @updated_at WHERE local_task_id = @task_id";
            linkCommand.Parameters.AddWithValue("@task_id", task.Id);
            linkCommand.Parameters.AddWithValue("@updated_at", ToDbDate(DateTimeOffset.UtcNow));
            await linkCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            var missingSourceCommand = connection.CreateCommand();
            missingSourceCommand.CommandText = """
                UPDATE provider_source_items
                SET adopted_task_id = NULL,
                    updated_at = @updated_at
                WHERE adopted_task_id = @task_id
                  AND adoption_state = @adoption_state
                """;
            missingSourceCommand.Parameters.AddWithValue("@task_id", task.Id);
            missingSourceCommand.Parameters.AddWithValue("@adoption_state", ProviderSourceAdoptionStates.Missing);
            missingSourceCommand.Parameters.AddWithValue("@updated_at", ToDbDate(DateTimeOffset.UtcNow));
            await missingSourceCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            await ClearPendingProviderWritesForDeletedTaskAsync(connection, task.Id, cancellationToken).ConfigureAwait(false);
            var deleteCommand = connection.CreateCommand();
            deleteCommand.CommandText = permanently ? "DELETE FROM tasks WHERE id = @task_id" : """
                INSERT INTO recently_deleted_tasks(task_id,root_id,deleted_at,project_id)
                  SELECT id,@root,@at,project_id FROM tasks WHERE id=@task_id;
                UPDATE tasks SET project_id=NULL,revision=revision+1 WHERE id=@task_id;
                """;
            deleteCommand.Parameters.AddWithValue("@task_id", task.Id);
            if (!permanently)
            {
                deleteCommand.Parameters.AddWithValue("@root", rootTaskId);
                deleteCommand.Parameters.AddWithValue("@at", deletedAt.ToUnixTimeMilliseconds());
            }
            if (await deleteCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != (permanently ? 1 : 2))
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return false;
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<IReadOnlyList<PersonalCloudK1OutboxEntry>> DeleteTaskSubtreeWithPersonalCloudIntentAsync(
        string rootTaskId,
        IReadOnlyList<TaskItem> expectedTasks,
        IReadOnlyDictionary<string, long> baseEntityVersions,
        DateTimeOffset deletedAt,
        string instanceId,
        string deviceId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var subtree = await ReadMatchingTaskSubtreeAsync(connection, rootTaskId, expectedTasks, cancellationToken).ConfigureAwait(false)
            ?? throw new PersonalCloudK0ContractException("version_conflict", "The task hierarchy changed. Refresh and try again.");

        foreach (var task in subtree)
            await EnsureTaskCanBeDeletedAsync(connection, task, cancellationToken).ConfigureAwait(false);
        foreach (var task in subtree)
        {
            if (!baseEntityVersions.TryGetValue(task.Id, out var version) || version <= 0)
                throw new PersonalCloudK0ContractException("invalid_request", "A cloud version is required for every task in the subtree.");
        }

        var entries = new List<PersonalCloudK1OutboxEntry>(subtree.Count);
        foreach (var task in subtree)
        {
            entries.Add(await CreateTaskDeleteIntentCoreAsync(connection, task.Id, deletedAt, baseEntityVersions[task.Id],
                instanceId, deviceId, cancellationToken, restorable: true).ConfigureAwait(false));
            await RecordRecentlyDeletedSubtreeAsync(connection, task.Id, rootTaskId, deletedAt, cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return entries;
    }

    private async Task<IReadOnlyList<TaskItem>?> ReadMatchingTaskSubtreeAsync(
        SqliteConnection connection,
        string rootTaskId,
        IReadOnlyList<TaskItem> expectedTasks,
        CancellationToken cancellationToken)
    {
        if (expectedTasks.Count == 0)
            return null;
        var expectedById = new Dictionary<string, TaskItem>(StringComparer.Ordinal);
        foreach (var task in expectedTasks)
            if (!expectedById.TryAdd(task.Id, task))
                return null;
        if (!expectedById.ContainsKey(rootTaskId))
            return null;

        var allTasks = await ReadTasksAsync(connection, cancellationToken).ConfigureAwait(false);
        var tasksById = allTasks.ToDictionary(task => task.Id, StringComparer.Ordinal);
        if (!tasksById.TryGetValue(rootTaskId, out var root))
            return null;
        var children = allTasks
            .Where(task => !string.IsNullOrWhiteSpace(task.ParentId))
            .GroupBy(task => task.ParentId!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var actualSubtree = new List<TaskItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<(TaskItem Task, bool Visited)>();
        pending.Push((root, false));
        while (pending.TryPop(out var item))
        {
            if (item.Visited)
            {
                actualSubtree.Add(item.Task);
                continue;
            }
            if (!seen.Add(item.Task.Id))
                return null;
            pending.Push((item.Task, true));
            if (!children.TryGetValue(item.Task.Id, out var childTasks))
                continue;
            foreach (var child in childTasks)
                pending.Push((child, false));
        }

        if (actualSubtree.Count != expectedById.Count)
            return null;
        foreach (var task in actualSubtree)
        {
            if (!expectedById.TryGetValue(task.Id, out var expected) ||
                expected.ParentId != task.ParentId || expected.Revision != task.Revision)
                return null;
        }
        return actualSubtree;
    }

    private static async Task EnsureTaskCanBeDeletedAsync(SqliteConnection connection, TaskItem task, CancellationToken cancellationToken)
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
        var adoptedProvider = await ReadAdoptedProviderLinkAsync(connection, task.Id, cancellationToken).ConfigureAwait(false);
        if (adoptedProvider is not null)
            throw new ProviderLinkedTaskDeleteException(task.Id, adoptedProvider);
    }
}
