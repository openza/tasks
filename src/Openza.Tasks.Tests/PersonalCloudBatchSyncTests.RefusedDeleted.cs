using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Tests;

/// <summary>A new task the cloud refused, and the person then deleted, has nothing left to decide.</summary>
public sealed partial class PersonalCloudBatchSyncTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_refused_new_task_deleted_here_clears_itself_and_stays_deleted(bool permanently)
    {
        var (store, _) = await ConflictStoreAsync();
        var task = await RefusedThenDeletedAsync(store, permanently);

        Assert.Equal(1, await store.AutoResolvePersonalCloudTaskConflictsAsync(Instance));

        await AssertStaysDeletedAsync(store, task.Id, permanently);
    }

    [Fact]
    public async Task Use_cloud_version_does_not_bring_back_a_refused_task_deleted_here()
    {
        var (store, _) = await ConflictStoreAsync();
        var task = await RefusedThenDeletedAsync(store, permanently: false);
        var card = Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.Contains("stays deleted", card.ResolutionNotice);

        await store.ResolvePersonalCloudTaskConflictAsync(Instance, task.Id, keepDesktop: false);

        await AssertStaysDeletedAsync(store, task.Id, permanently: false);
    }

    [Fact]
    public async Task A_refused_new_task_restored_after_deleting_is_left_for_the_person()
    {
        var (store, _) = await ConflictStoreAsync();
        var task = await RefusedThenDeletedAsync(store, permanently: false);
        await store.ChangeRecentlyDeletedAsync(task.Id, permanently: false, Instance, Device);

        Assert.Equal(0, await store.AutoResolvePersonalCloudTaskConflictsAsync(Instance));

        Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.Contains(await store.GetTasksAsync(new TaskQuery()), t => t.Id == task.Id);
    }

    [Fact]
    public async Task A_refused_task_deleted_before_Recently_deleted_existed_stays_deleted()
    {
        var (store, _) = await ConflictStoreAsync();
        var task = new TaskItem { Id = "task_refused_old", Title = "Made up", SpaceId = "space_test" };
        await store.CreateRichTaskWithPersonalCloudIntentAsync(task, Instance, Device, null);
        var create = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        Assert.True(await store.ParkRejectedPersonalCloudTaskAsync(create, "invalid_transition", default));
        // Version 1.8.1 kept the row and hid it with a tombstone.
        await store.DeleteTaskWithPersonalCloudIntentAsync(task.Id, DateTimeOffset.UtcNow, 1, Instance, Device);
        Assert.DoesNotContain(await store.GetTasksAsync(new TaskQuery()), t => t.Id == task.Id);

        Assert.Equal(1, await store.AutoResolvePersonalCloudTaskConflictsAsync(Instance));

        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.DoesNotContain(await store.GetTasksAsync(new TaskQuery()), t => t.Id == task.Id);
        await store.StageUnpublishedTasksForPersonalCloudAsync(Instance, Device);
        Assert.DoesNotContain(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device), entry => entry.EntityId == task.Id);

        // A fresh download from the cloud, which never had the task, keeps it deleted too.
        const string emptyBaseline = """{"protocolVersion":1,"product":"tasks","checkpoint":0,"snapshot":{"spaces":[],"projects":[],"tasks":[],"labels":[],"taskLabels":[],"tombstones":[],"sourceDescriptors":[],"externalCommands":[],"catalog":[],"intents":[],"routes":[]}}""";
        await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath}"))
        {
            // As once the other changes waiting here have gone up.
            await connection.OpenAsync();
            var uploaded = connection.CreateCommand();
            uploaded.CommandText = "DELETE FROM personal_cloud_outbox";
            await uploaded.ExecuteNonQueryAsync();
        }
        await store.ReplacePersonalCloudWorkspaceFromBootstrapAsync(Instance, Device, emptyBaseline);
        Assert.DoesNotContain(await store.GetTasksAsync(new TaskQuery()), t => t.Id == task.Id);
    }

    // The connected app stopped listing the task, so it was unlinked and then deleted, while another computer's
    // copy of the same item is in the cloud.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_deleted_refused_copy_clears_and_the_other_computers_copy_stays(bool completedThere)
    {
        var (store, handler) = await ConflictStoreAsync();
        await RefusedCopyAndCloudCopyAsync(store, handler, notesHere: null, notesInCloud: null, changeCloud: cloud =>
        {
            if (!completedThere) return;
            cloud["completionState"] = "completed";
            cloud["completedAt"] = "2026-10-20T10:00:00.000Z";
        });
        await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath}"))
        {
            await connection.OpenAsync();
            var unlink = connection.CreateCommand();
            unlink.CommandText = "UPDATE tasks SET integration_id='openza_tasks',provider_connection_id=NULL,source_integration_id=NULL,source_external_id=NULL WHERE id='task_refused_copy'";
            await unlink.ExecuteNonQueryAsync();
        }
        await store.DeleteTaskWithPersonalCloudIntentAsync("task_refused_copy", DateTimeOffset.UtcNow, 1, Instance, Device);

        await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        var tasks = await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All });
        Assert.DoesNotContain(tasks, t => t.Id == "task_refused_copy");
        Assert.NotNull(await store.GetTaskAsync("task_cloud_copy"));
        Assert.DoesNotContain(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device), entry => entry.EntityId == "task_cloud_copy");
    }

    private static async Task<TaskItem> RefusedThenDeletedAsync(SqliteTaskStore store, bool permanently)
    {
        var task = new TaskItem { Id = "task_refused_deleted", Title = "Made up", SpaceId = "space_test" };
        await store.CreateRichTaskWithPersonalCloudIntentAsync(task, Instance, Device, null);
        var create = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        Assert.True(await store.ParkRejectedPersonalCloudTaskAsync(create, "invalid_transition", default));
        var stored = (await store.GetTaskAsync(task.Id))!;
        await store.DeleteTaskSubtreeWithPersonalCloudIntentAsync(task.Id, [stored], new Dictionary<string, long> { [task.Id] = 1 },
            DateTimeOffset.UtcNow, Instance, Device);
        // Removing it for good is refused while its card is open, so that case is the row already gone.
        if (permanently)
        {
            await using var connection = new SqliteConnection($"Data Source={store.DatabasePath}"); await connection.OpenAsync();
            var remove = connection.CreateCommand();
            remove.CommandText = "DELETE FROM recently_deleted_tasks WHERE task_id=@id; DELETE FROM tasks WHERE id=@id;";
            remove.Parameters.AddWithValue("@id", task.Id);
            await remove.ExecuteNonQueryAsync();
        }
        return stored;
    }

    private static async Task AssertStaysDeletedAsync(SqliteTaskStore store, string taskId, bool permanently)
    {
        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.DoesNotContain(await store.GetTasksAsync(new TaskQuery()), t => t.Id == taskId);
        await using var connection = new SqliteConnection($"Data Source={store.DatabasePath}"); await connection.OpenAsync();
        var trash = connection.CreateCommand();
        trash.CommandText = $"SELECT COUNT(*) FROM recently_deleted_tasks WHERE task_id='{taskId}'";
        Assert.Equal(permanently ? 0L : 1L, (long)(await trash.ExecuteScalarAsync())!);
        await store.StageUnpublishedTasksForPersonalCloudAsync(Instance, Device);
        Assert.DoesNotContain(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device), entry => entry.EntityId == taskId);
        // Removing it for good later, or bringing it back, stays on this computer: the cloud never had it.
        if (permanently) return;
        await store.ChangeRecentlyDeletedAsync(taskId, permanently: true, Instance, Device);
        Assert.DoesNotContain(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device), entry => entry.EntityId == taskId);
    }
}
