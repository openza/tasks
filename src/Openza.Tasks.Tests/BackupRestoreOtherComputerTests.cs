using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Core.Services;
using Openza.Tasks.Application.Sync;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Sync;

namespace Openza.Tasks.Tests;

/// <summary>Restoring a backup made on a computer that used Personal Cloud (issue 253).</summary>
public sealed class BackupRestoreOtherComputerTests : IDisposable
{
    private const string OldInstance = "instance_old_computer_example";
    private const string OldDevice = "device_old_computer_example";
    private const string NewDevice = "device_new_computer_example";
    private const string ThirdDevice = "device_third_computer_example";
    private const string OtherInstance = "instance_other_example";
    private const string OtherDevice = "device_other_example";
    private const string Stamp = "2026-10-13T00:00:00.000Z";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "openza-restore-other-computer", Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("fresh")]
    [InlineData("missing")]
    [InlineData("other-identity")]
    public async Task Backup_from_a_personal_cloud_computer_restores_without_its_cloud_identity(string live)
    {
        var backup = await CreateOldComputerBackupAsync();
        var backupHash = Hash(backup);
        var livePath = Path.Combine(_directory, "live.db");
        if (live != "missing")
        {
            var liveStore = await CreateStoreAsync("live.db", "live_task");
            if (live == "other-identity") await CompleteInitialSyncAsync(liveStore, OtherInstance, OtherDevice);
        }
        var service = CreateService(livePath);

        var result = await service.RestoreBackupAsync(backup);

        Assert.Equal(new RestoreResult(true, SafetyPointCreated: live != "missing"), result);
        Assert.DoesNotContain("never reached", result.Notice, StringComparison.Ordinal);
        Assert.DoesNotContain("reconnect", result.Notice, StringComparison.Ordinal);
        var restored = new SqliteTaskStore(livePath);
        await restored.InitializeAsync();
        Assert.Equal("Replicated", (await restored.GetTaskAsync("task_replicated"))!.Title);
        Assert.Equal("project_test", (await restored.GetTaskAsync("task_replicated"))!.ProjectId);
        Assert.Null(await restored.GetTaskAsync("live_task"));
        await AssertNoOldComputerStateAsync(livePath);
        Assert.Equal(live == "other-identity" ? 1 : 0, await CountAsync(livePath, "personal_cloud_initial_sync"));
        Assert.Equal(backupHash, Hash(backup));

        // The previous data stays available, and restoring again still works.
        var safety = service.ListBackupInfo().Where(item => item.Reason == BackupReasons.PreRestore).ToList();
        Assert.Equal(live == "missing" ? 0 : 1, safety.Count);
        await service.RestoreBackupAsync(backup);
        if (live != "missing")
        {
            await service.RestoreBackupAsync(safety[0].Path);
            Assert.NotNull(await restored.GetTaskAsync("live_task"));
            Assert.Null(await restored.GetTaskAsync("task_replicated"));
        }
        AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task Unsent_changes_conflicts_and_provider_commands_are_not_replayed()
    {
        var store = await CreateOldComputerStoreAsync();
        await store.CreateTaskWithPersonalCloudIntentAsync(
            new TaskItem { Id = "task_unsent", Title = "Never sent", SpaceId = SpaceIds.Default }, OldInstance, OldDevice);
        await store.DeleteTaskWithPersonalCloudIntentAsync("task_deleted_later", DateTimeOffset.UtcNow, 1, OldInstance, OldDevice);
        await store.SetIntegrationConfiguredAsync(IntegrationIds.Todoist, true);
        await store.SetPersonalCloudInitialSyncPhaseAsync(OldInstance, OldDevice, PersonalCloudInitialSyncPhase.Blocked);
        await ExecuteAsync(store.DatabasePath, $$"""
            INSERT INTO personal_cloud_task_conflicts(mutation_id,instance_id,device_id,entity_id,device_sequence,canonical_json)
              VALUES('mutation_conflict','{{OldInstance}}','{{OldDevice}}','task_replicated',90,'{}');
            INSERT INTO personal_cloud_provider_commands(instance_id,task_id,requested_seq,command,state)
              VALUES('{{OldInstance}}','task_replicated',1,'complete','pending_desktop');
            """);
        SqliteConnection.ClearAllPools();
        var live = await CreateStoreAsync("live.db", "live_task");

        var result = await CreateService(live.DatabasePath).RestoreBackupAsync(store.DatabasePath);

        Assert.Equal(new RestoreResult(true, 2, 1, "Todoist", true), result);
        Assert.Contains("2 items had changes that never reached the cloud", result.Notice, StringComparison.Ordinal);
        Assert.Contains("1 deletion never reached the cloud", result.Notice, StringComparison.Ordinal);
        Assert.Contains("reconnect Todoist", result.Notice, StringComparison.Ordinal);
        Assert.Null(await live.GetTaskAsync("task_deleted_later"));
        Assert.NotNull(await live.GetTaskAsync("task_unsent"));
        Assert.NotNull(await live.GetTaskAsync("task_replicated"));
        await AssertNoOldComputerStateAsync(live.DatabasePath);
    }

    [Fact]
    public async Task Pairing_after_restore_uses_the_new_device_without_duplicates_or_deleted_tasks_returning()
    {
        var store = await CreateOldComputerStoreAsync();
        await store.CreateTaskWithPersonalCloudIntentAsync(
            new TaskItem { Id = "task_unsent", Title = "Never sent", SpaceId = "space_test" }, OldInstance, OldDevice);
        SqliteConnection.ClearAllPools();
        var live = await CreateStoreAsync("live.db", null);
        await CreateService(live.DatabasePath).RestoreBackupAsync(store.DatabasePath);

        // Since the backup, the cloud renamed one task and deleted the other.
        var cloud = new Cloud(CloudTask("task_replicated", "Renamed in the cloud", 5));
        var sync = await PairAndSyncAsync(live, cloud);

        Assert.Null(sync.BlockedCode);
        Assert.Equal("Renamed in the cloud", (await live.GetTaskAsync("task_replicated"))!.Title);
        Assert.Null(await live.GetTaskAsync("task_deleted_later"));
        Assert.NotNull(await live.GetTaskAsync("task_unsent"));
        Assert.NotEmpty(cloud.Mutations);
        Assert.All(cloud.Mutations, mutation => Assert.Equal(NewDevice, mutation.GetProperty("deviceId").GetString()));
        var ids = cloud.Mutations.Select(mutation => mutation.GetProperty("entityId").GetString()).ToList();
        Assert.Contains("task_unsent", ids);
        Assert.DoesNotContain("task_replicated", ids);
        Assert.DoesNotContain("task_deleted_later", ids);
        Assert.Equal(1, cloud.Mutations.Count(mutation => mutation.GetProperty("deviceSequence").GetInt64() == 1));
    }

    [Fact]
    public async Task Backup_that_cannot_be_opened_as_openza_data_leaves_live_data_untouched()
    {
        var live = await CreateStoreAsync("live.db", "live_task");
        var broken = Path.Combine(_directory, "broken.db");
        // A healthy SQLite file, but not one the app can use.
        await ExecuteAsync(broken, "CREATE TABLE tasks(unexpected TEXT); PRAGMA user_version=1;");
        SqliteConnection.ClearAllPools();
        var before = Hash(live.DatabasePath);
        var service = CreateService(live.DatabasePath);

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => service.RestoreBackupAsync(broken));

        Assert.Contains("Your current data was not changed", exception.Message, StringComparison.Ordinal);
        Assert.Equal(before, Hash(live.DatabasePath));
        Assert.NotNull(await live.GetTaskAsync("live_task"));
        AssertNoTemporaryFiles();
    }

    [Theory]
    [InlineData(RestoreStage.CreatingSafetyPoint)]
    [InlineData(RestoreStage.Replacing)]
    public async Task Cancelled_restore_leaves_live_data_and_restore_points_untouched(RestoreStage stage)
    {
        var backup = await CreateOldComputerBackupAsync();
        var live = await CreateStoreAsync("live.db", "live_task");
        var service = CreateService(live.DatabasePath);
        var earlier = await service.CreateBackupAsync();
        SqliteConnection.ClearAllPools();
        var before = Hash(live.DatabasePath);
        using var cancellation = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.RestoreBackupAsync(backup, cancellation.Token,
            new InlineProgress(value => { if (value == stage) cancellation.Cancel(); })));

        Assert.Equal(before, Hash(live.DatabasePath));
        Assert.NotNull(await live.GetTaskAsync("live_task"));
        Assert.True(File.Exists(earlier));
        Assert.True(File.Exists(backup));
        AssertNoTemporaryFiles();
    }

    [Fact]
    [Trait("Category", "WindowsSmoke")]
    public async Task Failed_swap_leaves_live_data_untouched()
    {
        if (!OperatingSystem.IsWindows()) return; // Only Windows refuses to replace a file that is open.
        var backup = await CreateOldComputerBackupAsync();
        var live = await CreateStoreAsync("live.db", "live_task");
        var before = Hash(live.DatabasePath);
        var service = CreateService(live.DatabasePath);

        using (new FileStream(live.DatabasePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            await Assert.ThrowsAnyAsync<Exception>(() => service.RestoreBackupAsync(backup));

        Assert.Equal(before, Hash(live.DatabasePath));
        Assert.NotNull(await live.GetTaskAsync("live_task"));
        AssertNoTemporaryFiles();
        await service.RestoreBackupAsync(backup);
        Assert.NotNull(await live.GetTaskAsync("task_replicated"));
    }

    [Fact]
    public async Task Pairing_after_restore_works_when_this_computer_was_another_device_of_the_same_cloud()
    {
        var backup = await CreateOldComputerBackupAsync();
        var live = await CreateStoreAsync("live.db", "live_task");
        await CompleteInitialSyncAsync(live, OldInstance, NewDevice);
        await ExecuteAsync(live.DatabasePath, $"""
            INSERT INTO personal_cloud_device_state(instance_id,device_id,next_device_sequence) VALUES('{OldInstance}','{NewDevice}',7)
              ON CONFLICT(instance_id,device_id) DO UPDATE SET next_device_sequence=7
            """);

        Assert.True((await CreateService(live.DatabasePath).RestoreBackupAsync(backup)).DetachedFromPersonalCloud);
        await AssertNoOldComputerStateAsync(live.DatabasePath);
        await live.UpsertTaskAsync(new TaskItem { Id = "task_added_later", Title = "Added after the restore", SpaceId = "space_test" });
        var cloud = new Cloud(CloudTask("task_replicated", "Replicated", 1), CloudTask("task_deleted_later", "Deleted later", 1)) { Device = ThirdDevice };
        var sync = await PairAndSyncAsync(live, cloud);

        Assert.Null(sync.BlockedCode);
        Assert.All(cloud.Mutations, mutation => Assert.Equal(ThirdDevice, mutation.GetProperty("deviceId").GetString()));
        var ids = cloud.Mutations.Select(mutation => mutation.GetProperty("entityId").GetString()).ToList();
        Assert.Contains("task_added_later", ids);
        Assert.DoesNotContain("task_replicated", ids);
        Assert.DoesNotContain("task_deleted_later", ids);
        // The sequence numbers this computer already used are never used again.
        Assert.Equal(7, await ScalarAsync(live.DatabasePath, $"SELECT next_device_sequence FROM personal_cloud_device_state WHERE device_id='{NewDevice}'"));
    }

    [Fact]
    public async Task Pairing_after_restore_removes_a_project_space_and_label_deleted_in_the_cloud()
    {
        var store = await CreateStoreAsync("old-computer.db", null);
        await store.ApplyPersonalCloudChangePageAsync(OldInstance, OldDevice, PersonalCloudWorkspaceTests.Page(1,
            [PersonalCloudWorkspaceTests.Space(), PersonalCloudWorkspaceTests.Space("space_gone")], [PersonalCloudWorkspaceTests.Project()],
            [CloudTask("task_replicated", "Replicated", 1)], labels: [Label("label_test", 1, null), Label("label_gone", 1, null)]));
        await CompleteInitialSyncAsync(store, OldInstance, OldDevice);
        var live = await CreateStoreAsync("live.db", null);
        await CreateService(live.DatabasePath).RestoreBackupAsync(store.DatabasePath);
        Assert.Contains(await live.GetProjectsAsync(), project => project.Id == "project_test");
        Assert.Contains(await live.GetSpacesAsync(), space => space.Id == "space_gone");
        Assert.Contains(await live.GetLabelsAsync(), label => label.Id == "label_gone");

        var cloud = new Cloud(CloudTask("task_replicated", "Replicated", 2, ("projectId", null)))
        {
            Spaces = [PersonalCloudWorkspaceTests.Space(), Deleted(PersonalCloudWorkspaceTests.Space("space_gone", 2))],
            Projects = [PersonalCloudWorkspaceTests.Project(2, Stamp)],
            Labels = [Label("label_test", 1, null), Label("label_gone", 2, Stamp)],
        };
        var sync = await PairAndSyncAsync(live, cloud);

        Assert.Null(sync.BlockedCode);
        Assert.DoesNotContain(await live.GetProjectsAsync(includeArchived: true), project => project.Id == "project_test");
        Assert.DoesNotContain(await live.GetSpacesAsync(), space => space.Id == "space_gone");
        Assert.DoesNotContain(await live.GetLabelsAsync(), label => label.Id == "label_gone");
        Assert.Null((await live.GetTaskAsync("task_replicated"))!.ProjectId);
        var ids = cloud.Mutations.Select(mutation => mutation.GetProperty("entityId").GetString()).ToList();
        Assert.DoesNotContain("project_test", ids);
        Assert.DoesNotContain("space_gone", ids);
        Assert.DoesNotContain("label_gone", ids);
    }

    [Fact]
    public async Task Reconnected_provider_finds_its_restored_task_without_writes_or_duplicates()
    {
        var store = await CreateOldComputerStoreAsync();
        var source = new ProviderSourceItem
        {
            Id = "source_linked", IntegrationId = IntegrationIds.Todoist, ProviderConnectionId = "todoist_default",
            ExternalId = "todoist_linked", ProviderTaskId = "todoist_linked", Title = "From Todoist",
        };
        await store.SetIntegrationConfiguredAsync(IntegrationIds.Todoist, true);
        await store.UpsertProviderSourceItemAsync(source);
        var linked = (await store.AdoptProviderSourceItemAsync(source.Id, "space_test"))!;
        var record = CloudTask(linked.Id, linked.Title, 1, ("projectId", null), ("source", PersonalCloudK0Mapper.CreateSafeSourceDescriptor(linked)), ("sourceOwnerDeviceId", OldDevice));
        await store.ApplyPersonalCloudChangePageAsync(OldInstance, OldDevice, PersonalCloudWorkspaceTests.Page(2, tasks: [record]));
        SqliteConnection.ClearAllPools();
        var live = await CreateStoreAsync("live.db", null);
        await CreateService(live.DatabasePath).RestoreBackupAsync(store.DatabasePath);
        Assert.Equal("todoist_linked", (await live.GetTaskAsync(linked.Id))!.SourceExternalId);

        var cloud = new Cloud(record, CloudTask("task_replicated", "Replicated", 1), CloudTask("task_deleted_later", "Deleted later", 1));
        Assert.Null((await PairAndSyncAsync(live, cloud)).BlockedCode);
        var provider = new RecordingTodoist(new TaskItem
        {
            Id = "provider_row", IntegrationId = IntegrationIds.Todoist, ExternalId = "todoist_linked", Title = "From Todoist",
        });
        var result = await new TaskSyncEngine(live).SyncAsync(provider);

        Assert.True(result.Success, result.Error);
        Assert.Empty(provider.Writes);
        foreach (var table in new[] { "pending_completions", "pending_task_date_updates", "pending_task_title_updates", "failed_provider_writes" })
            Assert.True(await CountAsync(live.DatabasePath, table) == 0, table);
        Assert.Equal(linked.Id, Assert.Single(await live.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true, includeIgnored: true)).AdoptedTaskId);
        Assert.Equal(3, await CountAsync(live.DatabasePath, "tasks"));
        Assert.DoesNotContain(cloud.Mutations, mutation => mutation.GetProperty("operation").GetString()!.StartsWith("task.create", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(ProviderWriteTypes.Completion, "remote_waiting completed=True")]
    [InlineData(ProviderWriteTypes.DateUpdate, "remote_waiting date=2030-05-06")]
    [InlineData("date-cleared", "remote_waiting date=")]
    [InlineData(ProviderWriteTypes.TitleUpdate, "remote_waiting title=New title")]
    public async Task Waiting_app_change_is_kept_and_only_the_user_can_send_or_discard_it(string change, string sent)
    {
        foreach (var send in new[] { true, false })
        {
            var old = await CreateOldComputerStoreAsync($"old-{send}.db");
            var linked = await LinkTodoistTaskAsync(old, "remote_waiting");
            await ChangeAsync(old, linked, task => Change(task, change));
            var changed = (await old.GetTaskAsync(linked.Id))!;
            SqliteConnection.ClearAllPools();
            var live = await CreateStoreAsync($"live-{send}.db", "live_task");
            var backupHash = Hash(old.DatabasePath);

            var result = await CreateService(live.DatabasePath).RestoreBackupAsync(old.DatabasePath);

            Assert.Equal((1, 0), (result.WaitingAppChangeCount, result.UnsendableAppChangeCount));
            Assert.Contains("1 change was still waiting for Todoist and was not sent", result.Notice, StringComparison.Ordinal);
            Assert.Contains("Changes not sent to connected apps", result.Notice, StringComparison.Ordinal);
            Assert.DoesNotContain("openza sync", result.Notice, StringComparison.Ordinal);
            Assert.Equal(backupHash, Hash(old.DatabasePath));
            var changes = new ProviderWriteFailureApplicationService(live);
            var entry = Assert.Single(await changes.ListAsync());
            Assert.True(entry.IsFromRestoredBackup);
            // Nothing has checked the task in Todoist yet.
            Assert.Contains("Sync Todoist first", (await changes.SendAsync(entry.Id)).Refusal, StringComparison.Ordinal);

            // Todoist still has the old values. Syncing again, also after a restart, sends and changes nothing.
            var provider = new RecordingTodoist(TodoistTask("remote_waiting"));
            for (var restart = 0; restart < 3; restart++)
            {
                await Task.Delay(1100); // Entries store whole seconds.
                live = new SqliteTaskStore(live.DatabasePath);
                await live.InitializeAsync();
                Assert.True((await new TaskSyncEngine(live).SyncAsync(provider)).Success);
                await new TaskSyncEngine(live).SyncPendingProviderWritesAsync(provider);
                Assert.Empty(provider.Writes);
                AssertSameValues(changed, (await live.GetTaskAsync(linked.Id))!);
            }
            changes = new ProviderWriteFailureApplicationService(live);
            Assert.Equal(entry.Id, Assert.Single(await changes.ListAsync()).Id);

            if (send)
            {
                Assert.Equal((true, null), await changes.SendAsync(entry.Id));
                Assert.Empty(provider.Writes);
                Assert.True((await new TaskSyncEngine(live).SyncAsync(provider)).Success);
                Assert.Equal(sent, Assert.Single(provider.Writes));
                await new TaskSyncEngine(live).SyncAsync(provider);
                Assert.Single(provider.Writes);
            }
            else
            {
                Assert.True(await changes.DiscardAsync(entry.Id));
                Assert.True((await new TaskSyncEngine(live).SyncAsync(provider)).Success);
                Assert.Empty(provider.Writes);
                AssertSameValues(linked, (await live.GetTaskAsync(linked.Id))!);
            }
            Assert.Empty(await changes.ListAsync());
            Assert.Equal(0, (await live.GetPendingProviderWriteSummaryAsync(IntegrationIds.Todoist)).Total);
            Assert.Equal((false, null), await changes.SendAsync(entry.Id));
        }
    }

    [Fact]
    public async Task Waiting_app_changes_that_cannot_be_sent_safely_are_counted_and_kept()
    {
        var old = await CreateOldComputerStoreAsync();
        var several = await LinkTodoistTaskAsync(old, "remote_several");
        await ChangeAsync(old, several, task => task with { Title = "First title" });
        await ChangeAsync(old, (await old.GetTaskAsync(several.Id))!, task => Change(Change(Change(task, ProviderWriteTypes.TitleUpdate), ProviderWriteTypes.DateUpdate), ProviderWriteTypes.Completion));
        var repeating = await LinkTodoistTaskAsync(old, "remote_repeating", "FREQ=DAILY");
        await ChangeAsync(old, repeating, task => Change(task, ProviderWriteTypes.Completion));
        var unlinked = await LinkTodoistTaskAsync(old, "remote_unlinked");
        await ChangeAsync(old, unlinked, task => Change(task, ProviderWriteTypes.TitleUpdate));
        await old.DetachProviderSourceItemAsync("source_remote_unlinked");
        await old.QueueCompletionAsync(new() { Id = "completion_missing", TaskId = "task_missing", Provider = IntegrationIds.MicrosoftToDo, ProviderTaskId = "list|missing", Completed = true });
        SqliteConnection.ClearAllPools();
        var live = await CreateStoreAsync("live.db", null);

        var result = await CreateService(live.DatabasePath).RestoreBackupAsync(old.DatabasePath);

        Assert.Equal((6, 3), (result.WaitingAppChangeCount, result.UnsendableAppChangeCount));
        Assert.Contains("6 changes were still waiting for", result.Notice, StringComparison.Ordinal);
        Assert.Contains("Todoist and Microsoft To Do", result.Notice, StringComparison.Ordinal);
        Assert.Contains("3 of them can't be sent as things are", result.Notice, StringComparison.Ordinal);
        await Task.Delay(1100);
        var provider = new RecordingTodoist(TodoistTask("remote_several"), TodoistTask("remote_repeating", "FREQ=DAILY"));
        Assert.True((await new TaskSyncEngine(live).SyncAsync(provider)).Success);
        Assert.Empty(provider.Writes);

        var changes = new ProviderWriteFailureApplicationService(live);
        var entries = await changes.ListAsync();
        Assert.Equal(6, entries.Count);
        foreach (var (task, reason) in new[] { (repeating.Id, "The task repeats"), (unlinked.Id, "not linked to Todoist"), ("task_missing", "no longer here") })
        {
            var entry = Assert.Single(entries, item => item.TaskId == task);
            Assert.Contains(reason, entry.ErrorMessage, StringComparison.Ordinal);
            Assert.Contains(reason, (await changes.SendAsync(entry.Id)).Refusal, StringComparison.Ordinal);
        }
        Assert.True((await live.GetTaskAsync(repeating.Id))!.IsCompleted);
        Assert.Equal("New title", (await live.GetTaskAsync(unlinked.Id))!.Title);

        // Each change on the same task is sent on its own.
        await changes.SendAsync(Assert.Single(entries, item => item.TaskId == several.Id && item.Type == ProviderWriteTypes.DateUpdate).Id);
        await new TaskSyncEngine(live).SyncAsync(provider);
        Assert.Equal("remote_several date=2030-05-06", Assert.Single(provider.Writes));
        Assert.Equal(5, (await changes.ListAsync()).Count);
        var kept = (await live.GetTaskAsync(several.Id))!;
        Assert.Equal(("New title", true), (kept.Title, kept.IsCompleted));

        // When the unlinked task is back in Todoist, sync links it again. The change can then be sent.
        provider = new RecordingTodoist(TodoistTask("remote_unlinked"));
        await new TaskSyncEngine(live).SyncAsync(provider);
        Assert.Empty(provider.Writes);
        Assert.Equal((true, null), await changes.SendAsync(Assert.Single(await changes.ListAsync(), item => item.TaskId == unlinked.Id).Id));
        await new TaskSyncEngine(live).SyncAsync(provider);
        Assert.Equal("remote_unlinked title=New title", Assert.Single(provider.Writes));
    }

    [Fact]
    public async Task Waiting_change_is_not_sent_when_the_task_has_another_value_now()
    {
        var old = await CreateOldComputerStoreAsync();
        var linked = await LinkTodoistTaskAsync(old, "remote_waiting");
        await ChangeAsync(old, linked, task => Change(task, ProviderWriteTypes.Completion));
        SqliteConnection.ClearAllPools();
        var live = await CreateStoreAsync("live.db", null);
        await CreateService(live.DatabasePath).RestoreBackupAsync(old.DatabasePath);
        await Task.Delay(1100);
        var provider = new RecordingTodoist(TodoistTask("remote_waiting"));
        await new TaskSyncEngine(live).SyncAsync(provider);
        await live.ReopenTaskAsync(linked.Id);

        var changes = new ProviderWriteFailureApplicationService(live);
        var refusal = (await changes.SendAsync(Assert.Single(await changes.ListAsync()).Id)).Refusal;

        Assert.Contains("different value now", refusal, StringComparison.Ordinal);
        await new TaskSyncEngine(live).SyncAsync(provider);
        Assert.Empty(provider.Writes);
        Assert.Single(await changes.ListAsync());
    }

    // Microsoft To Do keeps its due date in Openza's Deadline, not in Date.
    [Fact]
    public async Task Waiting_Microsoft_To_Do_deadline_is_kept_and_can_be_sent()
    {
        var old = await CreateOldComputerStoreAsync();
        await old.SetIntegrationConfiguredAsync(IntegrationIds.MicrosoftToDo, true);
        var source = new ProviderSourceItem
        {
            Id = "source_microsoft", IntegrationId = IntegrationIds.MicrosoftToDo, ProviderConnectionId = "mstodo_default",
            ExternalId = "remote_microsoft", ProviderTaskId = "list|remote_microsoft", Title = "From Microsoft To Do",
            DeadlineOn = new(2030, 1, 2), LastSeenAt = DateTimeOffset.UtcNow.AddDays(-1),
        };
        await old.UpsertProviderSourceItemAsync(source);
        var linked = (await old.GetTaskAsync((await old.AdoptProviderSourceItemAsync(source.Id, "space_test"))!.Id))!;
        await ChangeAsync(old, linked, task => task with { DeadlineOn = new(2030, 5, 6), DeadlineAt = null });
        SqliteConnection.ClearAllPools();
        var live = await CreateStoreAsync("live.db", null);
        Assert.Equal(1, (await CreateService(live.DatabasePath).RestoreBackupAsync(old.DatabasePath)).WaitingAppChangeCount);

        await live.UpsertProviderSourceItemAsync(source with { LastSeenAt = DateTimeOffset.UtcNow.AddSeconds(2) });

        Assert.Equal(new DateOnly(2030, 5, 6), (await live.GetTaskAsync(linked.Id))!.DeadlineOn);
        Assert.Empty(await live.GetPendingTaskDateUpdatesAsync(IntegrationIds.MicrosoftToDo));
        var changes = new ProviderWriteFailureApplicationService(live);
        Assert.Equal((true, null), await changes.SendAsync(Assert.Single(await changes.ListAsync()).Id));
        var queued = Assert.Single(await live.GetPendingTaskDateUpdatesAsync(IntegrationIds.MicrosoftToDo));
        Assert.Equal(("list|remote_microsoft", new DateOnly(2030, 5, 6)), (queued.ProviderTaskId, queued.PlannedOn));
    }

    [Fact]
    public async Task Waiting_completion_is_not_sent_twice_when_Personal_Cloud_handles_it()
    {
        var old = await CreateOldComputerStoreAsync();
        var linked = await LinkTodoistTaskAsync(old, "remote_waiting");
        await ChangeAsync(old, linked, task => Change(task, ProviderWriteTypes.Completion));
        SqliteConnection.ClearAllPools();
        var live = await CreateStoreAsync("live.db", null);
        await CreateService(live.DatabasePath).RestoreBackupAsync(old.DatabasePath);
        await Task.Delay(1100);
        await new TaskSyncEngine(live).SyncAsync(new RecordingTodoist(TodoistTask("remote_waiting")));
        await ExecuteAsync(live.DatabasePath, $"""
            INSERT INTO personal_cloud_provider_commands(instance_id,task_id,requested_seq,command,state)
            VALUES('{OldInstance}','{linked.Id}',1,'complete','pending_desktop')
            """);

        var changes = new ProviderWriteFailureApplicationService(live);
        var refusal = (await changes.SendAsync(Assert.Single(await changes.ListAsync()).Id)).Refusal;

        Assert.Contains("Personal Cloud already handles", refusal, StringComparison.Ordinal);
        Assert.Empty(await live.GetPendingCompletionsAsync(IntegrationIds.Todoist));
        Assert.Single(await changes.ListAsync());
    }

    // A cloud can ask any connected computer to complete a task in Todoist. Uploading must not cause that.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pairing_does_not_ask_the_cloud_to_send_a_waiting_completion(bool taskIsInCloud)
    {
        var old = await CreateOldComputerStoreAsync();
        var linked = await LinkTodoistTaskAsync(old, "remote_waiting");
        await ChangeAsync(old, linked, task => Change(task, ProviderWriteTypes.Completion));
        SqliteConnection.ClearAllPools();
        var live = await CreateStoreAsync("live.db", null);
        await CreateService(live.DatabasePath).RestoreBackupAsync(old.DatabasePath);
        var cloud = taskIsInCloud
            ? new Cloud(CloudTask(linked.Id, linked.Title, 1, ("projectId", null), ("source", PersonalCloudK0Mapper.CreateSafeSourceDescriptor(linked)), ("sourceOwnerDeviceId", OldDevice)))
            : new Cloud(CloudTask("task_replicated", "Replicated", 1));

        await PairAndSyncAsync(live, cloud);
        var provider = new RecordingTodoist(TodoistTask("remote_waiting"));
        await new TaskSyncEngine(live).SyncAsync(provider);

        Assert.Empty(provider.Writes);
        Assert.DoesNotContain(cloud.Mutations, mutation => mutation.GetProperty("operation").GetString() == "task.complete");
        Assert.Single(await live.GetFailedProviderWritesAsync());
    }

    [Theory]
    [InlineData("same-device")]
    [InlineData("paired-again")]
    public async Task Waiting_app_changes_from_this_computer_are_still_refused(string identity)
    {
        var backup = await CreateStoreAsync("backup.db", "task_backup");
        await CompleteInitialSyncAsync(backup, OldInstance, OldDevice);
        await backup.QueueCompletionAsync(new() { Id = "completion_waiting", TaskId = "task_backup", Provider = IntegrationIds.Todoist, ProviderTaskId = "remote_waiting", Completed = true });
        var live = await CreateStoreAsync("live.db", "live_task");
        await CompleteInitialSyncAsync(live, OldInstance, OldDevice);
        if (identity == "paired-again") await CompleteInitialSyncAsync(live, OldInstance, NewDevice);
        SqliteConnection.ClearAllPools();
        var before = Hash(live.DatabasePath);
        var service = CreateService(live.DatabasePath);

        var exception = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => service.RestoreBackupAsync(backup.DatabasePath));

        Assert.Equal("pending_provider_writes", exception.Code);
        Assert.Equal(before, Hash(live.DatabasePath));
        Assert.Empty(service.ListBackupInfo());
        AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task Send_in_the_app_explains_a_refusal_and_otherwise_sends_once()
    {
        var old = await CreateOldComputerStoreAsync();
        var linked = await LinkTodoistTaskAsync(old, "remote_waiting");
        await ChangeAsync(old, linked, task => Change(task, ProviderWriteTypes.TitleUpdate));
        SqliteConnection.ClearAllPools();
        var live = await CreateStoreAsync("live.db", null);
        await CreateService(live.DatabasePath).RestoreBackupAsync(old.DatabasePath);
        var credentials = new InMemoryCredentialStore();
        await credentials.SaveAsync("todoist-token", "synthetic-token");
        var provider = new RecordingTodoist(TodoistTask("remote_waiting"));
        var viewModel = new Openza.Tasks.Desktop.ViewModels.MainWindowViewModel(live, credentials,
            todoistSyncProviderFactory: _ => provider,
            preferencesStore: new Openza.Tasks.Desktop.Services.DesktopPreferencesStore(Path.Combine(_directory, "settings.json")),
            syncRuntimeOverride: Openza.Tasks.Application.Runtime.OpenzaRuntimeContext.Create(Openza.Tasks.Application.Runtime.OpenzaChannel.Dev, _directory));
        await viewModel.InitializeAsync();
        await viewModel.RefreshFailedProviderWritesAsync();
        var entry = Assert.Single(viewModel.FailedProviderWrites);
        Assert.False(entry.CanSend);

        await viewModel.SendFailedProviderWriteAsync(entry.Id);
        Assert.Contains("Sync Todoist first", viewModel.StatusMessage, StringComparison.Ordinal);
        Assert.Empty(provider.Writes);

        await Task.Delay(1100);
        await viewModel.RunTodoistSyncAsync();
        Assert.Empty(provider.Writes);
        Assert.True(Assert.Single(viewModel.FailedProviderWrites).CanSend); // The sync itself updated the list.
        await viewModel.SendFailedProviderWriteAsync(entry.Id);
        Assert.Equal("remote_waiting title=New title", Assert.Single(provider.Writes));
        Assert.Empty(viewModel.FailedProviderWrites);
    }

    // What the old computer still had to tell the cloud about tasks from a connected app stays there.
    [Theory]
    [InlineData("unlink", "waiting:request", false)]
    [InlineData("unlink", "waiting:request", true)]
    [InlineData("unlink", "waiting:permission", false)]
    [InlineData("unlink", "waiting:permission", true)]
    [InlineData("unlink", null, false)]
    [InlineData("completed", null, false)]
    [InlineData("reopen", null, false)]
    public async Task Old_observations_and_waiting_links_neither_hold_nor_send_anything_after_a_restore(string observation, string? marker, bool delete)
    {
        const string id = "task_linked";
        var descriptor = PersonalCloudK0Mapper.CreateSafeSourceDescriptor(new() { Id = id, Title = "From Todoist", SourceIntegrationId = IntegrationIds.Todoist, SourceExternalId = "remote_linked" })!;
        var inCloud = CloudTask(id, "From Todoist", 1, ("source", descriptor));
        var old = await CreateOldComputerStoreAsync();
        await old.ApplyPersonalCloudChangePageAsync(OldInstance, OldDevice, PersonalCloudWorkspaceTests.Page(2, tasks: [inCloud]));
        await ExecuteAsync(old.DatabasePath, $"""
            INSERT INTO personal_cloud_provider_observed_reopens(instance_id,task_id,observation_id,observed_at,observation)
              VALUES('{OldInstance}','{id}','mutation_observed_old',{DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeMilliseconds()},'{observation}');
            INSERT INTO sync_notices(kind,entity_id,message) VALUES('label-name','label_test','Synthetic notice');
            """);
        if (observation == "completed")
            await ExecuteAsync(old.DatabasePath, $"UPDATE tasks SET completion_state='completed',completed_at={DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds()} WHERE id='{id}'");
        if (observation == "unlink") // Keeping the task removed its link here.
            await ExecuteAsync(old.DatabasePath, $"UPDATE tasks SET source_integration_id=NULL,source_connection_id=NULL,source_external_id=NULL WHERE id='{id}'");
        if (delete)
            await new TaskApplicationService(old, () => new()
            {
                InstanceId = OldInstance, DeviceId = OldDevice, ServiceOrigin = new("https://synthetic.example.test/"), ArtifactVersion = "test", ConnectedAt = DateTimeOffset.UtcNow,
            }).DeleteTaskFromSnapshotAsync((await old.GetTaskAsync(id))!);
        if (marker is not null)
            await ExecuteAsync(old.DatabasePath, $"UPDATE personal_cloud_provider_observed_reopens SET blocked_artifact_version='{marker}'; UPDATE personal_cloud_outbox SET device_sequence=NULL;");
        SqliteConnection.ClearAllPools();
        var live = await CreateStoreAsync("live.db", null);

        var result = await CreateService(live.DatabasePath).RestoreBackupAsync(old.DatabasePath);

        Assert.Equal((observation == "unlink" && !delete ? 1 : 0, delete ? 1 : 0), (result.UnsentCloudItemCount, result.UnsentCloudDeletionCount));
        foreach (var table in new[] { "personal_cloud_provider_observed_reopens", "personal_cloud_provider_sources", "personal_cloud_outbox" })
            Assert.True(await CountAsync(live.DatabasePath, table) == 0, table);
        Assert.Single(await live.GetSyncNoticesAsync());

        var cloud = new Cloud(CloudTask("task_replicated", "Replicated", 1), CloudTask("task_deleted_later", "Deleted later", 1), inCloud) { SupportsObservations = true };
        Assert.Null((await PairAndSyncAsync(live, cloud)).BlockedCode);
        await live.CreateTaskWithPersonalCloudIntentAsync(new TaskItem { Id = "task_after_restore", Title = "New here", SpaceId = "space_test" }, OldInstance, NewDevice);
        Assert.Null((await SyncAsync(live, cloud)).BlockedCode);

        Assert.Equal("task_after_restore", Assert.Single(cloud.Mutations,
            mutation => mutation.GetProperty("operation").GetString() != "space.put").GetProperty("entityId").GetString()); // The new computer's own Space is uploaded too.
        Assert.Equal(PersonalCloudWaitingChanges.None, await live.GetPersonalCloudWaitingChangesAsync(OldInstance, NewDevice));
        Assert.Empty(await live.GetPersonalCloudProviderRequestStatusAsync(OldInstance));
        Assert.False((await live.GetTaskAsync(id))!.IsCompleted);
    }

    [Fact]
    public async Task Kept_change_of_a_task_that_the_app_no_longer_has_is_refused_and_the_task_is_reviewed()
    {
        var todoist = new FakeTodoist();
        todoist.Add("gone", "From Todoist");
        var old = await CreateOldComputerStoreAsync();
        await old.SetIntegrationConfiguredAsync(IntegrationIds.Todoist, true);
        await new TaskSyncEngine(old).SyncAsync(todoist.Provider);
        var linked = (await old.AdoptProviderSourceItemAsync(Assert.Single(await old.GetProviderSourceItemsAsync(IntegrationIds.Todoist)).Id))!;
        await ChangeAsync(old, (await old.GetTaskAsync(linked.Id))!, task => Change(task, ProviderWriteTypes.TitleUpdate));
        SqliteConnection.ClearAllPools();
        var live = await CreateStoreAsync("live.db", null);
        await CreateService(live.DatabasePath).RestoreBackupAsync(old.DatabasePath);
        todoist.Items["gone"].Deleted = true;

        Assert.True((await new TaskSyncEngine(live).SyncAsync(todoist.Provider)).Success);

        Assert.Equal(linked.Id, Assert.Single(await live.GetMissingProviderTasksAsync()).TaskId);
        var changes = new ProviderWriteFailureApplicationService(live);
        var entry = Assert.Single(await changes.ListAsync());
        Assert.Contains("no longer in Todoist", entry.ErrorMessage, StringComparison.Ordinal);
        Assert.False(entry.CanSend);
        Assert.Contains("no longer in Todoist", (await changes.SendAsync(entry.Id)).Refusal, StringComparison.Ordinal);
        Assert.True(await live.KeepMissingProviderTaskAsync(linked.Id));
        Assert.Empty(await changes.ListAsync());
        Assert.Equal("New title", (await live.GetTaskAsync(linked.Id))!.Title);
        Assert.Empty(todoist.Writes);
    }

    // Every Personal Cloud table is either emptied or kept on purpose. A new table fails here until someone decides.
    [Fact]
    public async Task Detaching_empties_every_personal_cloud_table_except_the_replica_history()
    {
        string[] kept =
        [
            "personal_cloud_replica_entities", "personal_cloud_entity_versions", "personal_cloud_workspace_records",
            "personal_cloud_tombstones", "personal_cloud_task_recovery", // What the cloud already had, for the next baseline.
            "personal_cloud_history_maintenance", "personal_cloud_workspace_local_migration", // One-time maintenance markers.
        ];
        var store = await CreateStoreAsync("every-table.db", "live_task");
        await using var connection = Open(store.DatabasePath);
        await RunAsync(connection, "PRAGMA foreign_keys=OFF; PRAGMA ignore_check_constraints=ON;");
        var tables = await ReadAsync(connection, "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'");
        foreach (var table in tables)
        {
            if (await ScalarAsync(connection, $"SELECT COUNT(*) FROM {table}") > 0) continue;
            var columns = await ReadAsync(connection, $"SELECT name FROM pragma_table_info('{table}')");
            var types = await ReadAsync(connection, $"SELECT type FROM pragma_table_info('{table}')");
            await RunAsync(connection, $"INSERT INTO {table}({string.Join(',', columns.Select(name => $"\"{name}\""))}) VALUES({string.Join(',', types.Select(type => type == "TEXT" ? "'{}'" : "1"))})");
        }
        var before = new Dictionary<string, long>();
        foreach (var table in tables) before[table] = await ScalarAsync(connection, $"SELECT COUNT(*) FROM {table}");
        Assert.All(before, item => Assert.True(item.Value > 0, item.Key));
        Assert.All(kept, table => Assert.Contains(table, tables));

        Assert.True((await PersonalCloudBackupDetachment.DetachAsync(connection, default)).DetachedFromPersonalCloud);

        foreach (var table in tables)
        {
            var expected = table.StartsWith("personal_cloud_", StringComparison.Ordinal) && !kept.Contains(table) ? 0 : before[table];
            Assert.True(expected == await ScalarAsync(connection, $"SELECT COUNT(*) FROM {table}"), table);
        }
    }

    [Fact]
    public async Task Removed_cloud_state_is_reported_even_without_a_recorded_identity()
    {
        var backup = await CreateOldComputerBackupAsync();
        await ExecuteAsync(backup, "DELETE FROM personal_cloud_device_state; DELETE FROM personal_cloud_initial_sync; DELETE FROM personal_cloud_outbox;");
        Assert.True(await CountAsync(backup, "personal_cloud_checkpoints") > 0);
        var live = await CreateStoreAsync("live.db", "live_task");

        var result = await CreateService(live.DatabasePath).RestoreBackupAsync(backup);

        Assert.NotNull(result.Notice);
        Assert.Equal(0, await CountAsync(live.DatabasePath, "personal_cloud_checkpoints"));
    }

    [Fact]
    public async Task Backup_from_a_newer_version_is_refused_and_never_offered()
    {
        var live = await CreateStoreAsync("live.db", "live_task");
        var service = CreateService(live.DatabasePath);
        var newer = await service.CreateBackupAsync();
        await ExecuteAsync(newer, $"PRAGMA user_version={SqliteTaskStore.CurrentSchemaVersion + 1}");
        SqliteConnection.ClearAllPools();
        var (before, newerBefore) = (Hash(live.DatabasePath), Hash(newer));

        var exception = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => service.RestoreBackupAsync(newer));

        Assert.Equal("backup_too_new", exception.Code);
        Assert.Contains("Update Openza Tasks", exception.Message, StringComparison.Ordinal);
        Assert.Null(await service.FindLatestRestorableBackupAsync());
        Assert.Equal(before, Hash(live.DatabasePath));
        Assert.Equal(newerBefore, Hash(newer));
        Assert.Equal(newer, Assert.Single(service.ListBackupInfo()).Path);
        AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task Backup_from_an_older_version_with_cloud_state_is_upgraded_and_detached()
    {
        Directory.CreateDirectory(_directory);
        var backup = Path.Combine(_directory, "older.db");
        await ExecuteAsync(backup, await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Backups", "other-computer-schema-17.sql")));
        Assert.Equal(17, await ScalarAsync(backup, "PRAGMA user_version"));
        var backupHash = Hash(backup);
        var live = await CreateStoreAsync("live.db", "live_task");
        var service = CreateService(live.DatabasePath);

        var result = await service.RestoreBackupAsync(backup);

        Assert.Equal(new RestoreResult(true, 1, SafetyPointCreated: true), result);
        Assert.Equal(SqliteTaskStore.CurrentSchemaVersion, await ScalarAsync(live.DatabasePath, "PRAGMA user_version"));
        Assert.Equal("Never sent", (await live.GetTaskAsync("task_unsent"))!.Title);
        var replicated = (await live.GetTaskAsync("task_replicated"))!;
        Assert.Equal(("Replicated", "space_test", "project_test", "Notes"), (replicated.Title, replicated.SpaceId, replicated.ProjectId, replicated.Notes));
        Assert.Equal("label_test", Assert.Single(replicated.Labels).Id);
        await AssertNoOldComputerStateAsync(live.DatabasePath);
        Assert.Equal(backupHash, Hash(backup));

        var cloud = new Cloud(CloudTask("task_replicated", "Replicated", 1));
        Assert.Null((await PairAndSyncAsync(live, cloud)).BlockedCode);
        Assert.Null(await live.GetTaskAsync("task_deleted_later"));
        Assert.Contains(cloud.Mutations, mutation => mutation.GetProperty("entityId").GetString() == "task_unsent");
        Assert.DoesNotContain(cloud.Mutations, mutation => mutation.GetProperty("entityId").GetString() is "task_replicated" or "task_deleted_later");
    }

    [Fact]
    public async Task Truncated_backup_from_another_computer_leaves_live_data_untouched()
    {
        var backup = await CreateOldComputerBackupAsync();
        using (var stream = new FileStream(backup, FileMode.Open)) stream.SetLength(stream.Length / 2);
        var live = await CreateStoreAsync("live.db", "live_task");
        var service = CreateService(live.DatabasePath);
        var before = Hash(live.DatabasePath);

        await Assert.ThrowsAsync<InvalidDataException>(() => service.RestoreBackupAsync(backup));

        Assert.Equal(before, Hash(live.DatabasePath));
        Assert.NotNull(await live.GetTaskAsync("live_task"));
        Assert.Empty(service.ListBackupInfo());
        AssertNoTemporaryFiles();
    }

    [Fact]
    [Trait("Category", "WindowsSmoke")]
    public async Task Read_only_backup_restores_to_a_writable_database()
    {
        var backup = await CreateOldComputerBackupAsync();
        var live = await CreateStoreAsync("live.db", "live_task");
        File.SetAttributes(backup, FileAttributes.ReadOnly);
        try
        {
            await CreateService(live.DatabasePath).RestoreBackupAsync(backup);

            Assert.True(File.GetAttributes(backup).HasFlag(FileAttributes.ReadOnly));
            Assert.False(File.GetAttributes(live.DatabasePath).HasFlag(FileAttributes.ReadOnly));
            await live.UpsertTaskAsync(new TaskItem { Id = "task_new", Title = "Written after the restore" });
            Assert.NotNull(await live.GetTaskAsync("task_replicated"));
            AssertNoTemporaryFiles();
        }
        finally { File.SetAttributes(backup, FileAttributes.Normal); }
    }

    [Fact]
    [Trait("Category", "WindowsSmoke")]
    public async Task Failed_cleanup_keeps_the_original_error_and_the_next_restore_finishes_it()
    {
        if (!OperatingSystem.IsWindows()) return; // Only Windows refuses to delete a file that is open.
        var backup = await CreateOldComputerBackupAsync();
        var live = await CreateStoreAsync("live.db", "live_task");
        var service = CreateService(live.DatabasePath);
        using var cancellation = new CancellationTokenSource();
        FileStream? held = null;
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.RestoreBackupAsync(backup, cancellation.Token, new InlineProgress(stage =>
            {
                if (stage != RestoreStage.CreatingSafetyPoint) return;
                held = new FileStream(Assert.Single(Directory.GetFiles(_directory, ".live.db.restore.*.tmp")), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                cancellation.Cancel();
            })));
            Assert.Single(Directory.GetFiles(_directory, ".live.db.restore.*.tmp"));
        }
        finally { held?.Dispose(); }

        await service.RestoreBackupAsync(backup);
        AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task Leftovers_of_a_crashed_restore_are_removed_but_similar_files_are_kept()
    {
        var backup = await CreateOldComputerBackupAsync();
        var live = await CreateStoreAsync("live.db", "live_task");
        var id = Guid.NewGuid().ToString("N");
        string[] leftovers = [$".live.db.restore.{id}.tmp", $".live.db.restore.{id}.tmp-journal", $".live.db.restore.{id}.tmp-wal", $".live.db.restore.{id}.tmp-shm"];
        string[] others = [".live.db.restore.notes.tmp", $".other.db.restore.{id}.tmp", $".live.db.restore.{id}.tmp.bak", $"my.live.db.restore.{id}.tmp", $".liveXdb.restore.{id}.tmp"];
        foreach (var name in leftovers.Concat(others)) await File.WriteAllTextAsync(Path.Combine(_directory, name), "synthetic");

        await CreateService(live.DatabasePath).RestoreBackupAsync(backup);

        Assert.All(leftovers, name => Assert.False(File.Exists(Path.Combine(_directory, name)), name));
        Assert.All(others, name => Assert.True(File.Exists(Path.Combine(_directory, name)), name));
    }

    [Fact]
    public async Task Journal_of_a_missing_database_is_not_applied_to_the_restored_one()
    {
        var backup = await CreateOldComputerBackupAsync();
        var live = await CreateStoreAsync("live.db", null);
        var journal = live.DatabasePath + "-journal";
        var (_, unfinished) = await CreateUnfinishedChangeAsync(live);
        File.Delete(live.DatabasePath);
        await File.WriteAllBytesAsync(journal, unfinished);

        await CreateService(live.DatabasePath).RestoreBackupAsync(backup);

        var journalRemoved = !File.Exists(journal); // Opening the database could remove it too.
        await using (var restored = Open(live.DatabasePath))
            Assert.Equal("ok", Assert.Single(await ReadAsync(restored, "PRAGMA integrity_check")));
        Assert.NotNull(await live.GetTaskAsync("task_replicated"));
        Assert.Null(await live.GetTaskAsync("live_1"));
        Assert.True(journalRemoved);
    }

    // Restoring must not trust when this or another computer last saw the task in the app.
    [Theory]
    [InlineData("old-clock-ahead")]
    [InlineData("second-restore")]
    [InlineData("second-restore-same-device")]
    public async Task Every_restore_needs_a_new_sync_before_a_kept_change_can_be_sent(string scenario)
    {
        var old = await CreateOldComputerStoreAsync();
        var linked = await LinkTodoistTaskAsync(old, "remote_waiting");
        await ChangeAsync(old, linked, task => Change(task, ProviderWriteTypes.Completion));
        if (scenario == "old-clock-ahead")
            await ExecuteAsync(old.DatabasePath, $"UPDATE provider_source_items SET last_seen_at={DateTimeOffset.UtcNow.AddYears(1).ToUnixTimeMilliseconds()}");
        SqliteConnection.ClearAllPools();
        var live = await CreateStoreAsync("live.db", null);
        var service = CreateService(live.DatabasePath);
        await service.RestoreBackupAsync(old.DatabasePath);
        var changes = new ProviderWriteFailureApplicationService(live);
        var provider = new RecordingTodoist(TodoistTask("remote_waiting"));
        if (scenario != "old-clock-ahead")
        {
            await new TaskSyncEngine(live).SyncAsync(provider);
            Assert.Contains("Send it to Todoist", Assert.Single(await changes.ListAsync()).ErrorMessage, StringComparison.Ordinal);
            // The entry is older than the last sync, as it would be some time after the first restore.
            await ExecuteAsync(live.DatabasePath, "UPDATE failed_provider_writes SET failed_at=failed_at-86400");
            if (scenario == "second-restore-same-device") await CompleteInitialSyncAsync(live, OldInstance, NewDevice);
            await service.RestoreBackupAsync(await service.CreateBackupAsync(BackupReasons.Manual));
        }

        var entry = Assert.Single(await changes.ListAsync());
        Assert.Contains("Sync Todoist first", entry.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("Sync Todoist first", (await changes.SendAsync(entry.Id)).Refusal, StringComparison.Ordinal);
        Assert.Empty(await live.GetPendingCompletionsAsync(IntegrationIds.Todoist));

        await new TaskSyncEngine(live).SyncAsync(provider);
        Assert.Empty(provider.Writes);
        Assert.Contains("Send it to Todoist", Assert.Single(await changes.ListAsync()).ErrorMessage, StringComparison.Ordinal);
        Assert.Equal((true, null), await changes.SendAsync(entry.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Discarding_a_kept_completion_lets_the_next_pull_reopen_a_task_from_Personal_Cloud(bool oldClockAhead)
    {
        var old = await CreateOldComputerStoreAsync();
        var linked = await LinkTodoistTaskAsync(old, "remote_waiting");
        await ChangeAsync(old, linked, task => Change(task, ProviderWriteTypes.Completion));
        await ExecuteAsync(old.DatabasePath, $"INSERT INTO personal_cloud_entity_versions VALUES('{OldInstance}','tasks','{linked.Id}',3,0)");
        if (oldClockAhead)
            await ExecuteAsync(old.DatabasePath, $"INSERT INTO provider_completion_confirmations VALUES('earlier',NULL,'{linked.Id}',NULL,{DateTimeOffset.UtcNow.AddYears(1).ToUnixTimeMilliseconds()})");
        SqliteConnection.ClearAllPools();
        var live = await CreateStoreAsync("live.db", null);
        await CreateService(live.DatabasePath).RestoreBackupAsync(old.DatabasePath);
        Assert.Equal(1, await ScalarAsync(live.DatabasePath, $"SELECT COUNT(*) FROM personal_cloud_entity_versions WHERE entity_id='{linked.Id}'"));
        var provider = new RecordingTodoist(TodoistTask("remote_waiting"));
        await new TaskSyncEngine(live).SyncAsync(provider);
        Assert.True((await live.GetTaskAsync(linked.Id))!.IsCompleted);

        var changes = new ProviderWriteFailureApplicationService(live);
        Assert.True(await changes.DiscardAsync(Assert.Single(await changes.ListAsync()).Id));
        await Task.Delay(50);
        await new TaskSyncEngine(live).SyncAsync(provider);

        Assert.False((await live.GetTaskAsync(linked.Id))!.IsCompleted);
        Assert.Empty(provider.Writes);
        if (oldClockAhead) return;

        // A later completion, for example from another computer, is still protected.
        await ExecuteAsync(live.DatabasePath, $"UPDATE tasks SET completion_state='completed',completed_at={DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeSeconds()} WHERE id='{linked.Id}'");
        await new TaskSyncEngine(live).SyncAsync(provider);
        Assert.True((await live.GetTaskAsync(linked.Id))!.IsCompleted);
    }

    [Fact]
    public async Task Changes_that_share_an_id_refuse_the_restore_and_are_not_called_unreadable()
    {
        var old = await CreateOldComputerStoreAsync();
        await old.QueueCompletionAsync(new() { Id = "same_id", TaskId = "task_replicated", Provider = IntegrationIds.Todoist, ProviderTaskId = "remote", Completed = true });
        await old.QueueTaskTitleUpdateAsync(new() { Id = "same_id", TaskId = "task_replicated", Provider = IntegrationIds.Todoist, ProviderTaskId = "remote", Title = "New title" });
        SqliteConnection.ClearAllPools();
        var live = await CreateStoreAsync("live.db", "live_task");
        var before = Hash(live.DatabasePath);

        var exception = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => CreateService(live.DatabasePath).RestoreBackupAsync(old.DatabasePath));

        Assert.Equal("waiting_changes_conflict", exception.Code);
        Assert.Equal(before, Hash(live.DatabasePath));
        AssertNoTemporaryFiles();
    }

    // A crashed writer can leave an unfinished change just before the database is replaced.
    [Theory]
    [Trait("Category", "WindowsSmoke")]
    [InlineData("cancelled")]
    [InlineData("move-fails")]
    [InlineData("replaced")]
    public async Task Unfinished_change_beside_the_live_database_never_damages_either_database(string outcome)
    {
        if (outcome == "move-fails" && !OperatingSystem.IsWindows()) return; // Only Windows refuses to replace an open file.
        var backup = await CreateOldComputerBackupAsync();
        var live = await CreateStoreAsync("live.db", null);
        var (unfinishedDatabase, journal) = await CreateUnfinishedChangeAsync(live);
        using var cancellation = new CancellationTokenSource();
        FileStream? held = null;
        var restore = () => CreateService(live.DatabasePath).RestoreBackupAsync(backup, cancellation.Token, new InlineProgress(stage =>
        {
            if (stage != RestoreStage.Replacing) return;
            SqliteConnection.ClearAllPools();
            File.WriteAllBytes(live.DatabasePath, unfinishedDatabase);
            File.WriteAllBytes(live.DatabasePath + "-journal", journal);
            if (outcome == "cancelled") cancellation.Cancel();
            if (outcome == "move-fails") held = new FileStream(live.DatabasePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        }));

        try
        {
            if (outcome == "cancelled") await Assert.ThrowsAnyAsync<OperationCanceledException>(restore);
            else if (outcome == "move-fails") Assert.True(await Record.ExceptionAsync(restore) is IOException or UnauthorizedAccessException);
            else await restore();
        }
        finally { held?.Dispose(); }

        await using (var database = Open(live.DatabasePath))
        {
            Assert.Equal("ok", Assert.Single(await ReadAsync(database, "PRAGMA integrity_check")));
            Assert.Equal(outcome == "replaced" ? 0 : 60, await ScalarAsync(database, "SELECT COUNT(*) FROM tasks WHERE id LIKE 'live_%' AND notes NOT LIKE '%y'"));
            Assert.Equal(0, await ScalarAsync(database, "SELECT COUNT(*) FROM tasks WHERE notes LIKE '%y'"));
        }
        AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task Restore_refuses_while_another_connection_is_writing()
    {
        var backup = await CreateOldComputerBackupAsync();
        var live = await CreateStoreAsync("live.db", "live_task");
        SqliteConnection? writer = null;
        try
        {
            var exception = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => CreateService(live.DatabasePath).RestoreBackupAsync(backup, default, new InlineProgress(stage =>
            {
                if (stage != RestoreStage.Replacing) return;
                writer = Open(live.DatabasePath);
                RunAsync(writer, "BEGIN IMMEDIATE; UPDATE tasks SET title='Saved by the other program' WHERE id='live_task'").GetAwaiter().GetResult();
            })));
            Assert.Equal("database_in_use", exception.Code);
            Assert.True(File.Exists(live.DatabasePath + "-journal"));
            await RunAsync(writer!, "COMMIT");
        }
        finally { if (writer is not null) await writer.DisposeAsync(); }

        Assert.Equal("Saved by the other program", (await live.GetTaskAsync("live_task"))!.Title);
        await using var database = Open(live.DatabasePath);
        Assert.Equal("ok", Assert.Single(await ReadAsync(database, "PRAGMA integrity_check")));
        AssertNoTemporaryFiles();
    }

    // Returns the bytes that a crash in the middle of a large change would leave behind.
    private static async Task<(byte[] Database, byte[] Journal)> CreateUnfinishedChangeAsync(SqliteTaskStore live)
    {
        for (var index = 0; index < 60; index++)
            await live.UpsertTaskAsync(new TaskItem { Id = $"live_{index}", Title = "Live", Notes = new string('x', 4000) });
        await using var connection = Open(live.DatabasePath);
        // A small cache makes SQLite write changed pages early, as it would before a crash.
        await RunAsync(connection, "PRAGMA journal_mode=DELETE; PRAGMA synchronous=FULL; PRAGMA cache_size=1; BEGIN IMMEDIATE; UPDATE tasks SET notes=notes||'y';");
        var unfinished = (await ReadFileAsync(live.DatabasePath), await ReadFileAsync(live.DatabasePath + "-journal"));
        await RunAsync(connection, "ROLLBACK");
        Assert.True(unfinished.Item2.Length > 4096);
        return unfinished;

        static async Task<byte[]> ReadFileAsync(string path)
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bytes = new byte[stream.Length];
            await stream.ReadExactlyAsync(bytes);
            return bytes;
        }
    }

    // The dates are days before the restore. Longer spans happen when an unsent change held a task back.
    [Theory]
    [InlineData(true, 90, 95, 118)]
    [InlineData(true, 90, 100, 160)]
    [InlineData(false, 90, 95, 118)]
    [InlineData(false, 0, 10, 29)]
    public async Task Restoring_an_old_backup_keeps_its_deleted_tasks_and_their_order(bool otherComputer, int newest, int middle, int oldest)
    {
        var old = otherComputer ? await CreateOldComputerStoreAsync() : await CreateStoreAsync("old.db", null);
        var ages = new Dictionary<string, int> { ["task_newest"] = newest, ["task_middle"] = middle, ["task_oldest"] = oldest };
        foreach (var id in ages.Keys)
        {
            await old.UpsertTaskAsync(new TaskItem { Id = id, Title = id });
            await new TaskApplicationService(old).DeleteTaskAsync(id);
        }
        var now = DateTimeOffset.UtcNow;
        foreach (var (id, age) in ages)
            await ExecuteAsync(old.DatabasePath, $"UPDATE recently_deleted_tasks SET deleted_at={now.AddDays(-age).ToUnixTimeMilliseconds()} WHERE task_id='{id}'");
        SqliteConnection.ClearAllPools();
        var backup = await new BackupService(old.DatabasePath, Path.Combine(_directory, "old-backups"),
            context: new BackupContext("test.identity", "test", "1.2.3.4")).CreateBackupAsync();
        var before = Hash(backup);
        var live = await CreateStoreAsync("live.db", "live_task");

        await CreateService(live.DatabasePath).RestoreBackupAsync(backup);

        Task<long> DateAsync(string id) => ScalarAsync(live.DatabasePath, $"SELECT deleted_at FROM recently_deleted_tasks WHERE task_id='{id}'");
        // The first open is the restored app's; the second is a week later.
        await live.InitializeAsync();
        await new SqliteTaskStore(live.DatabasePath, timeProvider: new LaterClock(TimeSpan.FromDays(6.9))).InitializeAsync();
        Assert.Equal(ages.Keys.Order(), (await DeletedTasksAsync(live)).Select(task => task.Id).Order());
        var newestDate = await DateAsync("task_newest");
        Assert.True(newestDate >= now.ToUnixTimeMilliseconds());
        Assert.Equal((long)TimeSpan.FromDays(middle - newest).TotalMilliseconds, newestDate - await DateAsync("task_middle"));
        Assert.Equal((long)TimeSpan.FromDays(oldest - newest).TotalMilliseconds, newestDate - await DateAsync("task_oldest"));
        Assert.Equal(before, Hash(backup));

        await new TaskApplicationService(live).RestoreRecentlyDeletedTaskAsync("task_oldest");
        Assert.NotNull(await live.GetTaskAsync("task_oldest"));
        // The clean-up still works once the time is over.
        await new SqliteTaskStore(live.DatabasePath, timeProvider: new LaterClock(TimeSpan.FromDays(90))).InitializeAsync();
        Assert.Empty(await DeletedTasksAsync(live));
        Assert.Equal(0, await ScalarAsync(live.DatabasePath, "SELECT COUNT(*) FROM tasks WHERE id='task_newest'"));
    }

    // Version 22 had no Recently deleted list. A deleted cloud task was only marked as deleted.
    [Fact]
    public async Task Version_22_backup_with_old_deletions_restores_and_does_not_bring_them_back()
    {
        var old = await CreateOldComputerStoreAsync();
        await old.DeleteTaskWithPersonalCloudIntentAsync("task_deleted_later", DateTimeOffset.UtcNow.AddDays(-90), 1, OldInstance, OldDevice);
        await ExecuteAsync(old.DatabasePath, "DROP TABLE recently_deleted_tasks; PRAGMA user_version=22;");
        SqliteConnection.ClearAllPools();
        var rows = await CountAsync(old.DatabasePath, "tasks");
        var live = await CreateStoreAsync("live.db", null);

        var result = await CreateService(live.DatabasePath).RestoreBackupAsync(old.DatabasePath);

        Assert.Equal(new RestoreResult(true, 0, 1, SafetyPointCreated: true), result);
        await live.InitializeAsync();
        Assert.Equal(SqliteTaskStore.CurrentSchemaVersion, await ScalarAsync(live.DatabasePath, "PRAGMA user_version"));
        Assert.Equal(rows, await CountAsync(live.DatabasePath, "tasks"));
        Assert.NotNull(await live.GetTaskAsync("task_replicated"));
        Assert.Null(await live.GetTaskAsync("task_deleted_later"));
        Assert.Empty(await DeletedTasksAsync(live));
    }

    [Fact]
    public async Task Waiting_trash_and_held_label_changes_are_reported_and_never_replayed()
    {
        var old = await CreateOldComputerStoreAsync();
        await old.SavePersonalCloudWorkspaceCapabilitiesAsync(OldInstance, true, true);
        string[] ids = ["task_trashed", "task_trash_edited", "task_purged", "task_brought_back", "task_labelled"];
        await old.ApplyPersonalCloudChangePageAsync(OldInstance, OldDevice, PersonalCloudWorkspaceTests.Page(2, tasks: [.. ids.Select(id => CloudTask(id, id, 1))]));
        var deletedAt = DateTimeOffset.UtcNow.AddDays(-40);
        var sequence = 3;
        foreach (var id in ids[..4])
            await old.ApplyPersonalCloudChangePageAsync(OldInstance, OldDevice, DeletedPage(sequence++, id, deletedAt));
        // Delete permanently and Restore on the old computer, then the edits that an older cloud holds back.
        await ExecuteAsync(old.DatabasePath, $"UPDATE recently_deleted_tasks SET deleted_at={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
        Assert.Equal(1, await old.ChangeRecentlyDeletedAsync("task_purged", permanently: true, OldInstance, OldDevice));
        Assert.Equal(1, await old.ChangeRecentlyDeletedAsync("task_brought_back", permanently: false, OldInstance, OldDevice));
        var edit = await new TaskApplicationService(old, () => new() { InstanceId = OldInstance, DeviceId = OldDevice, ServiceOrigin = new Uri("https://synthetic.example.test/"), ArtifactVersion = "test", ConnectedAt = DateTimeOffset.UtcNow })
            .EditTasksAsync(["task_labelled"], new UpdateTaskRequest { TaskId = "task_labelled" }, labels: new TaskLabelChange(["Mine"], []));
        Assert.All(edit.Items, item => Assert.Null(item.Error));
        Assert.True((await old.PreparePersonalCloudLabelQueueAsync(OldInstance, OldDevice, true, true, default)).Deferred);
        Assert.True(await ScalarAsync(old.DatabasePath, "SELECT COUNT(*) FROM personal_cloud_outbox WHERE operation='task.patch' AND device_sequence IS NULL") > 0);
        await ExecuteAsync(old.DatabasePath, $"UPDATE recently_deleted_tasks SET deleted_at={deletedAt.ToUnixTimeMilliseconds()}");
        SqliteConnection.ClearAllPools();
        var backup = await new BackupService(old.DatabasePath, Path.Combine(_directory, "old-backups"),
            context: new BackupContext("test.identity", "test", "1.2.3.4")).CreateBackupAsync();
        var live = await CreateStoreAsync("live.db", null);

        var result = await CreateService(live.DatabasePath).RestoreBackupAsync(backup);

        Assert.Equal((1, 1), (result.UnsentCloudDeletionCount, result.UnsentCloudRestoreCount));
        Assert.True(result.UnsentCloudItemCount >= 1);
        Assert.Contains("1 deletion never reached the cloud", result.Notice, StringComparison.Ordinal);
        Assert.Contains("Connecting deletes it again", result.Notice, StringComparison.Ordinal);
        await live.InitializeAsync();
        await AssertNoOldComputerStateAsync(live.DatabasePath);
        Assert.Equal(["task_trash_edited", "task_trashed"], (await DeletedTasksAsync(live)).Select(task => task.Id).Order(StringComparer.Ordinal));
        Assert.NotNull(await live.GetTaskAsync("task_brought_back"));
        Assert.Null(await live.GetTaskAsync("task_purged"));
        Assert.Contains((await live.GetTaskAsync("task_labelled"))!.Labels, label => label.Name == "Mine");

        // Before Personal Cloud is connected, Restore must show the task again.
        var service = new TaskApplicationService(live);
        await service.RestoreRecentlyDeletedTaskAsync("task_trashed");
        Assert.NotNull(await live.GetTaskAsync("task_trashed"));

        // The cloud still has every task that its own state says, and nothing is sent as the old computer.
        var stamp = PersonalCloudK0Mapper.FormatTimestamp(DateTimeOffset.UtcNow.AddDays(-2));
        string[] deleted = ["task_trashed", "task_trash_edited", "task_purged", "task_brought_back"];
        var cloud = new Cloud([CloudTask("task_replicated", "Replicated", 1), CloudTask("task_deleted_later", "Deleted later", 1), CloudTask("task_labelled", "task_labelled", 1),
            .. deleted.Select(id => CloudTask(id, id, 2, ("deletedAt", stamp)))])
        {
            SupportsTrash = true,
            Tombstones = [.. deleted.Select(id => new { entityKind = "task", entityId = id, entityVersion = 2, deletedAt = stamp, purgeAfter = (string?)null, restorable = true })],
        };
        Assert.Null((await PairAndSyncAsync(live, cloud)).BlockedCode);
        // Only the restore made on this computer is sent. The old computer's waiting restore is not.
        Assert.Equal(["task_brought_back", "task_purged", "task_trash_edited"], (await DeletedTasksAsync(live)).Select(task => task.Id).Order(StringComparer.Ordinal));
        Assert.NotNull(await live.GetTaskAsync("task_trashed"));
        Assert.NotNull(await live.GetTaskAsync("task_labelled"));
        var sent = Assert.Single(cloud.Mutations, mutation => deleted.Contains(mutation.GetProperty("entityId").GetString()));
        Assert.Equal(("task_trashed", "task.restore"), (sent.GetProperty("entityId").GetString(), sent.GetProperty("operation").GetString()));
        Assert.All(cloud.Mutations, mutation => Assert.Equal(NewDevice, mutation.GetProperty("deviceId").GetString()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Waiting_trash_change_from_this_computer_still_refuses_the_restore(bool permanently)
    {
        var store = await CreateOldComputerStoreAsync();
        await store.ApplyPersonalCloudChangePageAsync(OldInstance, OldDevice, DeletedPage(2, "task_replicated", DateTimeOffset.UtcNow));
        var service = CreateService(store.DatabasePath);
        var settled = await service.CreateBackupAsync();
        await store.ChangeRecentlyDeletedAsync("task_replicated", permanently, OldInstance, OldDevice);
        SqliteConnection.ClearAllPools();
        var before = Hash(store.DatabasePath);

        var exception = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => service.RestoreBackupAsync(settled));

        Assert.Equal("pending_intents", exception.Code);
        Assert.Equal(before, Hash(store.DatabasePath));
    }

    // The user deletes a task, the cloud confirms it, and Personal Cloud is then disconnected.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Deleted_cloud_task_restored_without_a_connection_is_visible(bool fromBackup)
    {
        var store = await CreateStoreWithDeletedTaskAsync();
        if (fromBackup)
        {
            var service = CreateService(store.DatabasePath);
            var backup = await service.CreateBackupAsync();
            await store.UpsertTaskAsync(new TaskItem { Id = "task_after_backup", Title = "Later" });
            SqliteConnection.ClearAllPools();
            Assert.False((await service.RestoreBackupAsync(backup)).DetachedFromPersonalCloud);
            await store.InitializeAsync();
        }
        Assert.Null(await store.GetTaskAsync("task_replicated"));

        await new TaskApplicationService(store).RestoreRecentlyDeletedTaskAsync("task_replicated");

        Assert.NotNull(await store.GetTaskAsync("task_replicated"));
        Assert.Contains(await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All }), task => task.Id == "task_replicated");
        Assert.Empty(await DeletedTasksAsync(store));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pairing_the_same_cloud_again_sends_the_restore_and_later_edits(bool hasBaseline)
    {
        var store = await CreateStoreWithDeletedTaskAsync(hasBaseline);
        await RestoreAndEditWithoutConnectionAsync(store);
        var cloud = CloudWithDeletedTask();

        Assert.Null((await PairAndSyncAsync(store, cloud)).BlockedCode);

        var sent = cloud.Mutations.Where(mutation => mutation.GetProperty("entityId").GetString() == "task_replicated").ToArray();
        Assert.Equal(["task.restore", "task.patch"], sent.Select(mutation => mutation.GetProperty("operation").GetString()));
        Assert.Equal((2, NewDevice), (sent[0].GetProperty("baseEntityVersion").GetInt64(), sent[0].GetProperty("deviceId").GetString()));
        Assert.Equal("Edited without a connection", sent[1].GetProperty("payload").GetProperty("fields").GetProperty("title").GetString());
        Assert.Equal("Edited without a connection", (await store.GetTaskAsync("task_replicated"))?.Title);
        Assert.Empty(await DeletedTasksAsync(store));

        // The next sync has nothing left to send.
        var count = cloud.Mutations.Count;
        await SyncAsync(store, cloud);
        Assert.Equal(count, cloud.Mutations.Count);
        Assert.NotNull(await store.GetTaskAsync("task_replicated"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cloud_that_refuses_the_restore_leaves_the_task_until_the_user_decides(bool hasBaseline)
    {
        var store = await CreateStoreWithDeletedTaskAsync(hasBaseline);
        await RestoreAndEditWithoutConnectionAsync(store);
        var cloud = CloudWithDeletedTask();
        cloud.RefuseRestore = true;

        await PairAndSyncAsync(store, cloud);

        Assert.Equal("Edited without a connection", (await store.GetTaskAsync("task_replicated"))?.Title);
        Assert.Equal("task_replicated", Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(OldInstance)).TaskId);

        await store.ResolvePersonalCloudTaskConflictAsync(OldInstance, "task_replicated", keepDesktop: false);
        Assert.Null(await store.GetTaskAsync("task_replicated"));
        Assert.Equal("task_replicated", Assert.Single(await DeletedTasksAsync(store)).Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Another_cloud_receives_the_restored_task_as_a_new_task(bool restoreWhileConnected)
    {
        const string other = "instance_another_cloud_example";
        var store = await CreateStoreWithDeletedTaskAsync();
        if (!restoreWhileConnected) await RestoreAndEditWithoutConnectionAsync(store);
        var cloud = new Cloud { Instance = other };
        Assert.Null((await PairAndSyncAsync(store, cloud)).BlockedCode);
        if (restoreWhileConnected)
        {
            Assert.DoesNotContain(cloud.Mutations, mutation => mutation.GetProperty("entityId").GetString() == "task_replicated");
            Assert.Equal(1, await store.ChangeRecentlyDeletedAsync("task_replicated", permanently: false, other, NewDevice));
            Assert.NotNull(await store.GetTaskAsync("task_replicated"));
            await SyncAsync(store, cloud);
        }

        Assert.NotNull(await store.GetTaskAsync("task_replicated"));
        Assert.Equal("task.createRich", Assert.Single(cloud.Mutations, mutation => mutation.GetProperty("entityId").GetString() == "task_replicated").GetProperty("operation").GetString());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Repeating_task_restored_without_a_connection_keeps_its_rule_and_its_rounds(bool finish, bool hasBaseline)
    {
        var store = await CreateStoreWithDeletedTaskAsync(hasBaseline);
        var tasks = new TaskApplicationService(store);
        await tasks.RestoreRecentlyDeletedTaskAsync("task_replicated");
        var rule = RepeatRule.Weekly([DayOfWeek.Monday, DayOfWeek.Thursday], 2).WithCount(5);
        var restored = await tasks.UpdateTaskAsync(new UpdateTaskRequest { TaskId = "task_replicated", RecurrenceRule = OptionalValue<string?>.Set(rule.ToString()) });
        if (finish) await tasks.SetCompletedAsync("task_replicated", true);
        var nextId = TaskApplicationService.NextRoundId("task_replicated");
        var next = await store.GetTaskAsync(nextId);
        var cloud = CloudWithDeletedTask();

        Assert.Null((await PairAndSyncAsync(store, cloud)).BlockedCode);

        var sent = cloud.Mutations.Where(mutation => mutation.GetProperty("entityId").GetString() == "task_replicated").ToArray();
        Assert.Equal(finish ? ["task.restore", "task.patch", "task.complete"] : ["task.restore", "task.patch"],
            sent.Select(mutation => mutation.GetProperty("operation").GetString()));
        Assert.Equal([2L, 3L, 4L], sent.Select(mutation => mutation.GetProperty("baseEntityVersion").GetInt64()).Concat(finish ? [] : [4L]));
        Assert.Equal(rule.ToString(), sent[1].GetProperty("payload").GetProperty("fields").GetProperty("recurrenceRule").GetString());
        var round = (await store.GetTaskAsync("task_replicated"))!;
        Assert.Equal((rule.ToString(), restored.PlannedOn, finish), (round.RecurrenceRule, round.PlannedOn, round.IsCompleted));
        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(OldInstance));

        // One round is open: the restored one, or the one that finishing it made.
        var created = cloud.Mutations.Where(mutation => mutation.GetProperty("operation").GetString() == "task.createRich").ToArray();
        var open = Assert.Single(await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Open }), task => RepeatRule.IsOpenzaRule(task.RecurrenceRule));
        Assert.Equal(finish ? nextId : "task_replicated", open.Id);
        if (!finish) { Assert.Null(next); Assert.DoesNotContain(created, mutation => mutation.GetProperty("entityId").GetString() == nextId); return; }
        Assert.Equal((rule.ForNextRound().ToString(), next!.PlannedOn), (open.RecurrenceRule, open.PlannedOn));
        Assert.Equal(rule.ForNextRound().ToString(), Assert.Single(created, mutation => mutation.GetProperty("entityId").GetString() == nextId)
            .GetProperty("payload").GetProperty("task").GetProperty("recurrenceRule").GetString());
    }

    [Fact]
    public async Task Finished_task_restored_and_reopened_without_a_connection_is_reopened_in_the_cloud()
    {
        var store = await CreateOldComputerStoreAsync("live.db");
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(OldInstance, true, false);
        var finished = CloudTask("task_finished", "Finished", 1, ("completionState", "completed"), ("completedAt", Stamp));
        await store.ApplyPersonalCloudChangePageAsync(OldInstance, OldDevice, PersonalCloudWorkspaceTests.Page(2, tasks: [finished]));
        await store.ApplyPersonalCloudChangePageAsync(OldInstance, OldDevice, DeletedPage(3, "task_finished", DateTimeOffset.UtcNow));
        var tasks = new TaskApplicationService(store);
        await tasks.RestoreRecentlyDeletedTaskAsync("task_finished");
        await tasks.SetCompletedAsync("task_finished", false);
        var cloud = new Cloud(CloudTask("task_replicated", "Replicated", 1), CloudTask("task_deleted_later", "Deleted later", 1),
            With(finished, ("entityVersion", 2), ("deletedAt", Stamp)))
        {
            Checkpoint = 3, SupportsTrash = true,
            Tombstones = [new { entityKind = "task", entityId = "task_finished", entityVersion = 2, deletedAt = Stamp, purgeAfter = (string?)null, restorable = true }],
        };

        Assert.Null((await PairAndSyncAsync(store, cloud)).BlockedCode);

        Assert.Equal([("task.restore", 2L), ("task.reopen", 3L)], cloud.Mutations.Where(mutation => mutation.GetProperty("entityId").GetString() == "task_finished")
            .Select(mutation => (mutation.GetProperty("operation").GetString()!, mutation.GetProperty("baseEntityVersion").GetInt64())));
        Assert.True((await store.GetTaskAsync("task_finished"))!.IsOpen);
    }

    [Fact]
    public async Task Repeating_task_from_another_computers_backup_repeats_once_on_both_computers()
    {
        var rule = RepeatRule.Daily(2).ToString();
        var today = DateOnly.FromDateTime(DateTime.Now);
        var old = await CreateOldComputerStoreAsync();
        await old.ApplyPersonalCloudChangePageAsync(OldInstance, OldDevice, PersonalCloudWorkspaceTests.Page(2,
            tasks: [CloudTask("task_replicated", "Replicated", 2, ("recurrenceRule", rule), ("plannedAt", null), ("plannedOn", today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)))]));
        SqliteConnection.ClearAllPools();
        var live = await CreateStoreAsync("live.db", null);
        await CreateService(live.DatabasePath).RestoreBackupAsync(old.DatabasePath);
        var restored = (await live.GetTaskAsync("task_replicated"))!;
        Assert.Equal((rule, today), (restored.RecurrenceRule, restored.PlannedOn));

        // Both computers finish the round: this one before it is connected, the old one through the cloud.
        await new TaskApplicationService(live).SetCompletedAsync("task_replicated", true);
        var nextId = TaskApplicationService.NextRoundId("task_replicated");
        Assert.Equal((rule, today.AddDays(2)), ((await live.GetTaskAsync(nextId))!.RecurrenceRule, (await live.GetTaskAsync(nextId))!.PlannedOn));
        var cloud = new Cloud(CloudTask("task_deleted_later", "Deleted later", 1),
            CloudTask("task_replicated", "Replicated", 3, ("recurrenceRule", rule), ("completionState", "completed"), ("completedAt", Stamp)),
            CloudTask(nextId, "Replicated", 1, ("recurrenceRule", rule), ("plannedAt", null), ("plannedOn", today.AddDays(2).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))));

        Assert.Null((await PairAndSyncAsync(live, cloud)).BlockedCode);

        Assert.Equal(nextId, Assert.Single(await live.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Open }), task => RepeatRule.IsOpenzaRule(task.RecurrenceRule)).Id);
        Assert.DoesNotContain(cloud.Mutations, mutation => mutation.GetProperty("entityId").GetString() is { } id && (id == nextId || id == "task_replicated"));
        Assert.Empty(await live.GetPersonalCloudTaskConflictsAsync(OldInstance));
    }

    [Fact]
    public async Task Restores_are_all_sent_when_they_need_more_than_one_upload_pass()
    {
        // 60 restores with one edit each are 120 changes; one pass sends at most 100.
        var store = await CreateOldComputerStoreAsync("live.db");
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(OldInstance, true, false);
        var ids = Enumerable.Range(0, 60).Select(index => $"task_many_{index:00}").ToArray();
        await store.ApplyPersonalCloudChangePageAsync(OldInstance, OldDevice, PersonalCloudWorkspaceTests.Page(2, tasks: [.. ids.Select(id => CloudTask(id, id, 1))]));
        for (var index = 0; index < ids.Length; index++)
            await store.ApplyPersonalCloudChangePageAsync(OldInstance, OldDevice, DeletedPage(3 + index, ids[index], DateTimeOffset.UtcNow));
        var tasks = new TaskApplicationService(store);
        foreach (var id in ids)
        {
            await tasks.RestoreRecentlyDeletedTaskAsync(id);
            await store.UpsertTaskAsync((await store.GetTaskAsync(id))! with { Title = $"Edited {id}" });
        }
        var cloud = new Cloud([CloudTask("task_replicated", "Replicated", 1), CloudTask("task_deleted_later", "Deleted later", 1),
            .. ids.Select(id => CloudTask(id, id, 2, ("deletedAt", Stamp)))])
        {
            Checkpoint = 62, SupportsTrash = true,
            Tombstones = [.. ids.Select(id => (object)new { entityKind = "task", entityId = id, entityVersion = 2, deletedAt = Stamp, purgeAfter = (string?)null, restorable = true })],
        };

        Assert.Null((await PairAndSyncAsync(store, cloud)).BlockedCode);

        Assert.Equal(60, cloud.Mutations.Count(mutation => mutation.GetProperty("operation").GetString() == "task.restore"));
        Assert.Equal(60, cloud.Mutations.Count(mutation => mutation.GetProperty("operation").GetString() == "task.patch"));
        Assert.Empty(await DeletedTasksAsync(store));
        foreach (var id in ids) Assert.Equal($"Edited {id}", (await store.GetTaskAsync(id))?.Title);
    }

    private async Task<SqliteTaskStore> CreateStoreWithDeletedTaskAsync(bool hasBaseline = false)
    {
        var store = await CreateOldComputerStoreAsync("live.db");
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(OldInstance, true, false);
        if (hasBaseline) await ExecuteAsync(store.DatabasePath, "UPDATE personal_cloud_workspace_capabilities SET hydrated=1");
        await new TaskApplicationService(store, () => new()
        {
            InstanceId = OldInstance, DeviceId = OldDevice, ServiceOrigin = new("https://synthetic.example.test/"), ArtifactVersion = "test", ConnectedAt = DateTimeOffset.UtcNow,
        }).DeleteTaskAsync("task_replicated");
        var deletion = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(OldInstance, OldDevice));
        await store.AcknowledgePersonalCloudMutationAsync(OldInstance, OldDevice, PersonalCloudK0Codec.Serialize(new K0MutationReceipt
        {
            ProtocolVersion = 1, Product = "tasks", MutationId = deletion.MutationId, Outcome = "accepted", EntityId = deletion.EntityId,
            EntityVersion = 2, ChangeSeq = 2, ServerAcceptedAt = Stamp,
        }));
        await store.EnsureNoPendingPersonalCloudIntentsAsync();
        SqliteConnection.ClearAllPools();
        Assert.Equal("task_replicated", Assert.Single(await DeletedTasksAsync(store)).Id);
        return store;
    }

    private static async Task RestoreAndEditWithoutConnectionAsync(SqliteTaskStore store)
    {
        await new TaskApplicationService(store).RestoreRecentlyDeletedTaskAsync("task_replicated");
        var task = await store.GetTaskAsync("task_replicated");
        Assert.NotNull(task);
        await store.UpsertTaskAsync(task with { Title = "Edited without a connection" });
    }

    private static Cloud CloudWithDeletedTask() => new(CloudTask("task_replicated", "Replicated", 2, ("deletedAt", Stamp)), CloudTask("task_deleted_later", "Deleted later", 1))
    {
        Checkpoint = 1, SupportsTrash = true,
        Tombstones = [new { entityKind = "task", entityId = "task_replicated", entityVersion = 2, deletedAt = Stamp, purgeAfter = (string?)null, restorable = true }],
    };

    private static Task<IReadOnlyList<TaskItem>> DeletedTasksAsync(SqliteTaskStore store) =>
        store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Deleted, IncludeSubtasks = true });

    private static string DeletedPage(long sequence, string id, DateTimeOffset deletedAt) => PersonalCloudK0Codec.Serialize(new
    {
        protocolVersion = 1, product = "tasks", nextCheckpoint = sequence,
        changes = new[]
        {
            new
            {
                protocolVersion = 1, product = "tasks", changeSeq = sequence, mutationId = $"mutation_delete_{sequence}", operation = "task.deleted", entityKind = "task",
                entityId = id, entityVersion = 2, serverAcceptedAt = Stamp,
                payload = new { task = new { id, deletedAt = PersonalCloudK0Mapper.FormatTimestamp(deletedAt) }, restorable = true },
            },
        },
    });

    private sealed class LaterClock(TimeSpan later) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + later;
    }

    private static async Task<TaskItem> LinkTodoistTaskAsync(SqliteTaskStore store, string remoteId, string? recurrence = null)
    {
        await store.SetIntegrationConfiguredAsync(IntegrationIds.Todoist, true);
        await store.UpsertProviderSourceItemAsync(new()
        {
            Id = $"source_{remoteId}", IntegrationId = IntegrationIds.Todoist, ProviderConnectionId = "todoist_default",
            ExternalId = remoteId, ProviderTaskId = remoteId, Title = "From Todoist", PlannedOn = new(2030, 1, 2), RecurrenceRule = recurrence,
            LastSeenAt = DateTimeOffset.UtcNow.AddDays(-1),
        });
        var task = (await store.AdoptProviderSourceItemAsync($"source_{remoteId}", "space_test"))!;
        return (await store.GetTaskAsync(task.Id))!;
    }

    private static TaskItem TodoistTask(string remoteId, string? recurrence = null) => new()
    {
        Id = $"provider_{remoteId}", IntegrationId = IntegrationIds.Todoist, ExternalId = remoteId,
        Title = "From Todoist", PlannedOn = new(2030, 1, 2), RecurrenceRule = recurrence,
    };

    private static TaskItem Change(TaskItem task, string change) => change switch
    {
        ProviderWriteTypes.Completion => task with { CompletionState = TaskCompletionState.Completed, CompletedAt = DateTimeOffset.UtcNow },
        ProviderWriteTypes.DateUpdate => task with { PlannedOn = new(2030, 5, 6), PlannedAt = null },
        ProviderWriteTypes.TitleUpdate => task with { Title = "New title" },
        _ => task with { PlannedOn = null, PlannedAt = null },
    };

    // Queues what the app queues when the user edits a linked task.
    private static async Task ChangeAsync(SqliteTaskStore store, TaskItem task, Func<TaskItem, TaskItem> change)
    {
        var (updated, now) = (change(task), DateTimeOffset.UtcNow);
        await store.UpsertTaskWithPendingUpdatesAsync(updated,
            updated.IsCompleted == task.IsCompleted ? null : ProviderWriteBackPlanner.CreateCompletion(task, updated.IsCompleted, now),
            ProviderWriteBackPlanner.CreateDateUpdate(task, updated, now), ProviderWriteBackPlanner.CreateTitleUpdate(task, updated, now));
    }

    private static void AssertSameValues(TaskItem expected, TaskItem actual) => Assert.Equal(
        (expected.Title, expected.IsCompleted, expected.PlannedOn, expected.PlannedAt), (actual.Title, actual.IsCompleted, actual.PlannedOn, actual.PlannedAt));

    private static async Task<PersonalCloudSyncResult> PairAndSyncAsync(SqliteTaskStore store, Cloud cloud)
    {
        var http = new HttpClient(cloud);
        var identity = new PersonalCloudDeviceIdentityClient(http, new InMemoryCredentialStore());
        var origin = new Uri("https://synthetic.example.test/");
        await identity.PairAsync(origin, "synthetic-one-time-grant-123456789", "New computer", false);
        await store.BeginPersonalCloudInitialSyncAsync(cloud.Instance, cloud.Device);
        return await SyncAsync(store, cloud, http, identity);
    }

    private static async Task<PersonalCloudSyncResult> SyncAsync(SqliteTaskStore store, Cloud cloud, HttpClient? http = null, PersonalCloudDeviceIdentityClient? identity = null)
    {
        var origin = new Uri("https://synthetic.example.test/");
        http ??= new HttpClient(cloud);
        if (identity is null)
        {
            identity = new(http, new InMemoryCredentialStore());
            await identity.PairAsync(origin, "synthetic-one-time-grant-123456789", "New computer", false);
        }
        return await new PersonalCloudSetupService(null!, "test", connectionStore: new Connection(new()
        {
            ServiceOrigin = origin, InstanceId = cloud.Instance, DeviceId = cloud.Device, ArtifactVersion = "test", ConnectedAt = DateTimeOffset.UtcNow,
        }), deviceIdentity: identity, syncHttp: http, taskStore: store).SyncAsync();
    }

    private async Task<SqliteTaskStore> CreateStoreAsync(string name, string? taskId)
    {
        Directory.CreateDirectory(_directory);
        var store = new SqliteTaskStore(Path.Combine(_directory, name));
        await store.InitializeAsync();
        if (taskId is not null) await store.UpsertTaskAsync(new TaskItem { Id = taskId, Title = "Live" });
        SqliteConnection.ClearAllPools();
        return store;
    }

    private async Task<SqliteTaskStore> CreateOldComputerStoreAsync(string name = "old-computer.db")
    {
        var store = await CreateStoreAsync(name, null);
        await store.ApplyPersonalCloudChangePageAsync(OldInstance, OldDevice, PersonalCloudWorkspaceTests.Page(1,
            [PersonalCloudWorkspaceTests.Space()], [PersonalCloudWorkspaceTests.Project()],
            [CloudTask("task_replicated", "Replicated", 1), CloudTask("task_deleted_later", "Deleted later", 1)]));
        await CompleteInitialSyncAsync(store, OldInstance, OldDevice);
        return store;
    }

    private async Task<string> CreateOldComputerBackupAsync()
    {
        var store = await CreateOldComputerStoreAsync();
        SqliteConnection.ClearAllPools();
        return await new BackupService(store.DatabasePath, Path.Combine(_directory, "old-computer-backups"),
            context: new BackupContext("test.identity", "test", "1.2.3.4")).CreateBackupAsync();
    }

    private static async Task CompleteInitialSyncAsync(SqliteTaskStore store, string instanceId, string deviceId)
    {
        await store.BeginPersonalCloudInitialSyncAsync(instanceId, deviceId);
        await store.SetPersonalCloudInitialSyncPhaseAsync(instanceId, deviceId, PersonalCloudInitialSyncPhase.Complete);
        SqliteConnection.ClearAllPools();
    }

    private BackupService CreateService(string databasePath) => new(databasePath, Path.Combine(_directory, "backups"),
        context: new BackupContext("test.identity", "test", "1.2.3.4"));

    // Looks in every Personal Cloud table, so a table added later cannot be missed here.
    private static async Task AssertNoOldComputerStateAsync(string path)
    {
        await using var connection = Open(path);
        var tables = new List<string>();
        var list = connection.CreateCommand();
        list.CommandText = """
            SELECT m.name FROM sqlite_master m WHERE m.type='table' AND m.name LIKE 'personal_cloud_%'
              AND EXISTS(SELECT 1 FROM pragma_table_info(m.name) WHERE name='device_id')
            """;
        await using (var reader = await list.ExecuteReaderAsync())
            while (await reader.ReadAsync()) tables.Add(reader.GetString(0));
        Assert.Contains("personal_cloud_outbox", tables);
        foreach (var table in tables)
        {
            var count = connection.CreateCommand();
            count.CommandText = $"SELECT COUNT(*) FROM {table} WHERE device_id=@device";
            count.Parameters.AddWithValue("@device", OldDevice);
            Assert.True(Convert.ToInt64(await count.ExecuteScalarAsync(), CultureInfo.InvariantCulture) == 0, table);
        }
        foreach (var table in new[] { "personal_cloud_outbox", "personal_cloud_task_conflicts", "personal_cloud_provider_commands", "personal_cloud_workspace_capabilities" })
            Assert.True(await CountAsync(path, table) == 0, table);
    }

    private static Task<long> CountAsync(string path, string table) => ScalarAsync(path, $"SELECT COUNT(*) FROM {table}");

    private static async Task<long> ScalarAsync(string path, string sql)
    {
        await using var connection = Open(path);
        return await ScalarAsync(connection, sql);
    }

    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static async Task<List<string>> ReadAsync(SqliteConnection connection, string sql)
    {
        var values = new List<string>();
        var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) values.Add(reader.GetString(0));
        return values;
    }

    private static async Task ExecuteAsync(string path, string sql)
    {
        await using var connection = Open(path);
        await RunAsync(connection, sql);
    }

    private static async Task RunAsync(SqliteConnection connection, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private void AssertNoTemporaryFiles() => Assert.Empty(Directory.GetFiles(_directory, "*.tmp*"));
    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static object CloudTask(string id, string title, long version, params (string Name, object? Value)[] changes) =>
        With(PersonalCloudWorkspaceTests.TaskRecord(id, version), [("title", title), .. changes]);

    private static object Deleted(object record) => With(record, ("deletedAt", Stamp));

    private static object Label(string id, long version, string? deletedAt) =>
        new { id, name = id, spaceId = "space_test", entityVersion = version, deletedAt };

    private static object With(object record, params (string Name, object? Value)[] changes)
    {
        using var document = JsonDocument.Parse(PersonalCloudK0Codec.Serialize(record));
        var fields = document.RootElement.EnumerateObject().ToDictionary(item => item.Name, item => (object?)item.Value.Clone());
        foreach (var (name, value) in changes) fields[name] = value;
        return fields;
    }

    private sealed class RecordingTodoist(params TaskItem[] tasks) : ITaskDateUpdateProvider, ITaskTitleUpdateProvider
    {
        public List<string> Writes { get; } = [];
        public string IntegrationId => IntegrationIds.Todoist;
        public Task<ProviderSnapshot> FetchSnapshotAsync(CancellationToken cancellationToken = default) => Task.FromResult(new ProviderSnapshot(tasks, [], []));
        public Task CompleteTaskAsync(PendingCompletion completion, CancellationToken cancellationToken = default) => Record($"{completion.ProviderTaskId} completed={completion.Completed}");
        public Task UpdateTaskDateAsync(PendingTaskDateUpdate update, CancellationToken cancellationToken = default) => Record($"{update.ProviderTaskId} date={update.PlannedOn:yyyy-MM-dd}");
        public Task UpdateTaskTitleAsync(PendingTaskTitleUpdate update, CancellationToken cancellationToken = default) => Record($"{update.ProviderTaskId} title={update.Title}");
        private Task Record(string id) { Writes.Add(id); return Task.CompletedTask; }
    }

    private sealed class InlineProgress(Action<RestoreStage> report) : IProgress<RestoreStage>
    {
        public void Report(RestoreStage value) => report(value);
    }

    private sealed class Connection(PersonalCloudConnectionProfile profile) : IPersonalCloudConnectionStore
    {
        public PersonalCloudConnectionProfile? Load() => profile;
        public Task SaveAsync(PersonalCloudConnectionProfile connection, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ClearAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class Cloud(params object[] tasks) : HttpMessageHandler
    {
        private static readonly string[] EmptySections = "taskLabels sourceDescriptors externalCommands scopes catalog intents routes".Split(' ');
        private object[] _tasks = tasks;
        public long Checkpoint { get; init; } = 9;
        public string Instance { get; init; } = OldInstance;
        public bool SupportsTrash { get; init; }
        public bool SupportsObservations { get; init; }
        public bool RefuseRestore { get; set; }
        public List<JsonElement> Mutations { get; } = [];
        public string Device { get; init; } = NewDevice;
        public object[] Spaces { get; init; } = [PersonalCloudWorkspaceTests.Space()];
        public object[] Projects { get; init; } = [PersonalCloudWorkspaceTests.Project()];
        public object[] Labels { get; init; } = [];
        public object[] Tombstones { get; set; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/auth/pair":
                    return Json($$"""{"protocolVersion":1,"instanceId":"{{Instance}}","deviceId":"{{Device}}","refreshCredential":"synthetic-refresh-123456789012345","capabilities":["desktop_sync"],"refreshExpiresAt":"2099-01-01T00:00:00Z"}""");
                case "/auth/device/token":
                    return Json("""{"protocolVersion":1,"accessToken":"synthetic-access-123456789012345","expiresAt":"2099-01-01T00:00:00Z","capabilities":["desktop_sync"]}""");
                case "/health":
                    var schema = SupportsTrash ? 31 : 29;
                    var trash = SupportsTrash ? ""","projectMove":{"protocolVersion":1},"taskTrash":{"protocolVersion":1}""" : "";
                    if (SupportsObservations)
                        trash += ""","providerObservedReopen":{"protocolVersion":1},"providerObservedCompletion":{"protocolVersion":1},"sourceUnlink":{"protocolVersion":1}""";
                    return Json($$$"""{"status":"ok","protocolVersion":1,"product":"tasks","artifactVersion":"test","schemaVersion":{{{schema}}},"capabilities":{"workspace":{"protocolVersion":1,"path":"/v1/tasks/mutations","schemaVersion":{{{schema}}}},"labelSpaces":{"protocolVersion":1}{{{trash}}}}}""");
                case "/sync/bootstrap":
                    var snapshot = EmptySections.ToDictionary(name => name, _ => (object)Array.Empty<object>());
                    snapshot["spaces"] = Spaces;
                    snapshot["projects"] = Projects;
                    snapshot["labels"] = Labels;
                    snapshot["tombstones"] = Tombstones;
                    snapshot["tasks"] = _tasks;
                    return Json(PersonalCloudK0Codec.Serialize(new { protocolVersion = 1, product = "tasks", checkpoint = Checkpoint, snapshot }));
                case "/sync/changes":
                    return Json($$"""{"protocolVersion":1,"product":"tasks","changes":[],"nextCheckpoint":{{Checkpoint}}}""");
                case "/sync/checkpoints":
                    return Json($$"""{"protocolVersion":1,"product":"tasks","deviceId":"{{Device}}","acknowledgedCheckpoint":{{Checkpoint}}}""");
                case "/sync/initial-status":
                    return Json($$"""{"protocolVersion":1,"accepted":true,"updatedAt":"{{Stamp}}"}""");
                case "/v1/tasks/mutations":
                    using (var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)))
                    {
                        var mutation = document.RootElement.Clone();
                        Mutations.Add(mutation);
                        if (mutation.GetProperty("operation").GetString() == "task.restore")
                        {
                            if (RefuseRestore) return Json("""{"error":{"code":"invalid_transition","retryable":false}}""", HttpStatusCode.Conflict);
                            var id = mutation.GetProperty("entityId").GetString();
                            Tombstones = [.. Tombstones.Where(item => JsonSerializer.SerializeToElement(item).GetProperty("entityId").GetString() != id)];
                            _tasks = [.. _tasks.Select(task => ((Dictionary<string, object?>)task)["id"]!.ToString() == id ? With(task, ("deletedAt", null), ("entityVersion", 3)) : task)];
                        }
                        if (mutation.GetProperty("operation").GetString() == "task.patch")
                        {
                            var id = mutation.GetProperty("entityId").GetString();
                            var fields = mutation.GetProperty("payload").GetProperty("fields").EnumerateObject().Select(field => (field.Name, (object?)field.Value.Clone()))
                                .Append(("entityVersion", mutation.GetProperty("baseEntityVersion").GetInt64() + 1)).ToArray();
                            _tasks = [.. _tasks.Select(task => ((Dictionary<string, object?>)task)["id"]!.ToString() == id ? With(task, fields) : task)];
                        }
                        if (mutation.GetProperty("operation").GetString() is "task.complete" or "task.reopen")
                        {
                            var id = mutation.GetProperty("entityId").GetString();
                            var completedAt = mutation.GetProperty("payload").TryGetProperty("completedAt", out var at) ? at.GetString() : null;
                            _tasks = [.. _tasks.Select(task => ((Dictionary<string, object?>)task)["id"]!.ToString() == id ? With(task, ("completionState", completedAt is null ? "open" : "completed"),
                                ("completedAt", completedAt), ("entityVersion", mutation.GetProperty("baseEntityVersion").GetInt64() + 1)) : task)];
                        }
                        var version = mutation.GetProperty("baseEntityVersion");
                        return Json(JsonSerializer.Serialize(new
                        {
                            protocolVersion = 1, product = "tasks", mutationId = mutation.GetProperty("mutationId").GetString(), outcome = "accepted",
                            entityId = mutation.GetProperty("entityId").GetString(),
                            entityVersion = (version.ValueKind == JsonValueKind.Null ? 0 : version.GetInt64()) + 1,
                            changeSeq = 9 + Mutations.Count, serverAcceptedAt = Stamp,
                        }), HttpStatusCode.Created);
                    }
                default:
                    throw new InvalidOperationException(request.RequestUri.AbsolutePath);
            }
        }

        private static HttpResponseMessage Json(string value, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(value, Encoding.UTF8, "application/json") };
    }

    public void Dispose() => TestDirectory.Delete(_directory);
}
