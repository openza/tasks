using System.Text.Json;
using System.Text.Json.Nodes;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Tests;

/// <summary>A newer cloud accepts a task for an item another computer only listed, so a parked one is sent again.</summary>
public sealed partial class PersonalCloudBatchSyncTests
{
    private static string ClaimCapabilities(Handler handler) =>
        handler.CapabilityOverride![..^1] + ",\"sourceClaim\":{\"protocolVersion\":1}}";

    [Fact]
    public async Task A_task_refused_for_a_listed_item_is_sent_again_with_its_tick_once_the_cloud_can_take_it()
    {
        var (store, handler) = await ConflictStoreAsync();
        await RefusedCopyAndCatalogOnlyAsync(store, handler);
        await store.CompleteTaskWithPersonalCloudIntentAsync("task_refused_copy", DateTimeOffset.UtcNow, 1, Instance, Device);

        await (await CreateClientAsync(store, handler)).SyncAsync();
        Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        // Changed again while held: this takes a sequence number that an earlier parked change had.
        await PatchAsync(store, "task_refused_copy", "notes", "Added while held");
        await (await CreateClientAsync(store, handler)).SyncAsync();

        // The cloud is updated.
        handler.CapabilityOverride = ClaimCapabilities(handler);
        handler.ConflictEntity = null;
        await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        var queued = (await store.GetPendingPersonalCloudOutboxAsync(Instance, Device))
            .Where(entry => entry.EntityId == "task_refused_copy").OrderBy(entry => entry.DeviceSequence).ToArray();
        Assert.Equal(["task.createRich", "task.complete", "task.patch"], queued.Select(entry => entry.Operation));
        Assert.Equal([queued[0].DeviceSequence, queued[0].DeviceSequence + 1, queued[0].DeviceSequence + 2], queued.Select(entry => entry.DeviceSequence));

        await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.DoesNotContain(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device), entry => entry.EntityId == "task_refused_copy");
        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
    }

    [Fact]
    public async Task A_task_refused_a_second_time_is_left_to_the_person()
    {
        var (store, handler) = await ConflictStoreAsync();
        await RefusedCopyAndCatalogOnlyAsync(store, handler);
        handler.CapabilityOverride = ClaimCapabilities(handler);

        for (var pass = 0; pass < 4; pass++) await (await CreateClientAsync(store, handler)).SyncAsync();

        // Sent again once, then the owner is asked as before.
        Assert.Single(AdoptRequests(store, handler));
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device) is var pending
            ? pending.Where(entry => entry.Operation == "task.createRich") : []);
    }

    [Fact]
    public async Task A_task_is_not_sent_again_while_the_other_computer_is_adding_the_item()
    {
        var (store, handler) = await ConflictStoreAsync();
        await RefusedCopyAndCatalogOnlyAsync(store, handler);
        var catalog = CatalogElsewhere(version: 2); catalog["adoptedTaskId"] = "task_added_elsewhere";
        handler.ChangePageJson = PersonalCloudWorkspaceTests.Page(2, catalog: [catalog]);
        handler.CapabilityOverride = ClaimCapabilities(handler);

        await (await CreateClientAsync(store, handler)).SyncAsync();
        await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.DoesNotContain(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device), entry => entry.EntityId == "task_refused_copy");
        Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
    }
}
