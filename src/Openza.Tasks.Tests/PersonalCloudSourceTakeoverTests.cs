using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Core.Sync;

namespace Openza.Tasks.Tests;

/// <summary>
/// Issue 251, step 4: this computer asks to take over tasks that a removed computer added from Todoist,
/// and links each one to its Connected item once the cloud names this computer as the owner.
/// </summary>
public sealed class PersonalCloudSourceTakeoverTests : IDisposable
{
    private const string Instance = "instance_takeover";
    private const string Device = "device_takeover_new";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "openza-source-takeover", Guid.NewGuid().ToString("N"));
    private readonly FakeTodoist _todoist = new();

    public void Dispose() => TestDirectory.Delete(_directory);

    private async Task<SqliteTaskStore> CreateAsync(params string[] todoistIds)
    {
        Directory.CreateDirectory(_directory);
        var store = new SqliteTaskStore(Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".db"));
        await store.InitializeAsync();
        foreach (var id in todoistIds) _todoist.Add(id, "Synthetic " + id);
        var summary = await new TaskSyncEngine(store).SyncAsync(_todoist.Provider);
        Assert.True(summary.Success, summary.Error);
        return store;
    }

    private static string Hash(string todoistId) => SqliteTaskStore.PersonalCloudOpaqueId("", $"{IntegrationIds.Todoist}:{todoistId}");

    // What a pull leaves for a task that another computer added from Todoist.
    private static async Task AddCloudTaskAsync(SqliteTaskStore store, string taskId, string todoistId, string owner)
    {
        await store.UpsertTaskAsync(new() { Id = taskId, Title = "Synthetic cloud " + todoistId, SpaceId = SpaceIds.Default });
        var source = PersonalCloudK0Codec.Serialize(PersonalCloudK0Mapper.CreateSafeSourceDescriptor(new()
        {
            Id = taskId, Title = "Synthetic cloud " + todoistId, SourceIntegrationId = IntegrationIds.Todoist, SourceExternalId = todoistId,
        })!);
        await ExecuteAsync(store, """
            INSERT INTO personal_cloud_provider_sources(instance_id,task_id,source_json) VALUES(@i,@t,@s);
            INSERT INTO personal_cloud_entity_versions VALUES(@i,'tasks',@t,4,0);
            INSERT INTO personal_cloud_workspace_records(instance_id,kind,entity_id,entity_version,canonical_json) VALUES(@i,'tasks',@t,4,@r);
            """, ("@i", Instance), ("@t", taskId), ("@s", source),
            ("@r", JsonSerializer.Serialize(new { id = taskId, sourceOwnerDeviceId = owner })));
    }

    private static Task SetOwnerAsync(SqliteTaskStore store, string taskId, string owner) => ExecuteAsync(store,
        "UPDATE personal_cloud_workspace_records SET canonical_json=json_set(canonical_json,'$.sourceOwnerDeviceId',@o) WHERE entity_id=@t",
        ("@t", taskId), ("@o", owner));

    private static async Task ExecuteAsync(SqliteTaskStore store, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new SqliteConnection($"Data Source={store.DatabasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<IReadOnlyList<JsonElement>> TakeoversAsync(SqliteTaskStore store) =>
        (await store.GetPendingPersonalCloudOutboxAsync(Instance, Device))
            .Where(entry => entry.Operation == PersonalCloudK0Protocol.SourceTakeoverOperation)
            .Select(entry => JsonDocument.Parse(entry.CanonicalJson).RootElement.Clone()).ToArray();

    [Fact]
    public async Task A_candidate_that_matches_a_task_here_is_asked_for_once()
    {
        var store = await CreateAsync("one");
        await AddCloudTaskAsync(store, "cloud_task_one", "one", "device_takeover_old");

        Assert.Equal(1, await store.QueuePersonalCloudSourceTakeoversAsync(Instance, Device,
            [new("cloud_task_one", IntegrationIds.Todoist, Hash("one")), new("cloud_task_unknown", IntegrationIds.Todoist, Hash("two")),
             new("cloud_task_one_wrong", IntegrationIds.Todoist, Hash("other"))]));
        var takeover = Assert.Single(await TakeoversAsync(store));
        Assert.Equal("cloud_task_one", takeover.GetProperty("entityId").GetString());
        Assert.Equal(4, takeover.GetProperty("baseEntityVersion").GetInt64());
        Assert.Equal(Hash("one"), takeover.GetProperty("payload").GetProperty("externalIdHash").GetString());
        Assert.Equal(IntegrationIds.Todoist, takeover.GetProperty("payload").GetProperty("integrationKind").GetString());
        Assert.Equal(2, takeover.GetProperty("payload").EnumerateObject().Count());

        // The same task is not asked for twice while the first request waits.
        Assert.Equal(0, await store.QueuePersonalCloudSourceTakeoversAsync(Instance, Device, [new("cloud_task_one", IntegrationIds.Todoist, Hash("one"))]));
        Assert.Single(await TakeoversAsync(store));
        // A source that doesn't match the task here is never sent.
        Assert.Equal(0, await store.QueuePersonalCloudSourceTakeoversAsync(Instance, Device, [new("cloud_task_one", IntegrationIds.MicrosoftToDo, Hash("one"))]));
    }

    [Fact]
    public async Task A_task_the_cloud_hands_over_is_linked_to_its_Connected_item()
    {
        var store = await CreateAsync("one", "two");
        await AddCloudTaskAsync(store, "cloud_task_one", "one", "device_takeover_old");
        await AddCloudTaskAsync(store, "cloud_task_two", "two", "device_takeover_old");
        Assert.Equal(0, await store.LinkPersonalCloudTakenOverSourcesAsync(Instance, Device));

        await SetOwnerAsync(store, "cloud_task_one", Device);
        Assert.Equal(1, await store.LinkPersonalCloudTakenOverSourcesAsync(Instance, Device));

        var item = (await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true)).Single(i => i.ExternalId == "one");
        Assert.Equal(ProviderSourceAdoptionStates.Adopted, item.AdoptionState);
        Assert.Equal("cloud_task_one", item.AdoptedTaskId);
        var task = (await store.GetTaskAsync("cloud_task_one"))!;
        Assert.Equal("one", task.SourceExternalId);
        Assert.Equal(IntegrationIds.Todoist, task.SourceIntegrationId);
        Assert.Equal("Synthetic cloud one", task.Title);
        // Nothing is uploaded for the link, and the task kept by the old computer stays as it was.
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        Assert.Equal(ProviderSourceAdoptionStates.NotAdopted,
            (await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist)).Single(i => i.ExternalId == "two").AdoptionState);
        Assert.Equal(0, await store.LinkPersonalCloudTakenOverSourcesAsync(Instance, Device));
    }

    [Fact]
    public async Task A_task_waits_for_its_item_to_appear_in_Connected()
    {
        var store = await CreateAsync();
        await AddCloudTaskAsync(store, "cloud_task_one", "one", Device);
        Assert.Equal(0, await store.LinkPersonalCloudTakenOverSourcesAsync(Instance, Device));

        _todoist.Add("one", "Synthetic one");
        Assert.True((await new TaskSyncEngine(store).SyncAsync(_todoist.Provider)).Success);
        Assert.Equal(1, await store.LinkPersonalCloudTakenOverSourcesAsync(Instance, Device));
        Assert.Equal("cloud_task_one", (await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true)).Single().AdoptedTaskId);

        // The next refresh keeps that one task up to date and adds no second one.
        _todoist.Add("one", "Synthetic renamed one");
        Assert.True((await new TaskSyncEngine(store).SyncAsync(_todoist.Provider)).Success);
        Assert.Equal("cloud_task_one", (await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true)).Single().AdoptedTaskId);
        Assert.Equal("Synthetic renamed one", (await store.GetTaskAsync("cloud_task_one"))!.Title);
        await using var connection = new SqliteConnection($"Data Source={store.DatabasePath}");
        await connection.OpenAsync();
        await using var count = connection.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM tasks";
        Assert.Equal(1L, (long)(await count.ExecuteScalarAsync())!);
    }

    [Fact]
    public void The_takeover_mutation_is_an_observation_with_a_cost()
    {
        Assert.True(PersonalCloudProviderObservationCodec.IsObservation(PersonalCloudK0Protocol.SourceTakeoverOperation));
        Assert.Equal(50, PersonalCloudMutationCost.Weights[PersonalCloudK0Protocol.SourceTakeoverOperation]);
        Assert.Throws<PersonalCloudK0ContractException>(() => PersonalCloudProviderObservationCodec.CreateTakeover(
            Instance, Device, "takeover_x", 1, "task_x", 1, IntegrationIds.Todoist, "RAW-ID", "2026-12-25T00:00:00.000Z"));
    }

    [Theory]
    [InlineData("{\"protocolVersion\":1,\"candidatesPath\":\"/v1/provider/takeover-candidates\"}", true)]
    [InlineData(null, false)]
    public async Task The_cloud_says_whether_it_offers_takeover(string? capability, bool expected)
    {
        var health = await new PersonalCloudHealthClient(new HttpClient(new HealthHandler(capability)))
            .InspectAsync(new("https://synthetic.example.test/"));
        Assert.Equal(expected, health.SupportsSourceTakeover);
    }

    [Theory]
    [InlineData("{\"protocolVersion\":1}")]
    [InlineData("{\"protocolVersion\":2,\"candidatesPath\":\"/v1/provider/takeover-candidates\"}")]
    [InlineData("{\"protocolVersion\":1,\"candidatesPath\":\"/other\"}")]
    public async Task An_invalid_takeover_capability_is_refused(string capability) =>
        await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() =>
            new PersonalCloudHealthClient(new HttpClient(new HealthHandler(capability))).InspectAsync(new("https://synthetic.example.test/")));

    private sealed class HealthHandler(string? capability) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var capabilities = capability is null ? "{}" : "{\"sourceTakeover\":" + capability + "}";
            var body = $$"""{"status":"ok","protocolVersion":1,"product":"tasks","artifactVersion":"test","schemaVersion":31,"capabilities":{{capabilities}}}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}
