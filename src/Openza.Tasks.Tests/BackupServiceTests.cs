using System.Buffers.Binary;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Core.Services;
using Openza.Tasks.Desktop.Services;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Tests;

public sealed class BackupServiceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "openza-backup-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    [Trait("Category", "WindowsSmoke")]
    public void Restore_point_path_stays_under_package_local_state()
    {
        var localState = Path.Combine("package-root", "LocalState");

        Assert.Equal(Path.Combine(localState, "restore-points"), BackupPaths.GetRestorePointDirectory(localState));
        Assert.Equal(Path.Combine(localState, "backups"), BackupPaths.GetLegacyPackageBackupDirectory(localState));
    }

    [Fact]
    [Trait("Category", "WindowsSmoke")]
    public void Redirected_stable_backup_path_resolves_inside_package_cache()
    {
        var localState = Path.Combine(_directory, "Packages", "Openza.OpenzaTasks.Preview_rt595jwp8ay6e", "LocalState");
        var candidates = BackupPaths.GetRedirectedStableBackupDirectories(localState, BackupPaths.PreviewPackageIdentity);

        var candidate = Assert.Single(candidates);
        Assert.Equal(
            Path.Combine(
                _directory,
                "Packages",
                "Openza.OpenzaTasks.Preview_rt595jwp8ay6e",
                "LocalCache",
                "Local",
                "Openza",
                "Tasks Preview",
                "Backups"),
            candidate);
    }

    [Fact]
    [Trait("Category", "WindowsSmoke")]
    public async Task CreateBackup_writes_metadata_and_lists_counts()
    {
        var databasePath = await CreateDatabaseAsync("source.db", taskId: "task_1", projectId: "project_1");
        var service = CreateService(databasePath);

        var backupPath = await service.CreateBackupAsync(BackupReasons.Manual);
        var backups = service.ListBackupInfo();

        var backup = Assert.Single(backups);
        Assert.Equal(backupPath, backup.Path);
        Assert.Equal(BackupReasons.Manual, backup.Reason);
        Assert.Equal(1, backup.TaskCount);
        Assert.Equal(1, backup.ProjectCount);
        Assert.Equal(1, backup.SpaceCount);
        Assert.Equal(BackupIntegrityStatuses.Valid, backup.IntegrityStatus);
        Assert.True(File.Exists($"{backupPath}.json"));
        Assert.Contains("Manual", backup.DisplayName, StringComparison.Ordinal);

        var metadata = JsonSerializer.Deserialize<BackupMetadata>(await File.ReadAllTextAsync($"{backupPath}.json"));
        Assert.NotNull(metadata);
        Assert.Equal("test", metadata.AppFlavor);
        Assert.Equal("1.2.3.4", metadata.AppVersion);
    }

    [Fact]
    public async Task Backup_storage_makes_existing_and_new_files_private_on_unix()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var databasePath = await CreateDatabaseAsync("permissions-source.db", taskId: "task_permissions");
        var backupDirectory = Path.Combine(_directory, "permission-backups");
        Directory.CreateDirectory(backupDirectory);
        var existingDirectoryMode =
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        File.SetUnixFileMode(backupDirectory, existingDirectoryMode);
        var existingDatabase = Path.Combine(backupDirectory, "existing.db");
        var existingMetadata = $"{existingDatabase}.json";
        await File.WriteAllTextAsync(existingDatabase, "existing");
        await File.WriteAllTextAsync(existingMetadata, "existing");
        var permissiveFileMode =
            UnixFileMode.UserRead | UnixFileMode.UserWrite |
            UnixFileMode.GroupRead | UnixFileMode.GroupWrite |
            UnixFileMode.OtherRead | UnixFileMode.OtherWrite;
        File.SetUnixFileMode(existingDatabase, permissiveFileMode);
        File.SetUnixFileMode(existingMetadata, permissiveFileMode);

        var service = CreateService(databasePath, backupDirectory);
        _ = service.ListBackups();
        var createdDatabase = await service.CreateBackupAsync(BackupReasons.Manual);

        var privateFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        Assert.Equal(existingDirectoryMode, File.GetUnixFileMode(backupDirectory));
        Assert.Equal(privateFileMode, File.GetUnixFileMode(existingDatabase));
        Assert.Equal(privateFileMode, File.GetUnixFileMode(existingMetadata));
        Assert.Equal(privateFileMode, File.GetUnixFileMode(createdDatabase));
        Assert.Equal(privateFileMode, File.GetUnixFileMode($"{createdDatabase}.json"));
    }

    [Fact]
    public async Task MigrateLegacyBackups_copies_valid_backups_once()
    {
        var databasePath = await CreateDatabaseAsync("legacy-source.db", taskId: "task_legacy");
        var legacyDirectory = Path.Combine(_directory, "legacy");
        var stableDirectory = Path.Combine(_directory, "stable");
        var legacyService = CreateService(databasePath, legacyDirectory);
        var legacyBackup = await legacyService.CreateBackupAsync(BackupReasons.Manual);
        var service = CreateService(databasePath, stableDirectory);

        var firstCopyCount = await service.MigrateLegacyBackupsAsync(legacyDirectory);
        var secondCopyCount = await service.MigrateLegacyBackupsAsync(legacyDirectory);

        var copied = Assert.Single(service.ListBackupInfo());
        Assert.Equal(1, firstCopyCount);
        Assert.Equal(0, secondCopyCount);
        Assert.Equal(BackupReasons.Manual, copied.Reason);
        Assert.NotEqual(legacyBackup, copied.Path);
    }

    [Fact]
    public async Task MigrateLegacyBackups_copies_legacy_and_redirected_restore_points_once()
    {
        var databasePath = await CreateDatabaseAsync("legacy-source.db", taskId: "task_legacy");
        var legacyDirectory = Path.Combine(_directory, "LocalState", "backups");
        var redirectedDirectory = Path.Combine(_directory, "LocalCache", "Local", "Openza", "Tasks Preview", "Backups");
        var restorePointDirectory = Path.Combine(_directory, "LocalState", "restore-points");
        var legacyBackup = await CreateService(databasePath, legacyDirectory).CreateBackupAsync(BackupReasons.Manual);
        Directory.CreateDirectory(redirectedDirectory);
        File.Copy(legacyBackup, Path.Combine(redirectedDirectory, Path.GetFileName(legacyBackup)));
        await File.WriteAllTextAsync(Path.Combine(redirectedDirectory, "not-a-database.db"), "not sqlite");
        var service = CreateService(databasePath, restorePointDirectory);

        var copied = await service.MigrateLegacyBackupsAsync([legacyDirectory, redirectedDirectory]);

        Assert.Equal(1, copied);
        var restorePoint = Assert.Single(service.ListBackupInfo());
        Assert.Equal(BackupReasons.Manual, restorePoint.Reason);
        Assert.Equal(1, restorePoint.TaskCount);
        Assert.DoesNotContain($"{Path.DirectorySeparatorChar}Openza{Path.DirectorySeparatorChar}", restorePoint.Path, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Retention_prunes_owned_daily_and_event_backups()
    {
        var databasePath = await CreateDatabaseAsync("retention.db", taskId: "task_retention");
        var service = CreateService(
            databasePath,
            Path.Combine(_directory, "retention-backups"),
            new BackupRetentionPolicy(DailyBackups: 1, WeeklyBackups: 0, MonthlyBackups: 0, EventBackups: 1));

        await service.CreateBackupAsync(BackupReasons.Daily);
        await service.CreateBackupAsync(BackupReasons.Daily);
        await service.CreateBackupAsync(BackupReasons.Daily);
        await service.CreateBackupAsync(BackupReasons.Manual);
        await service.CreateBackupAsync(BackupReasons.Manual);
        await service.CreateBackupAsync(BackupReasons.PreImport);

        var backups = service.ListBackupInfo();

        Assert.Equal(3, backups.Count);
        Assert.Single(backups, backup => backup.Reason == BackupReasons.Daily);
        Assert.Single(backups, backup => backup.Reason == BackupReasons.Manual);
        Assert.Single(backups, backup => backup.Reason == BackupReasons.PreImport);
    }

    [Fact]
    public async Task Manual_retention_does_not_evict_restore_safety_points()
    {
        var databasePath = await CreateDatabaseAsync("safety-retention.db", taskId: "task_safety_retention");
        var service = CreateService(databasePath, Path.Combine(_directory, "safety-retention"),
            new BackupRetentionPolicy(DailyBackups: 0, WeeklyBackups: 0, MonthlyBackups: 0, EventBackups: 1));
        var preRestore = await service.CreateBackupAsync(BackupReasons.PreRestore);
        var preMigration = await service.CreateBackupAsync(BackupReasons.PreMigration);

        for (var index = 0; index < 4; index++)
            await service.CreateBackupAsync(BackupReasons.Manual);

        var backups = service.ListBackupInfo();
        Assert.Contains(backups, backup => backup.Path == preRestore);
        Assert.Contains(backups, backup => backup.Path == preMigration);
        Assert.Single(backups, backup => backup.Reason == BackupReasons.Manual);
    }

    [Fact]
    public async Task Safety_retention_keeps_newest_ten_separately_from_event_backups()
    {
        var databasePath = await CreateDatabaseAsync("bounded-safety-retention.db", taskId: "task_bounded_safety_retention");
        var service = CreateService(databasePath, Path.Combine(_directory, "bounded-safety-retention"),
            new BackupRetentionPolicy(DailyBackups: 0, WeeklyBackups: 0, MonthlyBackups: 0, EventBackups: 1));
        var reasons = new[] { BackupReasons.PreRestore, BackupReasons.PreImport, BackupReasons.PreMigration };
        var safetyPaths = new List<string>();

        for (var index = 0; index < 12; index++)
        {
            safetyPaths.Add(await service.CreateBackupAsync(reasons[index % reasons.Length]));
            await Task.Delay(5);
        }
        await service.CreateBackupAsync(BackupReasons.Manual);

        var backups = service.ListBackupInfo();
        Assert.Equal(10, backups.Count(backup => backup.Reason is BackupReasons.PreRestore or BackupReasons.PreImport or BackupReasons.PreMigration));
        Assert.DoesNotContain(backups, backup => backup.Path == safetyPaths[0]);
        Assert.DoesNotContain(backups, backup => backup.Path == safetyPaths[1]);
        foreach (var path in safetyPaths.Skip(2))
            Assert.Contains(backups, backup => backup.Path == path);
        Assert.Single(backups, backup => backup.Reason == BackupReasons.Manual);
    }

    [Fact]
    public async Task Repeated_restores_prune_safety_points_after_success_and_preserve_source()
    {
        var currentPath = await CreateDatabaseAsync("repeated-restore-current.db", taskId: "task_current_restore");
        var sourcePath = await CreateDatabaseAsync("repeated-restore-source.db", taskId: "task_restore_source");
        var service = CreateService(
            currentPath,
            Path.Combine(_directory, "repeated-restore-backups"),
            new BackupRetentionPolicy(DailyBackups: 0, WeeklyBackups: 0, MonthlyBackups: 0, EventBackups: 1, SafetyBackups: 10));

        for (var restore = 0; restore < 12; restore++)
            await service.RestoreBackupAsync(sourcePath);

        Assert.Equal(10, service.ListBackupInfo().Count(backup =>
            backup.Reason is BackupReasons.PreRestore or BackupReasons.PreImport or BackupReasons.PreMigration));
        Assert.True(File.Exists(sourcePath));
    }

    [Fact]
    [Trait("Category", "WindowsSmoke")]
    public async Task File_restore_comparison_reads_backup_and_current_counts_without_modifying_either()
    {
        var current = await CreateDatabaseAsync("current.db", taskId: "task_current", projectId: "project_current");
        var snapshot = await CreateDatabaseAsync("export.db");
        var beforeCurrent = await File.ReadAllBytesAsync(current);
        var beforeSnapshot = await File.ReadAllBytesAsync(snapshot);
        var viewModel = new MainWindowViewModel(new SqliteTaskStore(current), new InMemoryCredentialStore(),
            backupService: CreateService(current));

        var comparison = await viewModel.DescribeRestoreAsync(file: snapshot);

        Assert.Contains("Backup file export.db: 0 tasks, 0 projects, 1 space.", comparison);
        Assert.Contains("File last modified:", comparison);
        Assert.Contains("Your data now: 1 task, 1 project, 1 space.", comparison);
        Assert.Contains("Changes made since the backup will be replaced", comparison);
        Assert.Equal(beforeCurrent, await File.ReadAllBytesAsync(current));
        Assert.Equal(beforeSnapshot, await File.ReadAllBytesAsync(snapshot));
    }

    [Fact]
    [Trait("Category", "WindowsSmoke")]
    public async Task Restore_creates_pre_restore_backup_and_replaces_database()
    {
        var currentPath = await CreateDatabaseAsync("current.db", taskId: "task_current");
        var restoreSourcePath = await CreateDatabaseAsync("restore-source.db", taskId: "task_restored");
        var service = CreateService(currentPath);

        await service.RestoreBackupAsync(restoreSourcePath);

        var restoredStore = new SqliteTaskStore(currentPath);
        await restoredStore.InitializeAsync();
        var backups = service.ListBackupInfo();

        Assert.Null(await restoredStore.GetTaskAsync("task_current"));
        Assert.NotNull(await restoredStore.GetTaskAsync("task_restored"));
        Assert.Single(backups, backup => backup.Reason == BackupReasons.PreRestore);
    }

    [Fact]
    public async Task Restore_refuses_pending_provider_writes_in_live_database()
    {
        var currentPath = await CreateDatabaseAsync("provider-queue-live.db", taskId: "task_current");
        var restorePointPath = await CreateDatabaseAsync("provider-queue-snapshot.db", taskId: "task_snapshot");
        var store = new SqliteTaskStore(currentPath);
        await store.QueueCompletionAsync(new PendingCompletion
        {
            Id = "queued-completion", TaskId = "task_current", Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote-current", Completed = true, CreatedAt = DateTimeOffset.UtcNow,
        });
        await store.QueueTaskDateUpdateAsync(new PendingTaskDateUpdate
        {
            Id = "queued-date", TaskId = "task_current", Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote-current", PlannedOn = new DateOnly(2030, 1, 2), CreatedAt = DateTimeOffset.UtcNow,
        });
        var service = CreateService(currentPath);

        var exception = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => service.RestoreBackupAsync(restorePointPath));

        Assert.Equal("pending_provider_writes", exception.Code);
        Assert.NotNull(await store.GetTaskAsync("task_current"));
        Assert.Equal(1, (await store.GetPendingProviderWriteSummaryAsync(IntegrationIds.Todoist)).Completions);
        Assert.Equal(1, (await store.GetPendingProviderWriteSummaryAsync(IntegrationIds.Todoist)).DateUpdates);
        Assert.Empty(service.ListBackupInfo());
    }

    [Fact]
    public async Task Restore_allows_gone_and_exhausted_provider_writes_after_active_intent_is_removed()
    {
        var currentPath = await CreateDatabaseAsync("provider-write-history-current.db", taskId: "task_current");
        var restorePointPath = await CreateDatabaseAsync("provider-write-history-snapshot.db", taskId: "task_snapshot");
        var store = new SqliteTaskStore(currentPath);
        var goneCompletion = new PendingCompletion
        {
            Id = "gone_completion",
            TaskId = "task_current",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "gone_provider_task",
            Completed = true,
        };
        await store.QueueCompletionAsync(goneCompletion);
        Assert.True(await store.TryDropPendingCompletionAsync(goneCompletion));

        var exhaustedDate = new PendingTaskDateUpdate
        {
            Id = "exhausted_date",
            TaskId = "task_current",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "exhausted_provider_task",
            PlannedOn = new DateOnly(2030, 1, 4),
            RetryCount = 4,
        };
        await store.QueueTaskDateUpdateAsync(exhaustedDate);
        Assert.True(await store.MovePendingTaskDateUpdateToFailedAsync(exhaustedDate, "Synthetic exhausted write.", DateTimeOffset.UtcNow));
        var service = CreateService(currentPath);

        await service.RestoreBackupAsync(restorePointPath);

        Assert.NotNull(await store.GetTaskAsync("task_snapshot"));
        Assert.Empty(await store.GetPendingCompletionsAsync(IntegrationIds.Todoist));
        Assert.Empty(await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.Todoist));
    }

    [Fact]
    public async Task Restore_refuses_pending_provider_writes_in_selected_snapshot()
    {
        var currentPath = await CreateDatabaseAsync("provider-queue-current.db", taskId: "task_current");
        var restorePointPath = await CreateDatabaseAsync("provider-queue-point.db", taskId: "task_snapshot");
        var snapshotStore = new SqliteTaskStore(restorePointPath);
        await snapshotStore.QueueTaskDateUpdateAsync(new PendingTaskDateUpdate
        {
            Id = "snapshot-date", TaskId = "task_snapshot", Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote-snapshot", PlannedOn = new DateOnly(2030, 1, 3), CreatedAt = DateTimeOffset.UtcNow,
        });
        var service = CreateService(currentPath);
        var currentStore = new SqliteTaskStore(currentPath);

        var exception = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => service.RestoreBackupAsync(restorePointPath));

        Assert.Equal("pending_provider_writes", exception.Code);
        Assert.NotNull(await currentStore.GetTaskAsync("task_current"));
        Assert.Null(await currentStore.GetTaskAsync("task_snapshot"));
        Assert.Equal(1, (await snapshotStore.GetPendingProviderWriteSummaryAsync(IntegrationIds.Todoist)).DateUpdates);
        Assert.Empty(service.ListBackupInfo());
    }

    [Fact]
    public async Task Restore_refuses_when_personal_cloud_is_connected()
    {
        var currentPath = await CreateDatabaseAsync("connected-cloud-current.db", taskId: "task_current");
        var restorePointPath = await CreateDatabaseAsync("connected-cloud-point.db", taskId: "task_snapshot");
        var service = CreateService(currentPath, personalCloudConnected: () => true);

        var exception = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => service.RestoreBackupAsync(restorePointPath));

        Assert.Equal("cloud_connected", exception.Code);
        Assert.Contains("rollback isn't supported with the cloud on yet", exception.Message, StringComparison.Ordinal);
        Assert.NotNull(await new SqliteTaskStore(currentPath).GetTaskAsync("task_current"));
        Assert.Empty(service.ListBackupInfo());
    }

    [Fact]
    public async Task Restore_after_disconnecting_ignores_stuck_requests_to_a_connected_app()
    {
        var currentPath = await CreateDatabaseAsync("stuck-provider-request.db");
        var store = new SqliteTaskStore(currentPath);
        await store.InitializeAsync();
        await store.UpsertTaskAsync(new TaskItem { Id = "stuck_request_task", Title = "Synthetic completed task", SpaceId = SpaceIds.Default });
        await using (var connection = new SqliteConnection($"Data Source={currentPath};Pooling=False"))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO personal_cloud_provider_commands(instance_id,task_id,requested_seq,command,state) VALUES
                  ('instance_stuck','stuck_request_task',7,'complete','pending_desktop'),('instance_stuck','stuck_request_other',8,'complete','rejected')
                """;
            await command.ExecuteNonQueryAsync();
        }
        var service = CreateService(currentPath);
        var restorePoint = await service.CreateBackupAsync();
        await store.UpsertTaskAsync(new TaskItem { Id = "added_after_backup", Title = "Synthetic later task", SpaceId = SpaceIds.Default });

        await service.RestoreBackupAsync(restorePoint);

        var restored = new SqliteTaskStore(currentPath);
        await restored.InitializeAsync();
        Assert.NotNull(await restored.GetTaskAsync("stuck_request_task"));
        Assert.Null(await restored.GetTaskAsync("added_after_backup"));
    }

    [Fact]
    public async Task Restore_refuses_live_pending_personal_cloud_intents_without_replacing_the_database()
    {
        const string instanceId = "instance_00000000000000000000000000000061";
        const string deviceId = "device_00000000000000000000000000000061";
        var currentPath = await CreateDatabaseAsync("live-pending-cloud.db");
        var store = new SqliteTaskStore(currentPath);
        await store.InitializeAsync();
        var service = CreateService(currentPath);
        var restorePoint = await service.CreateBackupAsync();
        var pending = await store.CreateTaskWithPersonalCloudIntentAsync(
            new TaskItem { Id = "live_pending_cloud_task", Title = "Unresolved live edit", SpaceId = SpaceIds.Default },
            instanceId, deviceId);
        var backupCount = service.ListBackupInfo().Count;

        var exception = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => service.RestoreBackupAsync(restorePoint));

        Assert.Equal("pending_intents", exception.Code);
        Assert.NotNull(await store.GetTaskAsync(pending.EntityId));
        Assert.Equal(pending, Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(instanceId, deviceId)));
        Assert.Equal(backupCount, service.ListBackupInfo().Count);
    }

    [Fact]
    public async Task Restore_refuses_pending_personal_cloud_intents_in_snapshot_without_replacing_live_database()
    {
        const string instanceId = "instance_00000000000000000000000000000062";
        const string deviceId = "device_00000000000000000000000000000062";
        var currentPath = await CreateDatabaseAsync("snapshot-pending-cloud.db");
        var store = new SqliteTaskStore(currentPath);
        await store.InitializeAsync();
        var pendingAtSnapshot = await store.CreateTaskWithPersonalCloudIntentAsync(
            new TaskItem { Id = "snapshot_pending_cloud_task", Title = "Snapshot edit", SpaceId = SpaceIds.Default },
            instanceId, deviceId);
        var service = CreateService(currentPath);
        var restorePoint = await service.CreateBackupAsync();
        await AcceptAsync(store, pendingAtSnapshot);
        var liveOnly = await store.CreateTaskWithPersonalCloudIntentAsync(
            new TaskItem { Id = "live_only_cloud_task", Title = "Accepted after snapshot", SpaceId = SpaceIds.Default },
            instanceId, deviceId);
        await AcceptAsync(store, liveOnly);
        var backupCount = service.ListBackupInfo().Count;

        var exception = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => service.RestoreBackupAsync(restorePoint));

        Assert.Equal("pending_intents", exception.Code);
        Assert.NotNull(await store.GetTaskAsync(liveOnly.EntityId));
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(instanceId, deviceId));
        Assert.Equal(backupCount, service.ListBackupInfo().Count);
    }

    [Fact]
    public async Task Restore_refuses_incomplete_personal_cloud_sync_without_replacing_live_database()
    {
        const string instanceId = "instance_00000000000000000000000000000063";
        const string deviceId = "device_00000000000000000000000000000063";
        var currentPath = await CreateDatabaseAsync("incomplete-cloud-sync.db", taskId: "task_live");
        var store = new SqliteTaskStore(currentPath);
        await store.InitializeAsync();
        await store.BeginPersonalCloudInitialSyncAsync(instanceId, deviceId);
        var service = CreateService(currentPath);
        var restorePoint = await CreateDatabaseAsync("local-only-restore-point.db", taskId: "task_restore");
        var backupCount = service.ListBackupInfo().Count;

        var exception = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => service.RestoreBackupAsync(restorePoint));

        Assert.Equal("pending_intents", exception.Code);
        Assert.NotNull(await store.GetTaskAsync("task_live"));
        Assert.Equal(PersonalCloudInitialSyncPhase.Preparing,
            (await store.GetPersonalCloudInitialSyncProgressAsync(instanceId, deviceId))!.Phase);
        Assert.Equal(backupCount, service.ListBackupInfo().Count);
    }

    [Fact]
    public async Task Restore_keeps_the_live_cloud_identity_when_the_snapshot_has_another()
    {
        var currentPath = await CreateDatabaseAsync("identity-current.db", taskId: "task_current_identity");
        var restorePoint = await CreateDatabaseAsync("identity-snapshot.db", taskId: "task_snapshot_identity");
        var currentStore = new SqliteTaskStore(currentPath);
        var snapshotStore = new SqliteTaskStore(restorePoint);
        await currentStore.InitializeAsync();
        await snapshotStore.InitializeAsync();
        await currentStore.BeginPersonalCloudInitialSyncAsync("instance_current", "device_current");
        await snapshotStore.BeginPersonalCloudInitialSyncAsync("instance_snapshot", "device_snapshot");
        await currentStore.SetPersonalCloudInitialSyncPhaseAsync("instance_current", "device_current", PersonalCloudInitialSyncPhase.Complete);
        await snapshotStore.SetPersonalCloudInitialSyncPhaseAsync("instance_snapshot", "device_snapshot", PersonalCloudInitialSyncPhase.Complete);
        var service = CreateService(currentPath);

        var result = await service.RestoreBackupAsync(restorePoint);

        Assert.True(result.DetachedFromPersonalCloud);
        Assert.Null(await currentStore.GetTaskAsync("task_current_identity"));
        Assert.NotNull(await currentStore.GetTaskAsync("task_snapshot_identity"));
        Assert.Null(await currentStore.GetPersonalCloudInitialSyncProgressAsync("instance_snapshot", "device_snapshot"));
        Assert.Equal(PersonalCloudInitialSyncPhase.Complete,
            (await currentStore.GetPersonalCloudInitialSyncProgressAsync("instance_current", "device_current"))!.Phase);
        Assert.Equal(BackupReasons.PreRestore, Assert.Single(service.ListBackupInfo()).Reason);
    }

    [Fact]
    public async Task Restore_accepts_cloud_and_local_snapshots_when_live_database_is_missing()
    {
        const string instanceId = "instance_00000000000000000000000000000065";
        const string deviceId = "device_00000000000000000000000000000065";
        var cloudSnapshot = await CreateDatabaseAsync("missing-live-cloud-snapshot.db", taskId: "cloud_snapshot_task");
        var cloudStore = new SqliteTaskStore(cloudSnapshot);
        await cloudStore.InitializeAsync();
        await cloudStore.BeginPersonalCloudInitialSyncAsync(instanceId, deviceId);
        await cloudStore.SetPersonalCloudInitialSyncPhaseAsync(instanceId, deviceId, PersonalCloudInitialSyncPhase.Complete);
        var missingCloudDatabase = Path.Combine(_directory, "missing-live-cloud.db");
        var cloudService = CreateService(missingCloudDatabase);

        Assert.NotNull((await cloudService.RestoreBackupAsync(cloudSnapshot)).Notice);

        var restoredCloudStore = new SqliteTaskStore(missingCloudDatabase);
        Assert.NotNull(await restoredCloudStore.GetTaskAsync("cloud_snapshot_task"));
        Assert.Null(await restoredCloudStore.GetPersonalCloudInitialSyncProgressAsync(instanceId, deviceId));

        var localSnapshot = await CreateDatabaseAsync("missing-live-local-snapshot.db", taskId: "local_snapshot_task");
        var missingLocalDatabase = Path.Combine(_directory, "missing-live-local.db");
        Assert.Null((await CreateService(missingLocalDatabase).RestoreBackupAsync(localSnapshot)).Notice);

        Assert.True(File.Exists(missingLocalDatabase));
        Assert.NotNull(await new SqliteTaskStore(missingLocalDatabase).GetTaskAsync("local_snapshot_task"));
    }

    [Fact]
    public async Task Restore_preserves_quiescent_cloud_high_water_across_repeated_restores()
    {
        const string instanceId = "instance_00000000000000000000000000000064";
        const string deviceId = "device_00000000000000000000000000000064";
        var currentPath = await CreateDatabaseAsync("sequence-current.db", taskId: "local_before_restore");
        var store = new SqliteTaskStore(currentPath);
        await store.InitializeAsync();
        await store.BeginPersonalCloudInitialSyncAsync(instanceId, deviceId);
        Assert.Equal(1, await store.AdvancePersonalCloudInitialReportSequenceAsync(instanceId, deviceId));
        var first = await store.CreateTaskWithPersonalCloudIntentAsync(
            new TaskItem { Id = "sequence_before_restore", Title = "Before restore", SpaceId = SpaceIds.Default },
            instanceId, deviceId);
        await AcceptAsync(store, first);
        await store.SetPersonalCloudInitialSyncPhaseAsync(instanceId, deviceId, PersonalCloudInitialSyncPhase.Complete);

        var service = CreateService(currentPath);
        var restorePoint = await service.CreateBackupAsync();
        var second = await store.CreateTaskWithPersonalCloudIntentAsync(
            new TaskItem { Id = "sequence_after_backup", Title = "Accepted after backup", SpaceId = SpaceIds.Default },
            instanceId, deviceId);
        await AcceptAsync(store, second);
        Assert.Equal(2, await store.AdvancePersonalCloudInitialReportSequenceAsync(instanceId, deviceId));

        await service.RestoreBackupAsync(restorePoint);

        var restoredStore = new SqliteTaskStore(currentPath);
        await restoredStore.InitializeAsync();
        Assert.NotNull(await restoredStore.GetTaskAsync("local_before_restore"));
        Assert.Null(await restoredStore.GetTaskAsync("sequence_after_backup"));
        var next = await restoredStore.CreateTaskWithPersonalCloudIntentAsync(
            new TaskItem { Id = "sequence_after_first_restore", Title = "After first restore", SpaceId = SpaceIds.Default },
            instanceId, deviceId);
        Assert.Equal(second.DeviceSequence + 1, next.DeviceSequence);
        Assert.Equal(3, await restoredStore.AdvancePersonalCloudInitialReportSequenceAsync(instanceId, deviceId));
        await AcceptAsync(restoredStore, next);

        await service.RestoreBackupAsync(restorePoint);

        var afterRepeatedRestore = new SqliteTaskStore(currentPath);
        var following = await afterRepeatedRestore.CreateTaskWithPersonalCloudIntentAsync(
            new TaskItem { Id = "sequence_after_second_restore", Title = "After second restore", SpaceId = SpaceIds.Default },
            instanceId, deviceId);
        Assert.Equal(next.DeviceSequence + 1, following.DeviceSequence);
        Assert.Equal(4, await afterRepeatedRestore.AdvancePersonalCloudInitialReportSequenceAsync(instanceId, deviceId));
    }

    private static async Task AcceptAsync(SqliteTaskStore store, PersonalCloudK1OutboxEntry entry)
    {
        using var document = JsonDocument.Parse(entry.CanonicalJson);
        var baseVersion = document.RootElement.GetProperty("baseEntityVersion");
        await store.AcknowledgePersonalCloudMutationAsync(entry.InstanceId, entry.DeviceId, PersonalCloudK0Codec.Serialize(new K0MutationReceipt
        {
            ProtocolVersion = 1,
            Product = "tasks",
            MutationId = entry.MutationId,
            EntityId = entry.EntityId,
            Outcome = "accepted",
            EntityVersion = baseVersion.ValueKind == JsonValueKind.Null ? 1 : baseVersion.GetInt64() + 1,
            ChangeSeq = entry.DeviceSequence,
            ServerAcceptedAt = "2026-11-28T12:00:00.000Z",
        }));
    }

    [Fact]
    public async Task Restore_holds_the_configured_database_replacement_lease()
    {
        var currentPath = await CreateDatabaseAsync("leased-current.db", taskId: "task_current");
        var restoreSourcePath = await CreateDatabaseAsync("leased-source.db", taskId: "task_restored");
        var lease = new TrackingDisposable();
        var service = new BackupService(
            currentPath,
            Path.Combine(_directory, "leased-backups"),
            context: new BackupContext("test.identity", "test", "1.2.3.4"),
            databaseReplacementLeaseFactory: () => lease);

        await service.RestoreBackupAsync(restoreSourcePath);

        Assert.True(lease.WasDisposed);
        Assert.NotNull(await new SqliteTaskStore(currentPath).GetTaskAsync("task_restored"));
    }

    [Fact]
    public async Task Restore_does_not_prune_selected_backup_before_copying_it()
    {
        var currentPath = await CreateDatabaseAsync("current-prune.db", taskId: "task_current");
        var restoreSourcePath = await CreateDatabaseAsync("restore-prune-source.db", taskId: "task_restored");
        var backupDirectory = Path.Combine(_directory, "restore-prune-backups");
        var permissiveService = CreateService(
            restoreSourcePath,
            backupDirectory,
            new BackupRetentionPolicy(DailyBackups: 10, WeeklyBackups: 0, MonthlyBackups: 0, EventBackups: 10));
        var selectedBackup = await permissiveService.CreateBackupAsync(BackupReasons.Manual);
        await permissiveService.CreateBackupAsync(BackupReasons.Manual);
        await permissiveService.CreateBackupAsync(BackupReasons.PreImport);
        var restoringService = CreateService(
            currentPath,
            backupDirectory,
            new BackupRetentionPolicy(DailyBackups: 0, WeeklyBackups: 0, MonthlyBackups: 0, EventBackups: 1));

        await restoringService.RestoreBackupAsync(selectedBackup);

        var restoredStore = new SqliteTaskStore(currentPath);
        await restoredStore.InitializeAsync();
        Assert.True(File.Exists(selectedBackup));
        Assert.NotNull(await restoredStore.GetTaskAsync("task_restored"));
    }

    [Fact]
    public async Task Restore_recovers_hot_rollback_journal_before_read_only_preflight()
    {
        var templatePath = await CreateDatabaseAsync("hot-journal-template.db", taskId: "task_current");
        var restoreSourcePath = await CreateDatabaseAsync("hot-journal-restore.db", taskId: "task_restored");
        var livePath = Path.Combine(_directory, "hot-journal-live.db");
        var pristinePath = Path.Combine(_directory, "hot-journal-pristine.db");
        var templateStore = new SqliteTaskStore(templatePath);
        for (var index = 0; index < 128; index++)
            await templateStore.UpsertTaskAsync(new TaskItem { Id = $"task_{index:D3}", Title = $"Task {index}" });
        SqliteConnection.ClearAllPools();
        File.Copy(templatePath, pristinePath);
        var journalPath = $"{templatePath}-journal";
        var pageSize = 0;
        uint databasePageCount = 0;
        await using (var writer = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = templatePath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ToString()))
        {
            await writer.OpenAsync();
            async Task ExecuteAsync(string sql)
            {
                await using var command = writer.CreateCommand();
                command.CommandText = sql;
                await command.ExecuteNonQueryAsync();
            }

            async Task<int> ReadIntegerAsync(string sql)
            {
                await using var command = writer.CreateCommand();
                command.CommandText = sql;
                return Convert.ToInt32(await command.ExecuteScalarAsync());
            }

            await ExecuteAsync("PRAGMA journal_mode=PERSIST");
            await ExecuteAsync("PRAGMA synchronous=FULL");
            await ExecuteAsync("PRAGMA cache_spill=OFF");
            pageSize = await ReadIntegerAsync("PRAGMA page_size");
            databasePageCount = checked((uint)await ReadIntegerAsync("PRAGMA page_count"));
            await ExecuteAsync("BEGIN EXCLUSIVE");
            for (var index = 0; index < 128; index++)
                await ExecuteAsync($"UPDATE tasks SET title='Uncommitted {index}' WHERE id='task_{index:D3}'");
            await ExecuteAsync("COMMIT");
            await writer.CloseAsync();
        }

        Assert.False(File.ReadAllBytes(templatePath).SequenceEqual(File.ReadAllBytes(pristinePath)));
        Assert.True(File.Exists(journalPath));
        Assert.True(new FileInfo(journalPath).Length > 0);
        File.Copy(templatePath, livePath);
        File.Copy(journalPath, $"{livePath}-journal");
        MarkPersistedRollbackJournalHot($"{livePath}-journal", databasePageCount, pageSize);

        var readOnlyFailure = await Record.ExceptionAsync(async () =>
        {
            await using var readOnly = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = livePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString());
            await readOnly.OpenAsync();
            await using var command = readOnly.CreateCommand();
            command.CommandText = "PRAGMA user_version";
            await command.ExecuteScalarAsync();
        });
        Assert.IsType<SqliteException>(readOnlyFailure);

        var recoveryCheckPath = Path.Combine(_directory, "hot-journal-recovery-check.db");
        File.Copy(livePath, recoveryCheckPath);
        File.Copy($"{livePath}-journal", $"{recoveryCheckPath}-journal");
        await using (var recoveryCheck = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = recoveryCheckPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ToString()))
        {
            await recoveryCheck.OpenAsync();
            await using var command = recoveryCheck.CreateCommand();
            command.CommandText = "SELECT title FROM tasks WHERE id='task_000'";
            Assert.Equal("Task 0", await command.ExecuteScalarAsync());
        }

        await CreateService(livePath).RestoreBackupAsync(restoreSourcePath);

        Assert.False(File.Exists($"{livePath}-journal"));
        var restoredStore = new SqliteTaskStore(livePath);
        await restoredStore.InitializeAsync();
        Assert.NotNull(await restoredStore.GetTaskAsync("task_restored"));
    }

    [Fact]
    public async Task FindLatestRestorableBackup_returns_candidate_for_fresh_database()
    {
        var backupSourcePath = await CreateDatabaseAsync("backup-source.db", taskId: "task_backup");
        var freshPath = await CreateDatabaseAsync("fresh.db");
        var backupDirectory = Path.Combine(_directory, "fresh-backups");
        await CreateService(backupSourcePath, backupDirectory).CreateBackupAsync(BackupReasons.Daily);
        var service = CreateService(freshPath, backupDirectory);

        var isFresh = await service.IsCurrentDatabaseFreshAsync();
        var candidate = await service.FindLatestRestorableBackupAsync();

        Assert.True(isFresh);
        Assert.NotNull(candidate);
        Assert.Equal(BackupReasons.Daily, candidate.Reason);
    }

    [Fact]
    public async Task FindLatestRestorableBackup_offers_cloud_snapshot_when_live_database_is_missing()
    {
        const string instanceId = "instance_00000000000000000000000000000066";
        const string deviceId = "device_00000000000000000000000000000066";
        var backupDirectory = Path.Combine(_directory, "missing-live-discovery-backups");
        var localPath = await CreateDatabaseAsync("discovery-local.db", taskId: "local_snapshot_task");
        await CreateService(localPath, backupDirectory).CreateBackupAsync(BackupReasons.Manual);
        await Task.Delay(25);
        var cloudPath = await CreateDatabaseAsync("discovery-cloud.db", taskId: "cloud_snapshot_task");
        var cloudStore = new SqliteTaskStore(cloudPath);
        await cloudStore.InitializeAsync();
        await cloudStore.BeginPersonalCloudInitialSyncAsync(instanceId, deviceId);
        await cloudStore.SetPersonalCloudInitialSyncPhaseAsync(instanceId, deviceId, PersonalCloudInitialSyncPhase.Complete);
        var cloudSnapshot = await CreateService(cloudPath, backupDirectory).CreateBackupAsync(BackupReasons.Manual);
        var missingDatabasePath = Path.Combine(_directory, "discovery-live-missing.db");
        var service = CreateService(missingDatabasePath, backupDirectory);

        Assert.Equal(cloudSnapshot, service.ListBackupInfo()[0].Path);
        var candidate = await service.FindLatestRestorableBackupAsync();

        Assert.Equal(cloudSnapshot, candidate?.Path);
        Assert.False(File.Exists(missingDatabasePath));
    }

    [Fact]
    public async Task FindLatestRestorableBackup_skips_snapshot_with_pending_provider_writes_when_live_database_exists()
    {
        var livePath = await CreateDatabaseAsync("discovery-live-empty.db");
        var snapshotPath = await CreateDatabaseAsync("discovery-snapshot-pending.db", taskId: "task_snapshot");
        var snapshotStore = new SqliteTaskStore(snapshotPath);
        await snapshotStore.QueueTaskDateUpdateAsync(new PendingTaskDateUpdate
        {
            Id = "snapshot-date", TaskId = "task_snapshot", Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote-snapshot", PlannedOn = new DateOnly(2030, 1, 3), CreatedAt = DateTimeOffset.UtcNow,
        });
        var backupDirectory = Path.Combine(_directory, "existing-live-discovery-backups");
        await CreateService(snapshotPath, backupDirectory).CreateBackupAsync(BackupReasons.Manual);

        var candidate = await CreateService(livePath, backupDirectory).FindLatestRestorableBackupAsync();

        Assert.Null(candidate);
        Assert.True(File.Exists(livePath));
    }

    [Fact]
    public async Task ShouldCreatePreMigrationBackup_detects_older_database_with_user_tables()
    {
        var databasePath = await CreateDatabaseAsync("older-schema.db", taskId: "task_old");
        await SetUserVersionAsync(databasePath, SqliteTaskStore.CurrentSchemaVersion - 1);
        var service = CreateService(databasePath);

        var shouldCreateBackup = await service.ShouldCreatePreMigrationBackupAsync(SqliteTaskStore.CurrentSchemaVersion);

        Assert.True(shouldCreateBackup);
    }

    [Fact]
    public async Task Restore_rejects_corrupt_database()
    {
        var databasePath = await CreateDatabaseAsync("valid.db", taskId: "task_1");
        var corruptPath = Path.Combine(_directory, "corrupt.db");
        await File.WriteAllTextAsync(corruptPath, "not sqlite");
        var service = CreateService(databasePath);

        await Assert.ThrowsAsync<InvalidDataException>(() => service.RestoreBackupAsync(corruptPath));
    }

    [Fact]
    public async Task List_export_and_delete_backups()
    {
        var databasePath = await CreateDatabaseAsync("export.db", taskId: "task_1");
        var service = CreateService(databasePath);

        var backupPath = await service.CreateBackupAsync(BackupReasons.Manual);
        var secondBackupPath = await service.CreateBackupAsync(BackupReasons.Manual);
        var backups = service.ListBackupInfo();

        Assert.Equal(2, backups.Count);
        var backup = backups.Single(info => info.Path == backupPath);
        Assert.Equal(backupPath, backup.Path);
        Assert.NotEmpty(backup.DisplayName);
        Assert.NotEqual(backupPath, secondBackupPath);

        var exportedPath = Path.Combine(_directory, "exported.db");
        await service.ExportBackupAsync(backup.Path, exportedPath);
        Assert.True(File.Exists(exportedPath));

        await service.DeleteBackupAsync(backup.Path);
        Assert.DoesNotContain(service.ListBackupInfo(), info => info.Path == backup.Path);
        Assert.Contains(service.ListBackupInfo(), info => info.Path == secondBackupPath);
        Assert.False(File.Exists($"{backup.Path}.json"));
    }

    [Fact]
    public async Task Restore_succeeds_and_desktop_refreshes_when_retention_delete_fails()
    {
        var currentPath = await CreateDatabaseAsync("retention-failure-current.db", taskId: "task_current");
        var sourcePath = await CreateDatabaseAsync("retention-failure-source.db", taskId: "task_restored");
        var backupDirectory = Path.Combine(_directory, "retention-failure-points");
        await CreateService(currentPath, backupDirectory,
            new BackupRetentionPolicy(0, 0, 0, 1)).CreateBackupAsync(BackupReasons.Manual);

        var diagnostics = new List<string>();
        var restoreService = new BackupService(
            currentPath,
            backupDirectory,
            new BackupRetentionPolicy(0, 0, 0, 0, SafetyBackups: 10),
            retentionDeleteFile: _ => throw new UnauthorizedAccessException("synthetic deletion failure"),
            retentionCleanupDiagnostic: diagnostics.Add);
        var store = new SqliteTaskStore(currentPath);
        await store.InitializeAsync();
        var preferences = new DesktopPreferencesStore(Path.Combine(_directory, "retention-failure-settings.json"));
        await preferences.SaveAsync(new() { AutomaticRestorePointsEnabled = false, ShowGetStarted = false });
        var viewModel = new MainWindowViewModel(
            store,
            new InMemoryCredentialStore(),
            preferencesStore: preferences,
            backupService: restoreService);
        await viewModel.InitializeAsync();

        Assert.True(await viewModel.RestoreDatabaseAsync(sourcePath));
        Assert.Contains(viewModel.Tasks, item => item.Task.Id == "task_restored");
        Assert.DoesNotContain(viewModel.Tasks, item => item.Task.Id == "task_current");
        Assert.Contains(diagnostics, message => message.Contains("retention", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("Database restored", viewModel.StatusMessage, StringComparison.Ordinal);
        Assert.Null(viewModel.LastRestore!.Notice);
        Assert.False(viewModel.IsStatusMessagePersistent);

        // A backup from a computer that used Personal Cloud also says what to reconnect.
        var cloudPath = await CreateDatabaseAsync("retention-failure-cloud.db", taskId: "task_from_cloud");
        await new SqliteTaskStore(cloudPath).BeginPersonalCloudInitialSyncAsync("instance_example", "device_example");
        Assert.True(await viewModel.RestoreDatabaseAsync(cloudPath));
        Assert.Contains("connect Personal Cloud in Settings", viewModel.LastRestore!.Notice, StringComparison.Ordinal);
        Assert.Contains(viewModel.LastRestore!.Notice!, viewModel.StatusMessage, StringComparison.Ordinal);
        Assert.True(viewModel.IsStatusMessagePersistent);
        viewModel.DismissStatusMessage();
        Assert.Empty(viewModel.StatusMessage);
    }

    [Fact]
    public async Task Pre_pairing_copy_is_saved_and_checked_only_when_there_are_tasks()
    {
        var fresh = await CreateDatabaseAsync("pre-pairing-fresh.db");
        Assert.Null(await CreateService(fresh, Path.Combine(_directory, "pre-pairing-fresh")).CreatePrePairingBackupAsync());

        var used = await CreateDatabaseAsync("pre-pairing-used.db", taskId: "task_before_pairing");
        var service = CreateService(used, Path.Combine(_directory, "pre-pairing-used"));
        var path = await service.CreatePrePairingBackupAsync();

        var copy = Assert.Single(service.ListBackupInfo());
        Assert.Equal(path, copy.Path);
        Assert.Equal(BackupReasons.PrePairing, copy.Reason);
        Assert.Equal(BackupIntegrityStatuses.Valid, copy.IntegrityStatus);
        Assert.Equal(1, copy.TaskCount);
        Assert.Equal("Before connecting", RestoreBackupRow.From(copy, "1.0.0", DateTimeOffset.Now).Reason);
    }

    [Fact]
    public async Task Copy_before_replacing_tasks_is_saved_even_for_a_database_that_looks_fresh()
    {
        var freshPath = await CreateDatabaseAsync("pre-replace-fresh.db");
        var service = CreateService(freshPath, Path.Combine(_directory, "pre-replace-fresh"));
        Assert.True(await service.IsCurrentDatabaseFreshAsync());

        var copy = await service.CreatePreReplaceBackupAsync();

        Assert.Equal(copy, Assert.Single(service.ListBackupInfo()).Path);
    }

    [Fact]
    public async Task Copy_before_replacing_tasks_is_labelled_and_never_pruned()
    {
        var databasePath = await CreateDatabaseAsync("pre-replace-retention.db", taskId: "task_pre_replace_retention");
        var service = CreateService(databasePath, Path.Combine(_directory, "pre-replace-retention"),
            new BackupRetentionPolicy(DailyBackups: 1, WeeklyBackups: 0, MonthlyBackups: 0, EventBackups: 1, SafetyBackups: 1));
        var copy = await service.CreatePreReplaceBackupAsync();
        var info = Assert.Single(service.ListBackupInfo());
        Assert.Equal(BackupReasons.PreReplace, info.Reason);
        Assert.Equal(BackupIntegrityStatuses.Valid, info.IntegrityStatus);
        Assert.Equal("Before replacing tasks", RestoreBackupRow.From(info, "1.0.0", DateTimeOffset.Now).Reason);
        for (var index = 0; index < 3; index++)
        {
            await service.CreateBackupAsync(BackupReasons.Manual);
            await Task.Delay(5);
        }

        Assert.Contains(service.ListBackupInfo(), backup => backup.Path == copy);
    }

    [Fact]
    public async Task Pre_pairing_copy_is_never_pruned()
    {
        var databasePath = await CreateDatabaseAsync("pre-pairing-retention.db", taskId: "task_pre_pairing_retention");
        var service = CreateService(databasePath, Path.Combine(_directory, "pre-pairing-retention"),
            new BackupRetentionPolicy(DailyBackups: 1, WeeklyBackups: 0, MonthlyBackups: 0, EventBackups: 1, SafetyBackups: 1));
        var copy = (await service.CreatePrePairingBackupAsync())!;
        foreach (var reason in new[] { BackupReasons.Daily, BackupReasons.Manual, BackupReasons.PreRestore, BackupReasons.PreImport })
            for (var index = 0; index < 3; index++)
            {
                await service.CreateBackupAsync(reason);
                await Task.Delay(5);
            }

        var backups = service.ListBackupInfo();
        Assert.Contains(backups, backup => backup.Path == copy);
        Assert.Single(backups, backup => backup.Reason == BackupReasons.Manual);
    }

    [Fact]
    public async Task Pre_pairing_copy_restores_after_pairing_and_disconnecting()
    {
        var databasePath = await CreateDatabaseAsync("pre-pairing-restore.db", taskId: "task_only_before_pairing");
        var service = CreateService(databasePath, Path.Combine(_directory, "pre-pairing-restore"));
        var copy = (await service.CreatePrePairingBackupAsync())!;

        var store = new SqliteTaskStore(databasePath);
        await store.InitializeAsync();
        await store.DeleteTaskAsync("task_only_before_pairing");
        await store.UpsertTaskAsync(new TaskItem { Id = "task_from_the_cloud", Title = "Synthetic cloud task", SpaceId = SpaceIds.Default });
        await store.BeginPersonalCloudInitialSyncAsync("instance_paired", "device_paired");
        await store.SetPersonalCloudInitialSyncPhaseAsync("instance_paired", "device_paired", PersonalCloudInitialSyncPhase.Complete);

        await service.RestoreBackupAsync(copy);

        Assert.NotNull(await store.GetTaskAsync("task_only_before_pairing"));
        Assert.Null(await store.GetTaskAsync("task_from_the_cloud"));
        Assert.Contains(service.ListBackupInfo(), backup => backup.Path == copy);
    }

    private BackupService CreateService(
        string databasePath,
        string? backupDirectory = null,
        BackupRetentionPolicy? retentionPolicy = null,
        Func<bool>? personalCloudConnected = null) =>
        new(
            databasePath,
            backupDirectory ?? Path.Combine(_directory, "backups"),
            retentionPolicy,
            new BackupContext("test.identity", "test", "1.2.3.4"),
            personalCloudConnected: personalCloudConnected);

    private sealed class TrackingDisposable : IDisposable
    {
        public bool WasDisposed { get; private set; }
        public void Dispose() => WasDisposed = true;
    }

    private async Task<string> CreateDatabaseAsync(string fileName, string? taskId = null, string? projectId = null)
    {
        Directory.CreateDirectory(_directory);
        var databasePath = Path.Combine(_directory, fileName);
        var store = new SqliteTaskStore(databasePath);
        await store.InitializeAsync();
        if (projectId is not null)
        {
            await store.UpsertProjectAsync(new ProjectItem
            {
                Id = projectId,
                Name = "Backed up project",
            });
        }

        if (taskId is not null)
        {
            await store.UpsertTaskAsync(new TaskItem
            {
                Id = taskId,
                Title = "Backed up task",
                ProjectId = projectId,
            });
        }

        SqliteConnection.ClearAllPools();
        return databasePath;
    }

    private static void MarkPersistedRollbackJournalHot(string journalPath, uint databasePageCount, int pageSize)
    {
        const uint checksumNonce = 0x4f5a4154;
        var journal = File.ReadAllBytes(journalPath);
        var recordSize = pageSize + sizeof(uint) * 2;
        var (recordStart, recordCount) = FindPersistedJournalRecords(journal, databasePageCount, pageSize, recordSize);

        for (var index = 0; index < recordCount; index++)
        {
            var recordOffset = recordStart + index * recordSize;
            var pageOffset = recordOffset + sizeof(uint);
            var checksum = checksumNonce;
            for (var offset = pageSize - 200; offset > 0; offset -= 200)
                checksum = unchecked(checksum + journal[pageOffset + offset]);
            BinaryPrimitives.WriteUInt32BigEndian(journal.AsSpan(pageOffset + pageSize, sizeof(uint)), checksum);
        }

        var header = journal.AsSpan(0, recordStart);
        header.Clear();
        new byte[] { 0xd9, 0xd5, 0x05, 0xf9, 0x20, 0xa1, 0x63, 0xd7 }.AsSpan().CopyTo(header);
        BinaryPrimitives.WriteUInt32BigEndian(header.Slice(8, sizeof(uint)), checked((uint)recordCount));
        BinaryPrimitives.WriteUInt32BigEndian(header.Slice(12, sizeof(uint)), checksumNonce);
        BinaryPrimitives.WriteUInt32BigEndian(header.Slice(16, sizeof(uint)), databasePageCount);
        BinaryPrimitives.WriteUInt32BigEndian(header.Slice(20, sizeof(uint)), checked((uint)recordStart));
        BinaryPrimitives.WriteUInt32BigEndian(header.Slice(24, sizeof(uint)), checked((uint)pageSize));
        File.WriteAllBytes(journalPath, journal);
    }

    private static (int RecordStart, int RecordCount) FindPersistedJournalRecords(
        byte[] journal,
        uint databasePageCount,
        int pageSize,
        int recordSize)
    {
        var candidates = new List<(int RecordStart, int RecordCount)>();
        for (var recordStart = 512; recordStart <= journal.Length - recordSize; recordStart += 512)
        {
            if (journal.AsSpan(0, recordStart).IndexOfAnyExcept((byte)0) >= 0)
                continue;

            uint? nonce = null;
            var recordCount = 0;
            for (var offset = recordStart; offset + recordSize <= journal.Length; offset += recordSize)
            {
                var pageNumber = BinaryPrimitives.ReadUInt32BigEndian(journal.AsSpan(offset, sizeof(uint)));
                if (pageNumber == 0 || pageNumber > databasePageCount)
                    break;

                var pageOffset = offset + sizeof(uint);
                var checksum = BinaryPrimitives.ReadUInt32BigEndian(journal.AsSpan(pageOffset + pageSize, sizeof(uint)));
                var pageChecksum = 0u;
                for (var index = pageSize - 200; index > 0; index -= 200)
                    pageChecksum = unchecked(pageChecksum + journal[pageOffset + index]);
                var recordNonce = unchecked(checksum - pageChecksum);
                if (nonce is not null && nonce.Value != recordNonce)
                    break;
                nonce = recordNonce;
                recordCount++;
            }

            if (recordCount > 0)
                candidates.Add((recordStart, recordCount));
        }

        Assert.True(candidates.Count == 1, $"Expected one journal record start, found {candidates.Count}.");
        return candidates[0];
    }

    private static async Task SetUserVersionAsync(string databasePath, int userVersion)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA user_version = {userVersion}";
        await command.ExecuteNonQueryAsync();
        SqliteConnection.ClearAllPools();
    }

    public void Dispose()
    {
        TestDirectory.Delete(_directory);
    }
}
