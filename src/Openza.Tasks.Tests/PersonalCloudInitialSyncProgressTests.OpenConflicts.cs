using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Tests;

/// <summary>Design step 11: the first sync is complete only when no conflict is open.</summary>
public sealed partial class PersonalCloudInitialSyncProgressTests
{
    [Fact]
    public async Task First_sync_waits_for_open_conflicts_before_it_is_complete()
    {
        var (store, service, _, _, _) = await CreateAsync();
        await store.UpsertTaskAsync(new() { Id = "local_open_conflict_01", Title = "Synthetic", SpaceId = SpaceIds.Default });
        await ConflictRowAsync(store.DatabasePath, """
            INSERT INTO personal_cloud_task_conflicts(mutation_id,instance_id,device_id,entity_id,device_sequence,canonical_json)
            VALUES('synthetic_open_conflict',@i,@d,'task_elsewhere',1,'{"mutationId":"synthetic_open_conflict","entityKind":"task","entityId":"task_elsewhere","operation":"task.patch","payload":{"fields":{"title":"Desktop title"}}}')
            """);
        Assert.NotEmpty(await store.GetPersonalCloudTaskConflictsAsync(Instance));

        var first = await service.SyncAsync();

        Assert.Equal(PersonalCloudInitialSyncPhase.Blocked, first.InitialSyncProgress!.Phase);
        Assert.Equal(PersonalCloudSetupService.TaskConflictsOpenCode, first.InitialSyncProgress.ErrorCode);
        Assert.Equal(first.InitialSyncProgress.Total, first.InitialSyncProgress.Acknowledged);
        Assert.Contains("open conflicts are settled", first.InitialSyncProgress.Summary, StringComparison.Ordinal);
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));

        await ConflictRowAsync(store.DatabasePath, "DELETE FROM personal_cloud_task_conflicts WHERE mutation_id='synthetic_open_conflict'");
        var second = await service.SyncAsync();

        Assert.True(second.InitialSyncProgress!.IsComplete);
    }

    private static async Task ConflictRowAsync(string path, string sql)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False");
        await connection.OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("@i", Instance);
        command.Parameters.AddWithValue("@d", Device);
        await command.ExecuteNonQueryAsync();
    }
}
