using System.Text.Json;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Tests;

public sealed partial class RecentlyDeletedStoreTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Remote_purge_keeps_a_restored_task_until_the_cloud_version_is_chosen(bool bootstrapped, bool parkedFirst)
    {
        var store = await TrashedStoreAsync(bootstrapped);
        await store.ChangeRecentlyDeletedAsync("task_test", permanently: false, Instance, Device);
        var restore = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        if (parkedFirst) Assert.True(await store.ParkPersonalCloudTaskConflictAsync(restore));

        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Trash(3, "task_test", 3, "purged"));

        Assert.NotNull(await store.GetTaskAsync("task_test"));
        if (!parkedFirst) Assert.True(await store.ParkRejectedPersonalCloudTaskAsync(restore, "invalid_transition", default));
        Assert.NotNull(await store.GetTaskAsync("task_test"));
        var conflict = Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.False(conflict.CanKeepDesktop);
        Assert.Equal("Example", conflict.Title);
        Assert.Contains("also removes it from this device", conflict.ResolutionNotice, StringComparison.Ordinal);

        await store.ResolvePersonalCloudTaskConflictAsync(Instance, "task_test", keepDesktop: false);

        await AssertPurgedAsync(store);
        Assert.Equal(3L, await ScalarAsync(store, "SELECT entity_version FROM personal_cloud_tombstones WHERE entity_id='task_test'"));
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device,
            PersonalCloudWorkspaceTests.Page(4, tasks: [PersonalCloudWorkspaceTests.TaskRecord("task_later")]));
        await store.InitializeAsync();
        await AssertPurgedAsync(store);
        await BootstrapAsync(store, false, 9, [PersonalCloudWorkspaceTests.Space()], [PersonalCloudWorkspaceTests.Project()],
            [PersonalCloudWorkspaceTests.TaskRecord("task_later")], [Tombstone("task_test", 3, Timestamp(_clock.Now), false)]);
        await store.StageUnpublishedTasksForPersonalCloudAsync(Instance, Device);
        await AssertPurgedAsync(store);
        Assert.DoesNotContain(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device), entry => entry.EntityId == "task_test");
    }

    [Fact]
    public async Task Remote_delete_and_purge_keep_an_unsent_edit_visible_until_the_cloud_version_is_chosen()
    {
        var store = await CloudStoreAsync();
        var edit = await EditAsync(store, "My unsent title");

        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Deleted(2, "task_test", 2));
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Trash(3, "task_test", 3, "purged"));

        Assert.Equal("My unsent title", (await store.GetTaskAsync("task_test"))!.Title);
        Assert.True(await store.ParkPersonalCloudTaskConflictAsync(edit));
        Assert.Equal(0, await store.AutoResolvePersonalCloudTaskConflictsAsync(Instance));
        Assert.Equal("My unsent title", (await store.GetTaskAsync("task_test"))!.Title);
        await store.ResolvePersonalCloudTaskConflictAsync(Instance, "task_test", keepDesktop: false);
        await AssertPurgedAsync(store);
        Assert.Equal(0, await store.GetDeferredPersonalCloudChangeCountAsync(Instance));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_rejected_local_purge_never_brings_the_task_back_from_a_stale_record(bool bootstrapped)
    {
        var store = await TrashedStoreAsync(bootstrapped);
        await store.ChangeRecentlyDeletedAsync("task_test", permanently: true, Instance, Device);
        var purge = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        Assert.True(await store.ParkRejectedPersonalCloudTaskAsync(purge, "invalid_transition", default));

        await store.ResolvePersonalCloudTaskConflictAsync(Instance, "task_test", keepDesktop: false);

        await AssertPurgedAsync(store);
    }

    [Theory]
    [InlineData("bootstrap")]
    [InlineData("feed")]
    [InlineData("own")]
    [InlineData("own-restored-before-ack")]
    public async Task A_restore_rejected_after_expiry_deletes_the_task_again(string origin)
    {
        var store = origin.StartsWith("own", StringComparison.Ordinal) ? await CloudStoreAsync() : await TrashedStoreAsync(origin == "bootstrap");
        if (origin == "own") await AcknowledgeAsync(store, await DeleteLocallyAsync(store, "task_test", 1), 2, 2);
        if (origin == "own-restored-before-ack")
        {
            var delete = await DeleteLocallyAsync(store, "task_test", 1);
            await store.ChangeRecentlyDeletedAsync("task_test", permanently: false, Instance, Device);
            await AcknowledgeAsync(store, delete, 2, 2);
        }
        else
        {
            _clock.Now += TimeSpan.FromDays(29);
            await store.ChangeRecentlyDeletedAsync("task_test", permanently: false, Instance, Device);
        }
        _clock.Now += TimeSpan.FromDays(31);
        var restore = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        Assert.Equal("task.restore", restore.Operation);
        Assert.True(await store.ParkRejectedPersonalCloudTaskAsync(restore, "invalid_transition", default));
        Assert.NotNull(await store.GetTaskAsync("task_test"));

        await store.ResolvePersonalCloudTaskConflictAsync(Instance, "task_test", keepDesktop: false);

        Assert.Null(await store.GetTaskAsync("task_test"));
        Assert.Empty(await DeletedAsync(store));
        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        await store.InitializeAsync();
        await AssertPurgedAsync(store);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_rejected_restore_returns_an_unexpired_task_to_recently_deleted_with_its_cloud_date(bool bootstrapped)
    {
        var store = await TrashedStoreAsync(bootstrapped);
        var deletedAt = _clock.Now.ToUnixTimeMilliseconds();
        await store.ChangeRecentlyDeletedAsync("task_test", permanently: false, Instance, Device);
        var restore = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        // Deleting the restored task again must not extend the period the cloud is counting.
        _clock.Now += TimeSpan.FromDays(2);
        await DeleteLocallyAsync(store, "task_test", 3);
        Assert.True(await store.ParkPersonalCloudTaskConflictAsync(restore));

        await store.ResolvePersonalCloudTaskConflictAsync(Instance, "task_test", keepDesktop: false);

        Assert.Null(await store.GetTaskAsync("task_test"));
        Assert.Equal("task_test", Assert.Single(await DeletedAsync(store)).Id);
        Assert.Equal(deletedAt, await ScalarAsync(store, "SELECT deleted_at FROM recently_deleted_tasks WHERE task_id='task_test'"));
        await store.ChangeRecentlyDeletedAsync("task_test", permanently: false, Instance, Device);
        using var again = JsonDocument.Parse(Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device)).CanonicalJson);
        Assert.Equal(2, again.RootElement.GetProperty("baseEntityVersion").GetInt64());
    }

    [Fact]
    public async Task Startup_purge_rechecks_each_row_before_deleting_it()
    {
        var store = Store(); await store.InitializeAsync();
        var service = new TaskApplicationService(store);
        string[] ids = ["expired_first", "expired_restored", "expired_pending", "expired_newer"];
        foreach (var id in ids)
        {
            await store.UpsertTaskAsync(new TaskItem { Id = id, Title = "Synthetic" });
            await service.DeleteTaskAsync(id);
        }
        await ExecuteAsync(store, """
            CREATE TRIGGER synthetic_change AFTER DELETE ON tasks WHEN OLD.id='expired_first' BEGIN
              DELETE FROM recently_deleted_tasks WHERE task_id='expired_restored';
              INSERT INTO personal_cloud_task_conflicts(mutation_id,instance_id,device_id,entity_id,device_sequence,canonical_json)
                VALUES('synthetic','i','d','expired_pending',1,'{}');
              UPDATE recently_deleted_tasks SET deleted_at=deleted_at+100*86400000 WHERE task_id='expired_newer';
            END
            """);
        _clock.Now += TimeSpan.FromDays(31);

        await Store().InitializeAsync();

        Assert.Equal(0L, await ScalarAsync(store, "SELECT COUNT(*) FROM tasks WHERE id='expired_first'"));
        Assert.Equal(3L, await ScalarAsync(store, "SELECT COUNT(*) FROM tasks WHERE id LIKE 'expired_%'"));
    }

    [Fact]
    public async Task Startup_purge_keeps_a_task_another_process_restores_after_the_rows_are_selected()
    {
        var store = Store(); await store.InitializeAsync();
        await store.UpsertTaskAsync(new TaskItem { Id = "expired", Title = "Synthetic" });
        await new TaskApplicationService(store).DeleteTaskAsync("expired");
        _clock.Now += TimeSpan.FromDays(31);
        await using var other = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=False");
        await other.OpenAsync();
        SqliteTransaction? restoring = null;
        Task? commit = null;
        // The first clock read is the purge's cutoff, just before it selects expired rows. The other
        // process restores the task in a transaction that commits only after that selection.
        _clock.OnRead = () =>
        {
            _clock.OnRead = null;
            restoring = other.BeginTransaction(deferred: false);
            var command = other.CreateCommand(); command.Transaction = restoring;
            command.CommandText = "DELETE FROM recently_deleted_tasks WHERE task_id='expired'";
            Assert.Equal(1, command.ExecuteNonQuery());
            commit = Task.Run(async () => { await Task.Delay(500); restoring.Commit(); });
        };

        await Store().InitializeAsync();

        Assert.NotNull(commit);
        await commit;
        Assert.NotNull(await store.GetTaskAsync("expired"));
    }

    [Theory]
    [InlineData("unsent")]
    [InlineData("conflict")]
    public async Task Delete_permanently_refuses_and_empty_skips_a_task_with_an_unsettled_change(string state)
    {
        var store = await CloudStoreAsync("task_test", "task_settled");
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Deleted(2, "task_settled", 2));
        var delete = await DeleteLocallyAsync(store, "task_test", version: 1);
        if (state == "conflict") Assert.True(await store.ParkPersonalCloudTaskConflictAsync(delete));
        var service = new TaskApplicationService(store, Profile);

        var refused = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() =>
            service.ChangeRecentlyDeletedAsync("task_test", permanently: true));

        Assert.Equal("pending_intents", refused.Code);
        Assert.Contains("Nothing was deleted", refused.Message, StringComparison.Ordinal);
        Assert.Equal(2, (await DeletedAsync(store)).Count);
        var kept = new List<string>();
        Assert.Equal(1, await service.ChangeRecentlyDeletedAsync(null, permanently: true, visibleIds: ["task_test", "task_settled"], keptIds: kept));
        Assert.Equal(["task_test"], kept);
        Assert.Equal("task_test", Assert.Single(await DeletedAsync(store)).Id);
        Assert.Equal("task_settled", Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device),
            entry => entry.Operation == "task.purge").EntityId);
        Assert.Equal(0L, await ScalarAsync(store,
            "SELECT COUNT(*) FROM personal_cloud_task_conflicts WHERE json_extract(canonical_json,'$.operation')='task.purge'"));
    }

    [Theory]
    [InlineData("unsent")]
    [InlineData("conflict")]
    [InlineData("disconnected")]
    public async Task Permanent_delete_of_a_live_task_refuses_an_unsettled_change(string state)
    {
        var store = await CloudStoreAsync();
        var edit = await EditAsync(store, "Unsettled title");
        if (state != "unsent") Assert.True(await store.ParkPersonalCloudTaskConflictAsync(edit));
        var service = state == "disconnected" ? new TaskApplicationService(store) : new TaskApplicationService(store, Profile);

        var refused = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() =>
            service.DeleteTaskSubtreeWithSummaryAsync("task_test", permanently: true));

        Assert.Equal("pending_intents", refused.Code);
        Assert.Equal("Unsettled title", (await store.GetTaskAsync("task_test"))!.Title);
        Assert.Equal(0L, await ScalarAsync(store, """
            SELECT (SELECT COUNT(*) FROM personal_cloud_outbox WHERE operation IN ('task.delete','task.purge'))
              + (SELECT COUNT(*) FROM personal_cloud_task_conflicts WHERE json_extract(canonical_json,'$.operation') IN ('task.delete','task.purge'))
            """));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Label_scope_arriving_by_sync_leaves_a_deleted_task_alone(bool ownEcho)
    {
        object Label(string? space, long version) => new { id = "label_test", name = "Example label", spaceId = space, entityVersion = version, deletedAt = (string?)null };
        var store = Store(); await store.InitializeAsync();
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, true);
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, PersonalCloudWorkspaceTests.Page(1,
            [PersonalCloudWorkspaceTests.Space(), PersonalCloudWorkspaceTests.Space("space_other", name: "Other")], [PersonalCloudWorkspaceTests.Project()],
            [PersonalCloudWorkspaceTests.TaskRecord(), PersonalCloudWorkspaceTests.TaskRecord("task_live")], labels: [Label(null, 1)]));
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Deleted(2, "task_test", 2));
        var mutationId = "mutation_label_scope";
        if (ownEcho)
        {
            await store.ChangeLabelScopeAsync(new LabelItem { Id = "label_test", Name = "Example label", SpaceId = "space_other" },
                force: true, cloud: Profile());
            var entry = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
            mutationId = entry.MutationId;
            await AcknowledgeAsync(store, entry, 2, 3);
        }

        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Change(3, mutationId, "workspace.changed", "workspace", "label_test", 2, new
        {
            spaces = Array.Empty<object>(), projects = Array.Empty<object>(), catalog = Array.Empty<object>(), intents = Array.Empty<object>(),
            routes = Array.Empty<object>(), labels = new[] { Label("space_other", 2) },
            tasks = new[] { With(PersonalCloudWorkspaceTests.TaskRecord("task_live", 2), ("labels", Array.Empty<object>())) },
        }));

        Assert.Empty((await store.GetTaskAsync("task_live"))!.Labels);
        const string links = "SELECT COUNT(*) FROM task_labels WHERE label_id='label_test'";
        Assert.Equal(1L, await ScalarAsync(store, links + " AND task_id='task_test'"));
        await store.ChangeRecentlyDeletedAsync("task_test", permanently: false, Instance, Device);
        Assert.Equal(0L, await ScalarAsync(store, links));
    }

    private async Task<SqliteTaskStore> TrashedStoreAsync(bool bootstrapped)
    {
        var store = await CloudStoreAsync();
        var now = Timestamp(_clock.Now);
        if (bootstrapped)
            await BootstrapAsync(store, false, 2, [PersonalCloudWorkspaceTests.Space()], [PersonalCloudWorkspaceTests.Project()],
                [With(PersonalCloudWorkspaceTests.TaskRecord(version: 2), ("deletedAt", now))], [Tombstone("task_test", 2, now, true)]);
        else
            await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Deleted(2, "task_test", 2));
        Assert.Single(await DeletedAsync(store));
        return store;
    }

    private static async Task<PersonalCloudK1OutboxEntry> EditAsync(SqliteTaskStore store, string title)
    {
        await store.PatchTaskWithPersonalCloudIntentAsync("task_test", new Dictionary<string, object?> { ["title"] = title },
            (await store.GetTaskAsync("task_test"))!.Revision, Instance, Device);
        return Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
    }

    private static async Task AssertPurgedAsync(SqliteTaskStore store)
    {
        Assert.Null(await store.GetTaskAsync("task_test"));
        Assert.Empty(await DeletedAsync(store));
        Assert.Equal(0L, await ScalarAsync(store, "SELECT COUNT(*) FROM tasks WHERE id='task_test'"));
        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
    }
}
