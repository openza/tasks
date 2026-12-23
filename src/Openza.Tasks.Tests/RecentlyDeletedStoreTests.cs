using System.Text.Json;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Core.Sync;

namespace Openza.Tasks.Tests;

public sealed partial class RecentlyDeletedStoreTests : IDisposable
{
    private const string Instance = "instance_workspace_test";
    private const string Device = "device_workspace_test";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"openza-trash-{Guid.NewGuid():N}");
    private readonly Clock _clock = new(DateTimeOffset.UtcNow);

    [Theory]
    [InlineData("missing")]
    [InlineData("adopted")]
    public async Task Permanent_delete_clears_provider_references_kept_while_the_task_was_in_the_trash(string state)
    {
        var store = await CloudStoreAsync();
        await AcknowledgeAsync(store, await DeleteLocallyAsync(store, "task_test", version: 1), 2, 2);
        await AddReferencesAsync(store, "task_test", state);

        Assert.Equal(1, await store.ChangeRecentlyDeletedAsync("task_test", permanently: true, Instance, Device));

        await AssertReferencesClearedAsync(store, "task_test");
    }

    [Fact]
    public async Task Remote_purge_clears_provider_references_and_later_changes_still_apply()
    {
        var store = await CloudStoreAsync();
        await AddReferencesAsync(store, "task_test", "missing");
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Deleted(2, "task_test", 2));

        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Trash(3, "task_test", 3, "purged"));

        await AssertReferencesClearedAsync(store, "task_test");
        Assert.Empty(await DeletedAsync(store));
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device,
            PersonalCloudWorkspaceTests.Page(4, tasks: [PersonalCloudWorkspaceTests.TaskRecord("task_later")]));
        Assert.NotNull(await store.GetTaskAsync("task_later"));
    }

    [Fact]
    public async Task Startup_purge_clears_provider_references_after_thirty_days()
    {
        var store = await CloudStoreAsync();
        await AddReferencesAsync(store, "task_test", "missing");
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Deleted(2, "task_test", 2));
        _clock.Now += TimeSpan.FromDays(31);

        await Store().InitializeAsync();

        await AssertReferencesClearedAsync(store, "task_test");
    }

    [Fact]
    public async Task Recently_deleted_lists_and_keeps_a_task_until_the_thirty_day_cutoff()
    {
        var store = Store(); await store.InitializeAsync();
        await store.UpsertTaskAsync(new TaskItem { Id = "expiring", Title = "Synthetic" });
        await new TaskApplicationService(store).DeleteTaskAsync("expiring");
        var deletedAt = _clock.Now;

        _clock.Now = deletedAt.AddDays(30).AddMinutes(-1);
        await store.InitializeAsync();
        Assert.Single(await DeletedAsync(store));

        _clock.Now = deletedAt.AddDays(30).AddMinutes(1);
        Assert.Empty(await DeletedAsync(store));
        Assert.Equal(0, await store.ChangeRecentlyDeletedAsync("expiring", permanently: false));
        Assert.Equal(1L, await ScalarAsync(store, "SELECT COUNT(*) FROM tasks WHERE id='expiring'"));
        await store.InitializeAsync();
        Assert.Equal(0L, await ScalarAsync(store, "SELECT COUNT(*) FROM tasks WHERE id='expiring'"));
    }

    [Fact]
    public async Task Startup_purge_opens_the_database_and_skips_only_the_row_that_cannot_be_deleted()
    {
        var store = Store(); await store.InitializeAsync();
        var service = new TaskApplicationService(store);
        foreach (var id in new[] { "expired_a", "expired_bad", "expired_z" })
        {
            await store.UpsertTaskAsync(new TaskItem { Id = id, Title = "Synthetic" });
            await service.DeleteTaskAsync(id);
        }
        await ExecuteAsync(store, """
            CREATE TRIGGER synthetic_block BEFORE DELETE ON tasks WHEN OLD.id='expired_bad'
            BEGIN SELECT RAISE(ABORT,'synthetic failure'); END
            """);
        _clock.Now += TimeSpan.FromDays(31);

        store = Store(); await store.InitializeAsync();

        Assert.Equal("expired_bad", await ScalarAsync(store, "SELECT group_concat(id) FROM tasks WHERE id LIKE 'expired_%'"));
        Assert.Contains("Recently deleted", store.StartupWarning, StringComparison.Ordinal);
        await ExecuteAsync(store, "DROP TRIGGER synthetic_block");
        store = Store(); await store.InitializeAsync();
        Assert.Null(store.StartupWarning);
        Assert.Equal(0L, await ScalarAsync(store, "SELECT COUNT(*) FROM tasks WHERE id LIKE 'expired_%'"));
    }

    [Fact]
    public async Task Startup_purge_waits_for_an_unsent_change_to_the_deleted_task()
    {
        var store = await CloudStoreAsync();
        await DeleteLocallyAsync(store, "task_test", version: 1);
        _clock.Now += TimeSpan.FromDays(31);
        await store.InitializeAsync();
        Assert.Equal(1L, await ScalarAsync(store, "SELECT COUNT(*) FROM tasks WHERE id='task_test'"));

        await ExecuteAsync(store, "UPDATE personal_cloud_outbox SET acknowledged_at=1");
        await store.InitializeAsync();
        Assert.Equal(0L, await ScalarAsync(store, "SELECT COUNT(*) FROM tasks WHERE id='task_test'"));
    }

    [Fact]
    public async Task Startup_purge_waits_for_an_unresolved_conflict_on_the_deleted_task()
    {
        var store = await CloudStoreAsync();
        var entry = await DeleteLocallyAsync(store, "task_test", version: 1);
        Assert.True(await store.ParkPersonalCloudTaskConflictAsync(entry));
        _clock.Now += TimeSpan.FromDays(31);

        await store.InitializeAsync();

        Assert.Equal(1L, await ScalarAsync(store, "SELECT COUNT(*) FROM tasks WHERE id='task_test'"));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task Bootstrap_accepts_a_deleted_task_whose_project_space_and_parent_are_gone(bool paged, bool includeProject)
    {
        var store = Store(); await store.InitializeAsync();
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, true);
        var now = Timestamp(_clock.Now);
        var deletedSpace = With(PersonalCloudWorkspaceTests.Space(), ("deletedAt", now));
        object[] projects = includeProject ? [PersonalCloudWorkspaceTests.Project(2, now)] : [];
        var task = With(PersonalCloudWorkspaceTests.TaskRecord(version: 2), ("deletedAt", now), ("parentId", "task_absent"),
            ("labels", Array.Empty<object>()));

        await BootstrapAsync(store, paged, 5, [deletedSpace], projects, [task], [Tombstone("task_test", 2, now, true)]);

        Assert.Equal("task_test", Assert.Single(await DeletedAsync(store)).Id);
        Assert.IsType<DBNull>(await ScalarAsync(store, "SELECT project_id FROM tasks WHERE id='task_test'"));
        Assert.Equal("project_test", await ScalarAsync(store, "SELECT project_id FROM recently_deleted_tasks"));
        Assert.Equal(1, await store.ChangeRecentlyDeletedAsync("task_test", permanently: false, Instance, Device));
        var restored = (await store.GetTaskAsync("task_test"))!;
        Assert.Null(restored.ProjectId); Assert.Null(restored.ParentId);
        Assert.Equal(SpaceIds.Default, restored.SpaceId);
        Assert.Equal(TaskWorkflowStatus.Inbox, restored.WorkflowStatus);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bootstrap_shows_a_task_restored_while_this_device_was_away(bool paged)
    {
        var store = await CloudStoreAsync("task_test", "task_still_deleted", "task_purged");
        await store.UpsertTaskAsync(new TaskItem { Id = "task_local", Title = "Local only" });
        await store.ChangeTaskSubtreeDeletionAsync("task_local", [(await store.GetTaskAsync("task_local"))!], permanently: false);
        long version = 2;
        foreach (var id in new[] { "task_test", "task_still_deleted", "task_purged" })
            await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Deleted(version++, id, 2));
        var deletedAt = Timestamp(_clock.Now.AddMinutes(-5));

        await BootstrapAsync(store, paged, 9, [PersonalCloudWorkspaceTests.Space()], [PersonalCloudWorkspaceTests.Project()],
            [PersonalCloudWorkspaceTests.TaskRecord(version: 3), With(PersonalCloudWorkspaceTests.TaskRecord("task_still_deleted", 4), ("deletedAt", deletedAt))],
            [Tombstone("task_still_deleted", 4, deletedAt, true), Tombstone("task_purged", 3, deletedAt, false)]);

        Assert.NotNull(await store.GetTaskAsync("task_test"));
        Assert.Equal(["task_local", "task_still_deleted"], (await DeletedAsync(store)).Select(task => task.Id).Order());
        Assert.Equal(_clock.Now.AddMinutes(-5).ToUnixTimeMilliseconds(),
            await ScalarAsync(store, "SELECT deleted_at FROM recently_deleted_tasks WHERE task_id='task_still_deleted'"));
        _clock.Now += TimeSpan.FromDays(31);
        await store.InitializeAsync();
        Assert.NotNull(await store.GetTaskAsync("task_test"));
    }

    [Fact]
    public async Task Bootstrap_never_discards_an_unsent_delete()
    {
        var store = await CloudStoreAsync();
        await DeleteLocallyAsync(store, "task_test", version: 1);

        await Assert.ThrowsAnyAsync<Exception>(() => BootstrapAsync(store, false, 9, [PersonalCloudWorkspaceTests.Space()],
            [PersonalCloudWorkspaceTests.Project()], [PersonalCloudWorkspaceTests.TaskRecord()], []));

        Assert.Null(await store.GetTaskAsync("task_test"));
        Assert.Single(await DeletedAsync(store));
        Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_restore_echo_keeps_a_newer_local_delete(bool acknowledgeDelete)
    {
        var store = await CloudStoreAsync();
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Deleted(2, "task_test", 2));
        await store.ChangeRecentlyDeletedAsync("task_test", permanently: false, Instance, Device);
        var restore = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        await AcknowledgeAsync(store, restore, 3, 3);
        var delete = await DeleteLocallyAsync(store, "task_test", version: 3);
        if (acknowledgeDelete) await AcknowledgeAsync(store, delete, 4, 4);

        await store.ApplyPersonalCloudChangePageAsync(Instance, Device,
            Trash(3, "task_test", 3, "restored", restore.MutationId, PersonalCloudWorkspaceTests.TaskRecord(version: 3)));

        Assert.Null(await store.GetTaskAsync("task_test"));
        Assert.Equal("task_test", Assert.Single(await DeletedAsync(store)).Id);
        Assert.Equal(1, await store.ChangeRecentlyDeletedAsync("task_test", permanently: false, Instance, Device));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_second_device_applies_a_restore_with_its_placement(bool bootstrapped)
    {
        var store = await CloudStoreAsync();
        var now = Timestamp(_clock.Now);
        if (bootstrapped)
            await BootstrapAsync(store, false, 2, [PersonalCloudWorkspaceTests.Space()], [PersonalCloudWorkspaceTests.Project()],
                [With(PersonalCloudWorkspaceTests.TaskRecord(version: 2), ("deletedAt", now))], [Tombstone("task_test", 2, now, true)]);
        else
            await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Deleted(2, "task_test", 2));
        Assert.Single(await DeletedAsync(store));

        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Trash(3, "task_test", 3, "restored",
            task: With(PersonalCloudWorkspaceTests.TaskRecord(version: 3, projectId: null), ("workflowStatus", "inbox"))));

        var restored = (await store.GetTaskAsync("task_test"))!;
        Assert.Null(restored.ProjectId);
        Assert.Equal(TaskWorkflowStatus.Inbox, restored.WorkflowStatus);
        Assert.Empty(await DeletedAsync(store));
        Assert.Equal(3, await store.GetPersonalCloudEntityVersionAsync(Instance, "task_test"));
    }

    [Fact]
    public async Task A_locally_restored_group_from_a_bootstrap_keeps_its_parent_before_the_echo_arrives()
    {
        var store = Store(); await store.InitializeAsync();
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, true);
        var now = Timestamp(_clock.Now);
        await BootstrapAsync(store, false, 2, [PersonalCloudWorkspaceTests.Space()], [PersonalCloudWorkspaceTests.Project()],
            [With(PersonalCloudWorkspaceTests.TaskRecord(version: 2), ("deletedAt", now)),
             With(PersonalCloudWorkspaceTests.TaskRecord("child", 2), ("deletedAt", now), ("parentId", "task_test"))],
            [Tombstone("task_test", 2, now, true), Tombstone("child", 2, now, true)]);
        Assert.Equal(2, await store.ChangeRecentlyDeletedAsync("task_test", permanently: false, Instance, Device));
        Assert.Equal("task_test", (await store.GetTaskAsync("child"))!.ParentId);

        await store.ApplyPersonalCloudChangePageAsync(Instance, Device,
            PersonalCloudWorkspaceTests.Page(3, tasks: [PersonalCloudWorkspaceTests.TaskRecord("task_unrelated")]));

        Assert.Equal("task_test", (await store.GetTaskAsync("child"))!.ParentId);
    }

    [Fact]
    public async Task Own_purge_echo_applies_after_the_local_row_is_gone()
    {
        var store = await CloudStoreAsync();
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Deleted(2, "task_test", 2));
        await store.ChangeRecentlyDeletedAsync("task_test", permanently: true, Instance, Device);
        var purge = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        Assert.Equal("task.purge", purge.Operation);
        await AcknowledgeAsync(store, purge, 3, 3);

        Assert.Equal(3, await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Trash(3, "task_test", 3, "purged", purge.MutationId)));

        Assert.Null(await store.GetTaskAsync("task_test"));
        Assert.Empty(await DeletedAsync(store));
    }

    [Fact]
    public async Task Permanent_cloud_delete_is_one_transaction()
    {
        var store = await CloudStoreAsync();
        var service = new TaskApplicationService(store, Profile);
        await ExecuteAsync(store, """
            CREATE TRIGGER synthetic_block BEFORE INSERT ON personal_cloud_outbox WHEN NEW.operation='task.purge'
            BEGIN SELECT RAISE(ABORT,'synthetic failure'); END
            """);

        await Assert.ThrowsAsync<SqliteException>(() => service.DeleteTaskSubtreeWithSummaryAsync("task_test", permanently: true));

        Assert.NotNull(await store.GetTaskAsync("task_test"));
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        await ExecuteAsync(store, "DROP TRIGGER synthetic_block");
        await service.DeleteTaskSubtreeWithSummaryAsync("task_test", permanently: true);
        var pending = await store.GetPendingPersonalCloudOutboxAsync(Instance, Device);
        Assert.Equal(["task.delete", "task.purge"], pending.Select(entry => entry.Operation));
        Assert.StartsWith("trash1_", pending[0].MutationId, StringComparison.Ordinal);
        using var purge = JsonDocument.Parse(pending[1].CanonicalJson);
        Assert.Equal(2, purge.RootElement.GetProperty("baseEntityVersion").GetInt64());
        Assert.Equal(0L, await ScalarAsync(store, "SELECT COUNT(*) FROM tasks WHERE id='task_test'"));
    }

    [Fact]
    public async Task Label_scope_counts_ignore_deleted_tasks_and_a_restore_drops_the_foreign_label()
    {
        var store = Store(); await store.InitializeAsync();
        await store.UpsertSpaceAsync(new SpaceItem { Id = "space_work", Name = "Work" });
        var label = new LabelItem { Id = "label_shared", Name = "Shared" };
        await store.UpsertLabelAsync(label);
        await store.UpsertTaskAsync(new TaskItem { Id = "task_deleted", Title = "Synthetic", Labels = [label] });
        await new TaskApplicationService(store).DeleteTaskAsync("task_deleted");

        Assert.Empty(await store.ChangeLabelScopeAsync(label with { SpaceId = "space_work" }, force: false));

        Assert.Equal("space_work", Assert.Single(await store.GetLabelsAsync(), item => item.Id == label.Id).SpaceId);
        Assert.Equal(1, await store.ChangeRecentlyDeletedAsync("task_deleted", permanently: false));
        var restored = (await store.GetTaskAsync("task_deleted"))!;
        Assert.Equal(SpaceIds.Default, restored.SpaceId);
        Assert.Empty(restored.Labels);
    }

    private SqliteTaskStore Store()
    {
        Directory.CreateDirectory(_directory);
        return new(Path.Combine(_directory, "tasks.db"), timeProvider: _clock);
    }

    private async Task<SqliteTaskStore> CloudStoreAsync(params string[] ids)
    {
        var store = Store(); await store.InitializeAsync();
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, true);
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, PersonalCloudWorkspaceTests.Page(1,
            [PersonalCloudWorkspaceTests.Space()], [PersonalCloudWorkspaceTests.Project()],
            (ids.Length == 0 ? ["task_test"] : ids).Select(id => PersonalCloudWorkspaceTests.TaskRecord(id)).ToArray()));
        return store;
    }

    private static PersonalCloudConnectionProfile Profile() => new()
    {
        InstanceId = Instance, DeviceId = Device, ServiceOrigin = new("https://synthetic.invalid"),
        ArtifactVersion = "test", ConnectedAt = DateTimeOffset.UtcNow,
    };

    private async Task<PersonalCloudK1OutboxEntry> DeleteLocallyAsync(SqliteTaskStore store, string id, long version) =>
        Assert.Single(await store.DeleteTaskSubtreeWithPersonalCloudIntentAsync(id, [(await store.GetTaskAsync(id))!],
            new Dictionary<string, long> { [id] = version }, _clock.Now, Instance, Device));

    private static Task<IReadOnlyList<TaskItem>> DeletedAsync(SqliteTaskStore store) =>
        store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Deleted, IncludeSubtasks = true });

    private static Task AcknowledgeAsync(SqliteTaskStore store, PersonalCloudK1OutboxEntry entry, long version, long sequence) =>
        store.AcknowledgePersonalCloudMutationAsync(Instance, Device, PersonalCloudK0Codec.Serialize(new K0MutationReceipt
        {
            ProtocolVersion = 1, Product = "tasks", MutationId = entry.MutationId, Outcome = "accepted", EntityId = entry.EntityId,
            EntityVersion = version, ChangeSeq = sequence, ServerAcceptedAt = Timestamp(DateTimeOffset.UtcNow),
        }));

    private string Deleted(long sequence, string id, long version) => Change(sequence, $"mutation_delete_{sequence}", "task.deleted", "task", id, version,
        new { task = new { id, deletedAt = Timestamp(_clock.Now) }, restorable = true });

    private string Trash(long sequence, string id, long version, string state, string? mutationId = null, object? task = null) =>
        Change(sequence, mutationId ?? $"mutation_trash_{sequence}", "workspace.changed", "workspace", id, version, new
        {
            spaces = Array.Empty<object>(), projects = Array.Empty<object>(), tasks = task is null ? Array.Empty<object>() : [task],
            catalog = Array.Empty<object>(), intents = Array.Empty<object>(), routes = Array.Empty<object>(), taskTrash = state,
        });

    private string Change(long sequence, string mutationId, string operation, string entityKind, string entityId, long entityVersion, object payload) =>
        PersonalCloudK0Codec.Serialize(new
        {
            protocolVersion = 1, product = "tasks", nextCheckpoint = sequence,
            changes = new[] { new { protocolVersion = 1, product = "tasks", changeSeq = sequence, mutationId, operation, entityKind,
                entityId, entityVersion, serverAcceptedAt = Timestamp(_clock.Now), payload } },
        });

    private static object Tombstone(string id, long version, string deletedAt, bool restorable) => new
    {
        entityKind = "task", entityId = id, entityVersion = version, deletedAt, purgeAfter = (string?)null, restorable,
    };

    private static async Task BootstrapAsync(SqliteTaskStore store, bool paged, long checkpoint, object[] spaces, object[] projects, object[] tasks, object[] tombstones)
    {
        string[] names = ["spaces", "projects", "tasks", "labels", "taskLabels", "tombstones", "sourceDescriptors", "externalCommands", "scopes", "catalog", "intents", "routes"];
        object[] Records(string name) => name switch { "spaces" => spaces, "projects" => projects, "tasks" => tasks, "tombstones" => tombstones, _ => [] };
        if (!paged)
        {
            await store.ReplacePersonalCloudWorkspaceFromBootstrapAsync(Instance, Device, PersonalCloudK0Codec.Serialize(new
            { protocolVersion = 1, product = "tasks", checkpoint, snapshot = names.ToDictionary(name => name, Records) }));
            return;
        }
        var transfer = await store.BeginPersonalCloudWorkspaceBootstrapAsync(Instance, Device);
        var sections = names.Where(name => Records(name).Length > 0).ToArray();
        string? cursor = null;
        for (var index = 0; index < sections.Length; index++)
        {
            var next = index + 1 < sections.Length ? $"cursor_{index}" : null;
            cursor = await store.StagePersonalCloudWorkspaceBootstrapPageAsync(transfer, cursor, PersonalCloudK0Codec.Serialize(new Dictionary<string, object?>
            {
                ["protocolVersion"] = 1, ["product"] = "tasks", ["checkpoint"] = checkpoint, ["hasMore"] = next is not null, ["nextCursor"] = next,
                ["snapshot"] = names.ToDictionary(name => name, name => name == sections[index] ? Records(name) : []),
            }));
        }
        await store.CommitPersonalCloudWorkspaceBootstrapAsync(transfer, Instance, Device);
    }

    private static async Task AddReferencesAsync(SqliteTaskStore store, string taskId, string state)
    {
        await store.UpsertSyncRouteAsync(new() { Id = "route_trash", Name = "Synthetic", SourceConnectionId = "todoist_default" });
        await ExecuteAsync(store, $"""
            INSERT INTO provider_source_items(id,integration_id,provider_connection_id,external_id,provider_task_id,title,adoption_state,adopted_task_id)
              VALUES('source_trash','todoist','todoist_default','synthetic_external','synthetic_provider','Synthetic','{state}','{taskId}');
            INSERT INTO sync_item_links(id,route_id,source_external_id,local_task_id) VALUES('link_trash','route_trash','synthetic_external','{taskId}');
            """);
        await store.QueueTaskTitleUpdateAsync(new PendingTaskTitleUpdate
        {
            Id = "pending_trash", TaskId = taskId, Provider = IntegrationIds.Todoist, ProviderTaskId = "synthetic_provider", Title = "Synthetic",
        });
    }

    private static async Task AssertReferencesClearedAsync(SqliteTaskStore store, string taskId)
    {
        Assert.Equal(0L, await ScalarAsync(store, $"SELECT COUNT(*) FROM tasks WHERE id='{taskId}'"));
        Assert.Equal("missing", await ScalarAsync(store, "SELECT adoption_state FROM provider_source_items WHERE id='source_trash' AND adopted_task_id IS NULL"));
        Assert.IsType<DBNull>(await ScalarAsync(store, "SELECT local_task_id FROM sync_item_links WHERE id='link_trash'"));
        Assert.Empty(await store.GetPendingTaskTitleUpdatesAsync(IntegrationIds.Todoist));
        Assert.Null(await ScalarAsync(store, "PRAGMA foreign_key_check"));
    }

    private static async Task ExecuteAsync(SqliteTaskStore store, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=False");
        await connection.OpenAsync();
        var command = connection.CreateCommand(); command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<object?> ScalarAsync(SqliteTaskStore store, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=False");
        await connection.OpenAsync();
        var command = connection.CreateCommand(); command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }

    private static object With(object value, params (string Name, object? Value)[] fields)
    {
        using var document = JsonDocument.Parse(PersonalCloudK0Codec.Serialize(value));
        var result = document.RootElement.EnumerateObject().ToDictionary(property => property.Name, property => (object?)property.Value.Clone());
        foreach (var (name, field) in fields) result[name] = field;
        return result;
    }

    private static string Timestamp(DateTimeOffset value) => PersonalCloudK0Mapper.FormatTimestamp(value);

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public Action? OnRead { get; set; }
        public override DateTimeOffset GetUtcNow()
        {
            OnRead?.Invoke();
            return Now;
        }
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}
