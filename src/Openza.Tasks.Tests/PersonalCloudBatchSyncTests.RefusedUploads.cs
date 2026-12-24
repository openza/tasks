using System.Net;
using System.Text.Json;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Tests;

public sealed partial class PersonalCloudBatchSyncTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Refused_catalog_item_does_not_hold_back_later_uploads(bool batch)
    {
        var (store, client, handler) = await CreateAsync(0);
        await UseWorkspaceAsync(store, handler, batch);
        var item = new ProviderSourceItem { Id = "source_refused", IntegrationId = IntegrationIds.Todoist, ProviderConnectionId = "todoist_default",
            ExternalId = "refused", ProviderTaskId = "refused", Title = "Synthetic catalog item" };
        await store.UpsertProviderSourceItemAsync(item);
        Assert.True(await store.EnqueuePersonalCloudCatalogItemAsync(Instance, Device, item, new()
        {
            IntegrationKind = item.IntegrationId, ExternalIdHash = SqliteTaskStore.PersonalCloudOpaqueId("", $"{item.IntegrationId}:{item.ExternalId}"),
            Title = item.Title, RefreshedAt = "2026-10-13T00:00:00.000Z",
        }, true, [], []));
        await store.CreateTaskWithPersonalCloudIntentAsync(new TaskItem { Id = "local_after_catalog", Title = "Synthetic", SpaceId = SpaceIds.Default }, Instance, Device);
        handler.ConflictOperation = "provider.catalog.put";
        handler.ConflictEntity = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device), entry => entry.Operation == "provider.catalog.put").EntityId;
        handler.ConflictCode = "invalid_transition";
        handler.StrictSequencing = true;

        var result = await client.SyncAsync();

        Assert.Null(result.BlockedCode);
        Assert.Equal(1, result.PushedMutations);
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Same_new_label_from_two_computers_ends_as_the_clouds_label(bool batch)
    {
        var (store, client, handler) = await CreateAsync(0);
        await UseWorkspaceAsync(store, handler, batch);
        var profile = new PersonalCloudConnectionProfile { ServiceOrigin = new("https://synthetic.example.test/"), InstanceId = Instance, DeviceId = Device,
            ArtifactVersion = "test", ConnectedAt = DateTimeOffset.UtcNow };
        var mine = new LabelItem { Id = "label_mine", Name = "Errand", SpaceId = SpaceIds.Default, IntegrationId = IntegrationIds.Local };
        await store.UpsertLabelAsync(mine);
        await store.QueueScopedLabelAsync(mine, profile, CancellationToken.None);
        await store.CreateRichTaskWithPersonalCloudIntentAsync(new TaskItem { Id = "local_labelled", Title = "Synthetic", SpaceId = SpaceIds.Default, Labels = [mine] }, Instance, Device);
        handler.ConflictOperation = "label.put";
        handler.ConflictEntity = mine.Id;
        handler.StrictSequencing = true;

        // The other computer's label is not known here yet, so the label waits for the download.
        handler.CurrentCheckpoint = 1;
        handler.ChangePageJson = PersonalCloudWorkspaceTests.Page(1, labels: [new { id = "label_cloud", name = "errand", spaceId = SpaceIds.Default,
            entityVersion = 1, deletedAt = (string?)null }]);
        Assert.Equal("version_conflict", (await client.SyncAsync()).BlockedCode);

        var result = await client.SyncAsync();

        Assert.Null(result.BlockedCode);
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        Assert.Equal("label_cloud", Assert.Single((await store.GetTaskAsync("local_labelled"))!.Labels).Id);
        Assert.DoesNotContain(await store.GetLabelsAsync(), label => label.Id == "label_mine");
        using var created = JsonDocument.Parse(handler.Envelopes.Single(json => json.Contains("task.createRich")));
        var sent = Assert.Single(created.RootElement.GetProperty("payload").GetProperty("task").GetProperty("labels").EnumerateArray());
        Assert.Equal(("label_cloud", "errand"), (sent.GetProperty("id").GetString(), sent.GetProperty("name").GetString()));
    }

    private static async Task UseWorkspaceAsync(SqliteTaskStore store, Handler handler, bool batch)
    {
        handler.SchemaVersion = 29;
        handler.CapabilityOverride = """{"workspace":{"protocolVersion":1,"path":"/v1/tasks/mutations","schemaVersion":29},"labelSpaces":{"protocolVersion":1},"providerCatalog":{"protocolVersion":1,"path":"/v1/provider/catalog","intentsPath":"/v1/provider/intents"}""" +
            (batch ? ""","mutationBatch":{"protocolVersion":1,"path":"/v1/tasks/mutations/batch","maxMutations":2,"maxRequestUtf8Bytes":16384}}""" : "}");
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, true);
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={store.DatabasePath}");
        await connection.OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = "UPDATE personal_cloud_workspace_capabilities SET hydrated=1";
        await command.ExecuteNonQueryAsync();
    }
}
