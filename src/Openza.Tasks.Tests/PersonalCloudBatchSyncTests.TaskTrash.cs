using System.Text.Json;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Tests;

public sealed partial class PersonalCloudBatchSyncTests
{
    private static string TrashCapabilities(int schema, string? taskTrash) =>
        $$$"""{"workspace":{"protocolVersion":1,"path":"/v1/tasks/mutations","schemaVersion":{{{schema}}}},"labelSpaces":{"protocolVersion":1},"projectMove":{"protocolVersion":1}{{{(taskTrash is null ? "" : ",\"taskTrash\":" + taskTrash)}}}}""";

    [Theory]
    [InlineData(31, """{"protocolVersion":1}""", true)]
    [InlineData(31, null, false)]
    [InlineData(30, """{"protocolVersion":1}""", null)]
    [InlineData(31, """{"protocolVersion":2}""", null)]
    [InlineData(31, """{"protocolVersion":"1"}""", null)]
    [InlineData(31, "true", null)]
    public async Task Health_accepts_only_a_valid_recently_deleted_capability(int schema, string? taskTrash, bool? supported)
    {
        var handler = new Handler { SchemaVersion = schema, CapabilityOverride = TrashCapabilities(schema, taskTrash) };
        var client = new PersonalCloudHealthClient(new HttpClient(handler));
        var origin = new Uri("https://synthetic.example.test/");
        if (supported is { } expected)
            Assert.Equal(expected, (await client.InspectAsync(origin)).SupportsTaskTrash);
        else
            Assert.Equal("health_mismatch",
                (await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => client.InspectAsync(origin))).Code);
    }

    [Theory]
    [InlineData(false, "task.restore")]
    [InlineData(true, "task.purge")]
    public async Task Old_cloud_holds_trash_changes_and_uploads_other_work_until_upgrade(bool permanently, string operation)
    {
        var (store, client, handler) = await CreateAsync(1);
        handler.SchemaVersion = 30;
        handler.CapabilityOverride = TrashCapabilities(30, null);
        handler.StrictSequencing = true;
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, false);
        await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath}"))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = "UPDATE personal_cloud_workspace_capabilities SET hydrated=1";
            await command.ExecuteNonQueryAsync();
        }
        Assert.Equal(1, (await client.SyncAsync()).PushedMutations);
        var service = new TaskApplicationService(store, LabelQueueProfile);
        const string id = "local_batch_00000000";
        await service.DeleteTaskAsync(id);
        // A permanent delete needs the deletion itself to be synced; an older cloud accepts that.
        if (permanently) Assert.Null((await client.SyncAsync()).BlockedCode);
        await service.ChangeRecentlyDeletedAsync(id, permanently);
        await store.CreateTaskWithPersonalCloudIntentAsync(new TaskItem { Id = "task_independent", Title = "Independent" }, Instance, Device);

        var old = await client.SyncAsync();

        Assert.Equal("upgrade_required", old.BlockedCode);
        Assert.True(old.CanContinueOtherWork);
        Assert.Equal(["task.create", "task.delete", "task.create"], Operations());

        handler.SchemaVersion = 31;
        handler.CapabilityOverride = TrashCapabilities(31, """{"protocolVersion":1}""");
        var upgraded = await (await CreateClientAsync(store, handler)).SyncAsync();
        Assert.Null(upgraded.BlockedCode);
        Assert.Equal(1, upgraded.PushedMutations);
        Assert.Equal(["task.create", "task.delete", "task.create", operation], Operations());
        using var released = JsonDocument.Parse(handler.Envelopes[^1]);
        Assert.Equal(2, released.RootElement.GetProperty("baseEntityVersion").GetInt64());
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));

        string[] Operations() => handler.Envelopes.Select(envelope =>
        {
            using var document = JsonDocument.Parse(envelope);
            return document.RootElement.GetProperty("operation").GetString()!;
        }).ToArray();
    }
}
