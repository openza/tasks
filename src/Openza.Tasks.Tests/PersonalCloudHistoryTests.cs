using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Services;

namespace Openza.Tasks.Tests;

public sealed class PersonalCloudHistoryTests
{
    [Fact]
    public async Task Pruning_requires_a_receipt_and_checkpoint_and_preserves_replay_seed_and_provider_state()
    {
        var directory = Directory.CreateTempSubdirectory("openza-cloud-history-");
        try
        {
            var store = new SqliteTaskStore(Path.Combine(directory.FullName, "tasks.db"));
            await store.InitializeAsync();
            await using var db = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=False");
            await db.OpenAsync();
            await ExecuteAsync(db, """
                INSERT INTO personal_cloud_checkpoints VALUES
                    ('instance','device','tasks',110,0), ('instance','peer','tasks',100,0);
                INSERT INTO personal_cloud_initial_sync(instance_id,device_id,seed_end_sequence,phase) VALUES ('instance','device',4,'Uploading');
                INSERT INTO personal_cloud_outbox(mutation_id,product,instance_id,device_id,device_sequence,operation,entity_id,
                    canonical_json,canonical_hash,created_at,acknowledged_at,server_change_seq) VALUES
                    ('safe','tasks','instance','device',1,'source.refreshSnapshot','task','{}',printf('%064d',0),0,1,45),
                    ('pending','tasks','instance','device',2,'source.refreshSnapshot','task','{}',printf('%064d',0),0,NULL,NULL),
                    ('ahead','tasks','instance','device',3,'source.refreshSnapshot','task','{}',printf('%064d',0),0,1,111),
                    ('provider','tasks','instance','device',4,'task.complete','task','{}',printf('%064d',0),0,1,NULL),
                    ('unknown','tasks','instance','device',5,'source.refreshSnapshot','task','{}',printf('%064d',0),0,1,NULL),
                    ('isolated','tasks','other','device',1,'source.refreshSnapshot','task','{}',printf('%064d',0),0,1,1);
                INSERT INTO personal_cloud_applied_changes VALUES
                    ('instance','tasks',45,'safe','task',0), ('instance','tasks',46,'provider','task',0),
                    ('instance','tasks',51,'older','task',0), ('instance','tasks',61,'recent','task',0);
                """);
            var progress = await store.GetPersonalCloudInitialSyncProgressAsync("instance", "device");
            Assert.Equal(4, progress!.Total);
            Assert.Equal(3, progress.Acknowledged);

            await store.PrunePersonalCloudHistoryAsync("instance", "device", 44, default);
            Assert.Equal(6, await ScalarAsync(db, "SELECT COUNT(*) FROM personal_cloud_outbox"));
            await store.PrunePersonalCloudHistoryAsync("instance", "device", 112, default);
            await store.PrunePersonalCloudHistoryAsync("instance", "device", 112, default);

            Assert.Equal(5, await ScalarAsync(db, "SELECT COUNT(*) FROM personal_cloud_outbox"));
            Assert.Equal(0, await ScalarAsync(db, "SELECT COUNT(*) FROM personal_cloud_outbox WHERE mutation_id='safe'"));
            Assert.Equal(2, await ScalarAsync(db, "SELECT COUNT(*) FROM personal_cloud_applied_changes WHERE change_seq IN (46,61)"));
            Assert.Equal(0, await ScalarAsync(db, "SELECT COUNT(*) FROM personal_cloud_applied_changes WHERE change_seq IN (45,51)"));
            Assert.Equal(progress, await store.GetPersonalCloudInitialSyncProgressAsync("instance", "device"));
            Assert.Equal(110, await store.GetPersonalCloudCheckpointAsync("instance", "repaired"));
            Assert.Equal(0, await store.GetPersonalCloudCheckpointAsync("new-instance", "repaired"));
        }
        finally { TestDirectory.Delete(directory.FullName); }
    }

    [Fact]
    public async Task Upgraded_database_shrinks_only_after_pruning_and_a_restore_point()
    {
        var directory = Directory.CreateTempSubdirectory("openza-cloud-compact-");
        try
        {
            var path = Path.Combine(directory.FullName, "tasks.db");
            var store = new SqliteTaskStore(path);
            await store.InitializeAsync();
            await using (var db = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                await db.OpenAsync();
                await ExecuteAsync(db, """
                    ALTER TABLE personal_cloud_initial_sync DROP COLUMN retired_seed_count;
                    DROP TABLE personal_cloud_history_maintenance;
                    DROP INDEX idx_personal_cloud_indirect_versions_mutation;
                    PRAGMA user_version=19;
                    INSERT INTO personal_cloud_checkpoints VALUES ('instance','device','tasks',1,0);
                    INSERT INTO personal_cloud_outbox(mutation_id,product,instance_id,device_id,device_sequence,operation,entity_id,
                        canonical_json,canonical_hash,created_at,acknowledged_at,server_change_seq) VALUES
                        ('safe','tasks','instance','device',1,'source.refreshSnapshot','task',
                        json_object('padding',hex(zeroblob(1000000))),printf('%064d',0),0,1,1);
                    """);
            }
            var bloatedSize = new FileInfo(path).Length;
            await store.InitializeAsync();
            await using (var db = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                await db.OpenAsync();
                Assert.Equal(1, await ScalarAsync(db, "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='idx_personal_cloud_indirect_versions_mutation'"));
            }
            var backup = new BackupService(path, Path.Combine(directory.FullName, "restore-points"));
            Assert.False(await store.CompactPersonalCloudHistoryAsync(backup));
            await store.PrunePersonalCloudHistoryAsync("instance", "device", 1, default);
            var missingDirectory = Path.Combine(directory.FullName, "not-a-directory");
            await File.WriteAllTextAsync(missingDirectory, "fixture");
            var prunedSize = new FileInfo(path).Length;
            await Assert.ThrowsAnyAsync<IOException>(() =>
                store.CompactPersonalCloudHistoryAsync(new BackupService(path, missingDirectory)));
            Assert.Equal(prunedSize, new FileInfo(path).Length);

            Assert.True(await store.CompactPersonalCloudHistoryAsync(backup));
            var restored = Assert.Single(backup.ListBackupInfo());
            Assert.Equal(BackupReasons.PreCompaction, restored.Reason);
            Assert.True(new FileInfo(path).Length < bloatedSize / 2);
            Assert.False(await new SqliteTaskStore(path).CompactPersonalCloudHistoryAsync(backup));
            Assert.Single(backup.ListBackupInfo());
        }
        finally { TestDirectory.Delete(directory.FullName); }
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }
}
