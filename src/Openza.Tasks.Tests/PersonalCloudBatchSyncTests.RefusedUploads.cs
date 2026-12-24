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

        // The other computer's label is not known here yet, so the label is settled after the download.
        handler.CurrentCheckpoint = 1;
        handler.ChangePageJson = PersonalCloudWorkspaceTests.Page(1, labels: [new { id = "label_cloud", name = "errand", spaceId = SpaceIds.Default,
            entityVersion = 1, deletedAt = (string?)null }]);

        var result = await client.SyncAsync();

        Assert.Null(result.BlockedCode);
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        Assert.Equal("label_cloud", Assert.Single((await store.GetTaskAsync("local_labelled"))!.Labels).Id);
        Assert.DoesNotContain(await store.GetLabelsAsync(), label => label.Id == "label_mine");
        using var created = JsonDocument.Parse(handler.Envelopes.Single(json => json.Contains("task.createRich")));
        var sent = Assert.Single(created.RootElement.GetProperty("payload").GetProperty("task").GetProperty("labels").EnumerateArray());
        Assert.Equal(("label_cloud", "errand"), (sent.GetProperty("id").GetString(), sent.GetProperty("name").GetString()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Duplicate_new_label_keeps_the_Space_chosen_after_it_was_created(bool batch)
    {
        var (store, client, handler) = await CreateAsync(0);
        await UseWorkspaceAsync(store, handler, batch);
        var mine = await NewLabelAsync(store, SpaceIds.Default);
        await store.ChangeLabelScopeAsync(mine with { SpaceId = "space_other" }, force: false, cloud: Cloud);
        await store.CreateTaskWithPersonalCloudIntentAsync(new TaskItem { Id = "local_behind", Title = "Synthetic", SpaceId = SpaceIds.Default }, Instance, Device);
        CloudHasLabel(handler, SpaceIds.Default);

        Assert.Null((await client.SyncAsync()).BlockedCode);

        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        var put = JsonDocument.Parse(Assert.Single(handler.Envelopes, json => json.Contains("label.put"))).RootElement;
        Assert.Equal(("label_cloud", 1L), (put.GetProperty("entityId").GetString(), put.GetProperty("baseEntityVersion").GetInt64()));
        Assert.Equal(("errand", "space_other"), (put.GetProperty("payload").GetProperty("label").GetProperty("name").GetString(),
            put.GetProperty("payload").GetProperty("label").GetProperty("spaceId").GetString()));
        var label = Assert.Single(await store.GetLabelsAsync(), label => label.Name == "errand");
        Assert.Equal(("label_cloud", "space_other"), (label.Id, label.SpaceId));
        Assert.Single(handler.Envelopes, json => json.Contains("local_behind"));
        Assert.Empty(await store.GetSyncNoticesAsync());
    }

    [Fact]
    public async Task New_label_for_all_Spaces_gets_another_name_when_a_Space_already_has_that_label()
    {
        var (store, client, handler) = await CreateAsync(0);
        await UseWorkspaceAsync(store, handler, batch: false);
        var mine = await NewLabelAsync(store, null);
        await store.CreateRichTaskWithPersonalCloudIntentAsync(new TaskItem { Id = "local_labelled", Title = "Synthetic", SpaceId = SpaceIds.Default, Labels = [mine] }, Instance, Device);
        CloudHasLabel(handler, "space_other");
        handler.ConflictUnless = "Errand (2)";

        Assert.Null((await client.SyncAsync()).BlockedCode);

        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        var label = Assert.Single((await store.GetTaskAsync("local_labelled"))!.Labels);
        Assert.Equal(("label_mine", "Errand (2)"), (label.Id, label.Name));
        Assert.All(handler.Envelopes.Where(json => json.Contains("label_mine")), json => Assert.Contains("Errand (2)", json));
        Assert.Contains("“Errand (2)”", Assert.Single(await store.GetSyncNoticesAsync()).Message);
    }

    [Theory]
    [InlineData("version_conflict")]
    [InlineData("invalid_request")]
    [InlineData("entity_not_found")]
    public async Task Refused_Space_change_is_undone_and_reported_and_later_uploads_continue(string code)
    {
        var (store, client, handler) = await CreateAsync(0);
        await UseWorkspaceAsync(store, handler, batch: false);
        handler.CurrentCheckpoint = 1;
        handler.ChangePageJson = PersonalCloudWorkspaceTests.Page(1, labels: [new { id = "label_mine", name = "Errand", spaceId = SpaceIds.Default,
            entityVersion = 4, deletedAt = (string?)null }]);
        await client.SyncAsync();
        handler.ChangePageJson = null;
        var label = Assert.Single(await store.GetLabelsAsync(), label => label.Id == "label_mine");
        await store.ChangeLabelScopeAsync(label with { SpaceId = "space_other" }, force: true, cloud: Cloud);
        await store.ChangeLabelScopeAsync(label with { SpaceId = null }, force: true, cloud: Cloud);
        await store.CreateTaskWithPersonalCloudIntentAsync(new TaskItem { Id = "local_behind", Title = "Synthetic", SpaceId = SpaceIds.Default }, Instance, Device);
        (handler.ConflictOperation, handler.ConflictEntity, handler.ConflictCode, handler.StrictSequencing) = ("label.put", "label_mine", code, true);

        Assert.Null((await client.SyncAsync()).BlockedCode);

        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        Assert.Single(handler.Envelopes, json => json.Contains("local_behind"));
        Assert.Equal(SpaceIds.Default, Assert.Single(await store.GetLabelsAsync(), label => label.Id == "label_mine").SpaceId);
        var notice = Assert.Single(await store.GetSyncNoticesAsync());
        Assert.Contains("“Errand”", notice.Message);
        await store.DismissSyncNoticeAsync(notice.Id);
        Assert.Empty(await store.GetSyncNoticesAsync());
    }

    [Fact]
    public async Task Task_with_a_duplicate_new_label_is_sent_with_the_clouds_label()
    {
        var (store, client, handler) = await CreateAsync(0);
        await UseWorkspaceAsync(store, handler, batch: false);
        var mine = new LabelItem { Id = "label_mine", Name = "Errand", IntegrationId = IntegrationIds.Local };
        await store.UpsertLabelAsync(mine);
        await store.CreateRichTaskWithPersonalCloudIntentAsync(new TaskItem { Id = "local_labelled", Title = "Synthetic", SpaceId = SpaceIds.Default, Labels = [mine] }, Instance, Device);
        CloudHasLabel(handler, null);
        (handler.ConflictOperation, handler.ConflictEntity, handler.ConflictUnless) = ("task.createRich", "local_labelled", "label_cloud");

        var result = await client.SyncAsync();

        Assert.Equal((null, 0), (result.BlockedCode, result.TaskConflictCount));
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        Assert.Equal("label_cloud", Assert.Single((await store.GetTaskAsync("local_labelled"))!.Labels).Id);
    }

    [Fact]
    public async Task Joining_a_label_leaves_task_text_that_looks_the_same_alone()
    {
        var (store, client, handler) = await CreateAsync(0);
        await UseWorkspaceAsync(store, handler, batch: false);
        var mine = await NewLabelAsync(store, null);
        await store.CreateRichTaskWithPersonalCloudIntentAsync(new TaskItem { Id = "local_labelled", Title = "label_mine", Notes = "label_mine",
            SpaceId = SpaceIds.Default, Labels = [mine] }, Instance, Device);
        CloudHasLabel(handler, null);

        Assert.Null((await client.SyncAsync()).BlockedCode);

        using var created = JsonDocument.Parse(handler.Envelopes.Single(json => json.Contains("task.createRich")));
        var sent = created.RootElement.GetProperty("payload").GetProperty("task");
        Assert.Equal(("label_mine", "label_mine"), (sent.GetProperty("title").GetString(), sent.GetProperty("notes").GetString()));
        Assert.Equal("label_cloud", Assert.Single(sent.GetProperty("labels").EnumerateArray()).GetProperty("id").GetString());
    }

    [Fact]
    public async Task One_pass_sync_settles_a_refused_label_and_leaves_the_rest_for_the_next_sync()
    {
        var (store, _, handler) = await CreateAsync(0);
        await UseWorkspaceAsync(store, handler, batch: false);
        var mine = await NewLabelAsync(store, SpaceIds.Default);
        await store.CreateRichTaskWithPersonalCloudIntentAsync(new TaskItem { Id = "local_labelled", Title = "Synthetic", SpaceId = SpaceIds.Default, Labels = [mine] }, Instance, Device);
        CloudHasLabel(handler, SpaceIds.Default);
        var http = new HttpClient(handler);
        var identity = new PersonalCloudDeviceIdentityClient(http, new Openza.Tasks.Core.Credentials.InMemoryCredentialStore());
        await identity.PairAsync(Cloud.ServiceOrigin, "synthetic-one-time-grant-123456789", "Synthetic desktop", false);
        var service = new PersonalCloudSetupService(null!, "test", connectionStore: new CloudConnection(), deviceIdentity: identity, syncHttp: http, taskStore: store);

        var first = await service.SyncAsync(new PersonalCloudDrainLimit(FirstPassOnly: true), CancellationToken.None);

        Assert.Equal((null, 1, 1L), (first.BlockedCode, handler.CheckpointRequests, first.RemainingChanges));
        Assert.DoesNotContain(handler.Envelopes, json => json.Contains("local_labelled"));
        var next = await service.SyncAsync();
        Assert.Equal((null, 0L), (next.BlockedCode, next.RemainingChanges));
        Assert.Contains(handler.Envelopes, json => json.Contains("local_labelled") && json.Contains("label_cloud"));
    }

    private sealed class CloudConnection : IPersonalCloudConnectionStore
    {
        public PersonalCloudConnectionProfile? Load() => Cloud;
        public Task SaveAsync(PersonalCloudConnectionProfile connection, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ClearAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private static readonly PersonalCloudConnectionProfile Cloud = new() { ServiceOrigin = new("https://synthetic.example.test/"), InstanceId = Instance,
        DeviceId = Device, ArtifactVersion = "test", ConnectedAt = DateTimeOffset.UtcNow };

    private static async Task<LabelItem> NewLabelAsync(SqliteTaskStore store, string? spaceId)
    {
        var label = new LabelItem { Id = "label_mine", Name = "Errand", SpaceId = spaceId, IntegrationId = IntegrationIds.Local };
        await store.UpsertLabelAsync(label);
        await store.QueueScopedLabelAsync(label, Cloud, CancellationToken.None);
        return label;
    }

    private static void CloudHasLabel(Handler handler, string? spaceId)
    {
        (handler.ConflictOperation, handler.ConflictEntity, handler.StrictSequencing, handler.CurrentCheckpoint) = ("label.put", "label_mine", true, 1);
        handler.ChangePageJson = PersonalCloudWorkspaceTests.Page(1, labels: [new { id = "label_cloud", name = "errand", spaceId, entityVersion = 1, deletedAt = (string?)null }]);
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
        command.CommandText = """
            UPDATE personal_cloud_workspace_capabilities SET hydrated=1;
            INSERT INTO spaces(id,name,created_at) VALUES('space_other','Other',1);
            """;
        await command.ExecuteNonQueryAsync();
    }
}
