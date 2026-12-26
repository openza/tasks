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
