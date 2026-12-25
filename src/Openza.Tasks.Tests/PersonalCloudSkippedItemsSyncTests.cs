using System.Text.Json;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Tests;

// Skipped Connected items follow the user to every computer (issue 251, question 5).
public sealed class PersonalCloudSkippedItemsSyncTests : IDisposable
{
    private const string Instance = "instance_skip_sync_test";
    private const string Device = "device_this_computer";
    private const string Owner = "device_other_computer";
    private const string Stamp = "2026-12-25T00:00:00.000Z";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "openza-skip-sync-tests", Guid.NewGuid().ToString("N"));
    private long _seq;

    public void Dispose() { try { Directory.Delete(_directory, true); } catch (IOException) { } }

    private async Task<SqliteTaskStore> StoreAsync(string adoptionState = ProviderSourceAdoptionStates.NotAdopted)
    {
        Directory.CreateDirectory(_directory);
        var store = new SqliteTaskStore(Path.Combine(_directory, "tasks.db")); await store.InitializeAsync();
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, true);
        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_item", IntegrationId = IntegrationIds.Todoist, ProviderConnectionId = "todoist_default",
            ExternalId = "todoist-item-1", Title = "Call the bank", AdoptionState = adoptionState,
        });
        return store;
    }

    private static string Hash => SqliteTaskStore.PersonalCloudOpaqueId("", $"{IntegrationIds.Todoist}:todoist-item-1");

    private Task PullCatalogAsync(SqliteTaskStore store, bool skipped, long version, string owner = Owner, bool available = true, string? adoptedTaskId = null, object[]? intents = null) =>
        store.ApplyPersonalCloudChangePageAsync(Instance, Device, PersonalCloudWorkspaceTests.Page(++_seq, catalog:
        [
            new
            {
                id = "catalog_other", bridgeDeviceId = owner, scopeId = (string?)null,
                source = new K0SafeSourceDescriptor { IntegrationKind = IntegrationIds.Todoist, ExternalIdHash = Hash, Title = "Call the bank", RefreshedAt = Stamp },
                isSkipped = skipped, available, adoptedTaskId, labelNames = Array.Empty<string>(), projectChoices = Array.Empty<object>(),
                entityVersion = version, createdAt = Stamp, updatedAt = Stamp,
            },
        ], intents: intents));

    private static object IntentRecord(string id, string action, string state, long version = 1) => new
    {
        id, bridgeDeviceId = Owner, action, catalogId = "catalog_other", spaceId = (string?)null, route = (object?)null,
        state, adoptedTaskId = (string?)null, errorCode = (string?)null, entityVersion = version, createdAt = Stamp, updatedAt = Stamp,
    };

    private static async Task<bool> IsSkippedAsync(SqliteTaskStore store) =>
        (await store.GetProviderSourceItemsAsync(includeIgnored: true)).Single(i => i.Id == "source_item").IsSkipped;

    private static async Task<IReadOnlyList<PersonalCloudK1OutboxEntry>> RequestsAsync(SqliteTaskStore store) =>
        (await store.GetPendingPersonalCloudOutboxAsync(Instance, Device)).Where(e => e.Operation == "provider.intent.request").ToArray();

    private static string Receipt(PersonalCloudK1OutboxEntry entry) => PersonalCloudK0Codec.Serialize(new K0MutationReceipt
    { ProtocolVersion = 1, Product = "tasks", MutationId = entry.MutationId, Outcome = "accepted", EntityId = entry.EntityId, EntityVersion = 1, ChangeSeq = 1, ServerAcceptedAt = Stamp });

    [Fact]
    public async Task An_item_skipped_on_another_computer_is_skipped_here_and_unskipped_with_it()
    {
        var store = await StoreAsync();
        await PullCatalogAsync(store, skipped: true, version: 1);
        Assert.Equal(1, await store.SyncSkippedConnectedItemsWithOtherComputersAsync(Instance, Device));
        Assert.True(await IsSkippedAsync(store));
        Assert.Empty(await RequestsAsync(store));

        await PullCatalogAsync(store, skipped: false, version: 2);
        await store.SyncSkippedConnectedItemsWithOtherComputersAsync(Instance, Device);
        Assert.False(await IsSkippedAsync(store));
        Assert.Empty(await RequestsAsync(store));
        Assert.Equal(0, await store.SyncSkippedConnectedItemsWithOtherComputersAsync(Instance, Device));
    }

    [Fact]
    public async Task Skipping_here_asks_the_owning_computer_once_and_waits_for_its_answer()
    {
        var store = await StoreAsync();
        await PullCatalogAsync(store, skipped: false, version: 1);
        await store.SyncSkippedConnectedItemsWithOtherComputersAsync(Instance, Device);
        Assert.True(await store.SkipProviderSourceItemAsync("source_item"));

        await store.SyncSkippedConnectedItemsWithOtherComputersAsync(Instance, Device);
        var request = Assert.Single(await RequestsAsync(store));
        DispatchCostAssertions.Known(request);
        using (var document = JsonDocument.Parse(request.CanonicalJson))
        {
            var intent = document.RootElement.GetProperty("payload").GetProperty("intent");
            Assert.Equal(Owner, intent.GetProperty("bridgeDeviceId").GetString());
            Assert.Equal("skip", intent.GetProperty("action").GetString());
            Assert.Equal("catalog_other", intent.GetProperty("catalogId").GetString());
        }
        Assert.DoesNotContain("todoist-item-1", request.CanonicalJson);

        // Not sent yet, then sent but not pulled back yet: nothing more is asked and the skip stays.
        await store.SyncSkippedConnectedItemsWithOtherComputersAsync(Instance, Device);
        await store.AcknowledgePersonalCloudMutationAsync(Instance, Device, Receipt(request));
        await store.SyncSkippedConnectedItemsWithOtherComputersAsync(Instance, Device);
        Assert.True(await IsSkippedAsync(store));
        Assert.Empty(await RequestsAsync(store));

        // The owner is working on it.
        await PullCatalogAsync(store, skipped: false, version: 1, intents: [IntentRecord(request.EntityId, "skip", "started", 2)]);
        await store.SyncSkippedConnectedItemsWithOtherComputersAsync(Instance, Device);
        Assert.True(await IsSkippedAsync(store));

        // The owner skipped it.
        await PullCatalogAsync(store, skipped: true, version: 2, intents: [IntentRecord(request.EntityId, "skip", "confirmed", 3)]);
        Assert.Equal(0, await store.SyncSkippedConnectedItemsWithOtherComputersAsync(Instance, Device));
        Assert.True(await IsSkippedAsync(store));
        Assert.Empty(await RequestsAsync(store));
    }

    [Fact]
    public async Task Unskipping_here_asks_the_owner_to_restore()
    {
        var store = await StoreAsync();
        await PullCatalogAsync(store, skipped: true, version: 1);
        await store.SyncSkippedConnectedItemsWithOtherComputersAsync(Instance, Device);
        Assert.True(await store.UnskipProviderSourceItemAsync("source_item"));
        await store.SyncSkippedConnectedItemsWithOtherComputersAsync(Instance, Device);
        var request = Assert.Single(await RequestsAsync(store));
        Assert.Contains("\"action\":\"restore\"", request.CanonicalJson);
        Assert.False(await IsSkippedAsync(store));
    }

    [Fact]
    public async Task A_skip_made_here_before_pairing_is_kept_and_sent_to_the_owner()
    {
        var store = await StoreAsync(ProviderSourceAdoptionStates.Ignored);
        await PullCatalogAsync(store, skipped: false, version: 1);
        await store.SyncSkippedConnectedItemsWithOtherComputersAsync(Instance, Device);
        Assert.True(await IsSkippedAsync(store));
        Assert.Contains("\"action\":\"skip\"", Assert.Single(await RequestsAsync(store)).CanonicalJson);
    }

    [Fact]
    public async Task A_refused_request_is_dropped_and_the_cloud_answer_stands()
    {
        var store = await StoreAsync();
        await PullCatalogAsync(store, skipped: false, version: 1);
        await store.SyncSkippedConnectedItemsWithOtherComputersAsync(Instance, Device);
        await store.SkipProviderSourceItemAsync("source_item");
        await store.SyncSkippedConnectedItemsWithOtherComputersAsync(Instance, Device);
        var request = Assert.Single(await RequestsAsync(store));

        Assert.True(await store.ParkRejectedPersonalCloudTaskAsync(request, "source_identity_conflict", CancellationToken.None));
        Assert.Empty(await RequestsAsync(store));
        await store.SyncSkippedConnectedItemsWithOtherComputersAsync(Instance, Device);
        Assert.False(await IsSkippedAsync(store));
        Assert.Empty(await RequestsAsync(store));
    }

    [Theory]
    [InlineData("own")]
    [InlineData("unavailable")]
    [InlineData("adopted")]
    public async Task Items_this_computer_owns_or_that_cannot_change_are_left_alone(string kind)
    {
        var store = await StoreAsync(ProviderSourceAdoptionStates.Ignored);
        await PullCatalogAsync(store, skipped: false, version: 1, owner: kind == "own" ? Device : Owner,
            available: kind != "unavailable", adoptedTaskId: kind == "adopted" ? "task_somewhere" : null);
        Assert.Equal(0, await store.SyncSkippedConnectedItemsWithOtherComputersAsync(Instance, Device));
        Assert.True(await IsSkippedAsync(store));
        Assert.Empty(await RequestsAsync(store));
    }
}
