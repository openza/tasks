using System.Text.Json;
using System.Text.Json.Nodes;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Tests;

/// <summary>
/// The connected-app item of a task added here belongs to another computer, which has it in its Connected list but
/// never added it. This computer asks that computer to add it, then joins the copy that arrives.
/// </summary>
public sealed partial class PersonalCloudBatchSyncTests
{
    [Fact]
    public async Task A_refused_copy_of_an_item_only_in_another_computers_Connected_list_asks_that_computer_to_add_it_once()
    {
        var (store, handler) = await ConflictStoreAsync();
        await RefusedCopyAndCatalogOnlyAsync(store, handler);

        await (await CreateClientAsync(store, handler)).SyncAsync();

        // Nothing to choose while the owner is expected to add it.
        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.NotNull(await store.GetTaskAsync("task_refused_copy"));
        var request = Assert.Single(AdoptRequests(store, handler));
        Assert.Equal(("device_other_computer", "catalog_elsewhere", "space_test"),
            (request.GetProperty("bridgeDeviceId").GetString(), request.GetProperty("catalogId").GetString(), request.GetProperty("spaceId").GetString()));

        await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.Single(AdoptRequests(store, handler));
    }

    [Fact]
    public async Task Once_the_other_computer_adds_the_item_the_refused_copy_joins_its_copy()
    {
        var (store, handler) = await ConflictStoreAsync();
        var created = await RefusedCopyAndCatalogOnlyAsync(store, handler, notesAtStart: "Written when added", projectId: "project_test");
        await (await CreateClientAsync(store, handler)).SyncAsync();
        Assert.Single(AdoptRequests(store, handler));

        // The other computer adds it: its copy has only what the connected app knows.
        var cloud = JsonSerializer.SerializeToNode(PersonalCloudWorkspaceTests.TaskRecord("task_added_elsewhere", 1, projectId: null))!.AsObject();
        foreach (var name in new[] { "title", "spaceId", "projectId", "workflowStatus", "priority", "plannedOn", "plannedAt", "deadlineOn",
            "deadlineAt", "scheduledStart", "scheduledEnd", "durationMinutes", "recurrenceRule" })
            cloud[name] = created[name]?.DeepClone();
        cloud["projectId"] = null; cloud["notes"] = null; cloud["labels"] = new JsonArray(); cloud["sourceOwnerDeviceId"] = "device_other_computer";
        cloud["source"] = JsonNode.Parse(PersonalCloudK0Codec.Serialize(JoinSource));
        var catalog = CatalogElsewhere(version: 2); catalog["adoptedTaskId"] = "task_added_elsewhere";
        handler.CurrentCheckpoint = 3;
        handler.ChangePageJson = PersonalCloudWorkspaceTests.Page(3, tasks: [cloud], catalog: [catalog]);

        await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.Null(await store.GetTaskAsync("task_refused_copy"));
        var joined = (await store.GetTaskAsync("task_added_elsewhere"))!;
        Assert.Equal(("Written when added", "project_test"), (joined.Notes, joined.ProjectId));
    }

    [Fact]
    public async Task An_item_skipped_on_the_other_computer_is_not_asked_for()
    {
        var (store, handler) = await ConflictStoreAsync();
        await RefusedCopyAndCatalogOnlyAsync(store, handler, skipped: true);

        await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.Empty(AdoptRequests(store, handler));
        Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
    }

    [Fact]
    public async Task When_the_cloud_refuses_the_request_the_card_comes_back_and_uploads_go_on()
    {
        var (store, handler) = await ConflictStoreAsync();
        await RefusedCopyAndCatalogOnlyAsync(store, handler);
        await (await CreateClientAsync(store, handler)).SyncAsync();
        Assert.Single(AdoptRequests(store, handler));

        var queued = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device), entry => entry.Operation == "provider.intent.request");
        handler.ConflictEntity = queued.EntityId; handler.ConflictOperation = "provider.intent.request"; handler.ConflictCode = "invalid_transition";
        await PatchAsync(store, "task_second", "notes", "Waiting behind it");
        var result = await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.Null(result.BlockedCode);
        Assert.Contains(handler.Envelopes, json => json.Contains("Waiting behind it"));
        Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        // The refused request is gone, and it is not asked again.
        await (await CreateClientAsync(store, handler)).SyncAsync();
        Assert.Empty(AdoptRequests(store, handler));
    }

    private static List<JsonElement> AdoptRequests(Core.Data.SqliteTaskStore store, Handler handler)
    {
        var pending = store.GetPendingPersonalCloudOutboxAsync(Instance, Device).GetAwaiter().GetResult().Select(entry => entry.CanonicalJson);
        return handler.Envelopes.Concat(pending)
            .SelectMany(json => JsonDocument.Parse(json).RootElement is var root && root.TryGetProperty("mutations", out var batch)
                ? batch.EnumerateArray().Select(m => m.Clone()).ToList() : [root.Clone()])
            .Where(m => m.TryGetProperty("operation", out var op) && op.GetString() == "provider.intent.request")
            .Select(m => m.GetProperty("payload").GetProperty("intent"))
            .Where(i => i.GetProperty("action").GetString() == "adopt")
            .GroupBy(i => i.GetRawText()).Select(g => g.First()).ToList();
    }

    private static JsonObject CatalogElsewhere(long version = 1, bool skipped = false) => JsonSerializer.SerializeToNode(new
    {
        id = "catalog_elsewhere", bridgeDeviceId = "device_other_computer", scopeId = (string?)null,
        source = JsonNode.Parse(PersonalCloudK0Codec.Serialize(JoinSource)), isSkipped = skipped,
        available = true, adoptedTaskId = (string?)null, labelNames = Array.Empty<string>(), projectChoices = Array.Empty<object>(),
        entityVersion = version, createdAt = "2026-10-13T00:00:00.000Z", updatedAt = "2026-10-13T00:00:00.000Z",
    })!.AsObject();

    private static async Task<JsonObject> RefusedCopyAndCatalogOnlyAsync(Core.Data.SqliteTaskStore store, Handler handler, string? notesAtStart = null, string? projectId = null, bool skipped = false)
    {
        var task = new TaskItem
        {
            Id = "task_refused_copy", Title = JoinSource.Title, SpaceId = "space_test", Notes = notesAtStart, ProjectId = projectId,
            SourceIntegrationId = IntegrationIds.Todoist, SourceExternalId = "synthetic-join", SourceProviderTaskId = "synthetic-join",
        };
        await store.CreateRichTaskWithPersonalCloudIntentAsync(task, Instance, Device, JoinSource);
        var created = JsonNode.Parse(Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device)).CanonicalJson)!["payload"]!["task"]!.AsObject();
        handler.ConflictEntity = task.Id;
        handler.ConflictCode = "source_identity_conflict";
        handler.CurrentCheckpoint = 2;
        handler.ChangePageJson = PersonalCloudWorkspaceTests.Page(2, catalog: [CatalogElsewhere(skipped: skipped)]);
        return created;
    }
}
