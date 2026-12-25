using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Tests;

public sealed partial class PersonalCloudBatchSyncTests
{
    private static string OrderCapabilities(int schema, string? checklistOrder) =>
        $$$"""{"workspace":{"protocolVersion":1,"path":"/v1/tasks/mutations","schemaVersion":{{{schema}}}}{{{(checklistOrder is null ? "" : ",\"checklistOrder\":" + checklistOrder)}}}}""";

    private static readonly PersonalCloudConnectionProfile OrderProfile = new()
    {
        InstanceId = Instance, DeviceId = Device, ServiceOrigin = new("https://synthetic.example.test/"),
        ArtifactVersion = "test", ConnectedAt = DateTimeOffset.UtcNow,
    };

    private static JsonNode Item(string id, long version = 1, long? order = null, bool withOrder = false)
    {
        var node = JsonSerializer.SerializeToNode(PersonalCloudWorkspaceTests.TaskRecord(id, version))!;
        node["parentId"] = "task_test";
        if (withOrder) node["checklistOrder"] = order;
        return node;
    }

    private async Task<(SqliteTaskStore Store, Handler Handler)> ChecklistStoreAsync(bool cloudKeepsOrder, bool orderHydrated = true)
    {
        var (store, _, handler) = await CreateAsync(0);
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, false);
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, PersonalCloudWorkspaceTests.Page(1,
            [PersonalCloudWorkspaceTests.Space()], [PersonalCloudWorkspaceTests.Project()],
            [PersonalCloudWorkspaceTests.TaskRecord(), Item("item_a"), Item("item_b"), Item("item_c")]));
        await using var sql = new SqliteConnection($"Data Source={store.DatabasePath}");
        await sql.OpenAsync();
        var mark = sql.CreateCommand();
        mark.CommandText = "UPDATE personal_cloud_workspace_capabilities SET hydrated=1, checklist_order_hydrated=@o WHERE instance_id=@i";
        mark.Parameters.AddWithValue("@i", Instance);
        mark.Parameters.AddWithValue("@o", orderHydrated ? 1 : 0);
        await mark.ExecuteNonQueryAsync();
        handler.SchemaVersion = cloudKeepsOrder ? 32 : 31;
        handler.CurrentCheckpoint = 1;
        handler.StrictSequencing = true;
        handler.CapabilityOverride = OrderCapabilities(handler.SchemaVersion, cloudKeepsOrder ? """{"protocolVersion":1}""" : null);
        return (store, handler);
    }

    private static async Task<string[]> ChecklistIdsAsync(SqliteTaskStore store) =>
        (await new TaskApplicationService(store).ListChecklistItemsAsync("task_test")).Select(item => item.Id).ToArray();

    [Theory]
    [InlineData(32, """{"protocolVersion":1}""", true)]
    [InlineData(32, null, false)]
    [InlineData(31, """{"protocolVersion":1}""", null)]
    [InlineData(32, """{"protocolVersion":2}""", null)]
    [InlineData(32, "true", null)]
    public async Task Health_accepts_only_a_valid_checklist_order_capability(int schema, string? checklistOrder, bool? supported)
    {
        var handler = new Handler { SchemaVersion = schema, CapabilityOverride = OrderCapabilities(schema, checklistOrder) };
        var client = new PersonalCloudHealthClient(new HttpClient(handler));
        var origin = new Uri("https://synthetic.example.test/");
        if (supported is { } expected)
            Assert.Equal(expected, (await client.InspectAsync(origin)).SupportsChecklistOrder);
        else
            Assert.Equal("health_mismatch",
                (await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => client.InspectAsync(origin))).Code);
    }

    [Fact]
    public async Task A_move_is_sent_as_order_patches_and_changes_are_read_with_the_order()
    {
        var (store, handler) = await ChecklistStoreAsync(cloudKeepsOrder: true);
        var service = new TaskApplicationService(store, () => OrderProfile);

        var moved = await service.MoveChecklistItemAsync("item_c", ChecklistMove.First);

        Assert.Equal(new[] { "item_c", "item_a", "item_b" }, moved.Select(item => item.Id));
        var pending = await store.GetPendingPersonalCloudOutboxAsync(Instance, Device);
        Assert.Equal(3, pending.Count);
        foreach (var entry in pending)
        {
            using var document = JsonDocument.Parse(entry.CanonicalJson);
            Assert.Equal("task.patch", document.RootElement.GetProperty("operation").GetString());
            var fields = document.RootElement.GetProperty("payload").GetProperty("fields");
            Assert.Equal("checklistOrder", Assert.Single(fields.EnumerateObject()).Name);
            Assert.Equal(moved.Single(item => item.Id == entry.EntityId).ChecklistOrder, fields.GetProperty("checklistOrder").GetInt64());
        }

        var result = await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.Null(result.BlockedCode);
        Assert.Equal(3, result.PushedMutations);
        Assert.Empty(handler.BootstrapQueries);
        Assert.All(handler.ChangeQueries, query => Assert.Contains("checklistOrder=1", query));
        Assert.Equal(new[] { "item_c", "item_a", "item_b" }, await ChecklistIdsAsync(store));
    }

    [Fact]
    public async Task Downloaded_order_is_applied_and_a_record_without_it_keeps_the_local_order()
    {
        var (store, _) = await ChecklistStoreAsync(cloudKeepsOrder: true);
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, PersonalCloudWorkspaceTests.Page(2,
            tasks: [Item("item_a", 2, 3000, true), Item("item_b", 2, 1000, true), Item("item_c", 2, null, true)]));
        Assert.Equal(new[] { "item_b", "item_a", "item_c" }, await ChecklistIdsAsync(store));

        var title = Item("item_a", 3);
        title["title"] = "Renamed elsewhere";
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, PersonalCloudWorkspaceTests.Page(3, tasks: [title]));
        Assert.Equal(new[] { "item_b", "item_a", "item_c" }, await ChecklistIdsAsync(store));
        Assert.Equal(3000, (await store.GetTaskAsync("item_a"))!.ChecklistOrder);
        Assert.Equal("Renamed elsewhere", (await store.GetTaskAsync("item_a"))!.Title);

        var invalid = Item("item_b", 3);
        invalid["checklistOrder"] = "first";
        await Assert.ThrowsAnyAsync<Exception>(() => store.ApplyPersonalCloudChangePageAsync(Instance, Device, PersonalCloudWorkspaceTests.Page(4, tasks: [invalid])));
        Assert.Equal(1000, (await store.GetTaskAsync("item_b"))!.ChecklistOrder);
    }

    [Fact]
    public async Task An_older_cloud_keeps_order_patches_waiting_and_other_work_goes_on()
    {
        var (store, handler) = await ChecklistStoreAsync(cloudKeepsOrder: false);
        var service = new TaskApplicationService(store, () => OrderProfile);
        await service.MoveChecklistItemAsync("item_c", ChecklistMove.First);
        await PatchAsync(store, "item_a", "notes", "Unrelated upload");

        var old = await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.Equal("upgrade_required", old.BlockedCode);
        Assert.True(old.CanContinueOtherWork);
        Assert.Empty(handler.Envelopes);
        Assert.All(handler.ChangeQueries, query => Assert.DoesNotContain("checklistOrder", query));
        Assert.Equal(new[] { "item_c", "item_a", "item_b" }, await ChecklistIdsAsync(store));

        handler.SchemaVersion = 32;
        handler.CapabilityOverride = OrderCapabilities(32, """{"protocolVersion":1}""");
        var upgraded = await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.Null(upgraded.BlockedCode);
        Assert.Equal(4, upgraded.PushedMutations);
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
    }

    [Fact]
    public async Task The_first_sync_with_checklist_order_downloads_everything_once_but_never_over_unsent_changes()
    {
        var (store, handler) = await ChecklistStoreAsync(cloudKeepsOrder: true, orderHydrated: false);
        await PatchAsync(store, "item_b", "notes", "Waiting to upload");
        handler.ChangeQueries.Clear();
        handler.WorkspaceBootstrapJson = PersonalCloudK0Codec.Serialize(new
        {
            protocolVersion = 1, product = "tasks", checkpoint = 3,
            snapshot = new
            {
                spaces = new[] { PersonalCloudWorkspaceTests.Space() }, projects = new[] { PersonalCloudWorkspaceTests.Project() },
                tasks = new object[] { PersonalCloudWorkspaceTests.TaskRecord(), Item("item_a", 1, 2048, true), Item("item_b", 2, 3072, true), Item("item_c", 1, 1024, true) },
                tombstones = Array.Empty<object>(), labels = Array.Empty<object>(), taskLabels = Array.Empty<object>(),
                sourceDescriptors = Array.Empty<object>(), externalCommands = Array.Empty<object>(),
                catalog = Array.Empty<object>(), intents = Array.Empty<object>(), routes = Array.Empty<object>(),
            },
        });
        handler.CurrentCheckpoint = 3;

        var blocked = await store.GetPendingPersonalCloudOutboxAsync(Instance, Device);
        Assert.Single(blocked);
        var first = await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.Null(first.BlockedCode);
        Assert.Equal(1, first.PushedMutations);
        Assert.Contains("checklistOrder=1", Assert.Single(handler.BootstrapQueries));
        Assert.True(await store.IsPersonalCloudChecklistOrderHydratedAsync(Instance));
        Assert.Equal(new[] { "item_c", "item_a", "item_b" }, await ChecklistIdsAsync(store));

        await (await CreateClientAsync(store, handler)).SyncAsync();
        Assert.Single(handler.BootstrapQueries);
    }
}
