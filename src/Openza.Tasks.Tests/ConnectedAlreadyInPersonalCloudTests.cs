using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Core.Sync;

namespace Openza.Tasks.Tests;

/// <summary>
/// Issue 251, step 2: a Todoist task that Personal Cloud already brought here from another computer
/// is not offered again under Connected, and adding it is refused, so it never becomes a second task.
/// </summary>
public sealed class ConnectedAlreadyInPersonalCloudTests : IDisposable
{
    private const string Instance = "instance_connected_match";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "openza-connected-cloud-match", Guid.NewGuid().ToString("N"));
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

    // What a pull from Personal Cloud leaves behind for a task that another computer added from Todoist.
    private static async Task AddCloudTaskAsync(SqliteTaskStore store, string taskId, string todoistId, string integration = IntegrationIds.Todoist)
    {
        await store.UpsertTaskAsync(new() { Id = taskId, Title = "Synthetic cloud " + todoistId, SpaceId = SpaceIds.Default });
        var source = PersonalCloudK0Codec.Serialize(PersonalCloudK0Mapper.CreateSafeSourceDescriptor(new()
        {
            Id = taskId, Title = "Synthetic cloud " + todoistId, SourceIntegrationId = integration, SourceExternalId = todoistId,
        })!);
        await ExecuteAsync(store, "INSERT INTO personal_cloud_provider_sources(instance_id,task_id,source_json) VALUES(@i,@t,@s)",
            ("@i", Instance), ("@t", taskId), ("@s", source));
    }

    private static async Task ExecuteAsync(SqliteTaskStore store, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new SqliteConnection($"Data Source={store.DatabasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> CountTasksAsync(SqliteTaskStore store)
    {
        await using var connection = new SqliteConnection($"Data Source={store.DatabasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM tasks";
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<ProviderSourceItem> SourceAsync(SqliteTaskStore store, string todoistId) =>
        (await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeIgnored: true)).Single(item => item.ExternalId == todoistId);

    [Fact]
    public async Task A_subtask_already_in_Personal_Cloud_is_not_added_under_its_added_parent()
    {
        var store = await CreateAsync("parent");
        var parent = await SourceAsync(store, "parent");
        Assert.NotNull(await store.AdoptProviderSourceItemAsync(parent.Id));
        await AddCloudTaskAsync(store, "cloud_task_child", "child");
        var before = await CountTasksAsync(store);

        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_child", IntegrationId = IntegrationIds.Todoist, ProviderConnectionId = parent.ProviderConnectionId,
            ExternalId = "child", ParentExternalId = "parent", Title = "Synthetic child",
        });

        Assert.Equal(before, await CountTasksAsync(store));
        Assert.Equal(ProviderSourceAdoptionStates.NotAdopted, (await SourceAsync(store, "child")).AdoptionState);
    }

    [Fact]
    public async Task A_Todoist_task_already_in_Personal_Cloud_is_not_offered_or_added_again()
    {
        var store = await CreateAsync("one", "two");
        await AddCloudTaskAsync(store, "cloud_task_one", "one");
        var one = await SourceAsync(store, "one");
        var two = await SourceAsync(store, "two");

        Assert.Equal([one.Id], await store.GetProviderSourceItemIdsAlreadyInPersonalCloudAsync());

        var before = await CountTasksAsync(store);
        Assert.Null(await store.AdoptProviderSourceItemAsync(one.Id));
        Assert.Null(Assert.Single(await store.AdoptProviderSourceItemsAsync([(one.Id, SpaceIds.Default)])));
        Assert.Equal(before, await CountTasksAsync(store));
        Assert.Equal(ProviderSourceAdoptionStates.NotAdopted, (await SourceAsync(store, "one")).AdoptionState);

        // A task that is only in Todoist is added as before.
        Assert.NotNull(await store.AdoptProviderSourceItemAsync(two.Id));
        Assert.Equal(before + 1, await CountTasksAsync(store));
    }

    [Fact]
    public async Task A_skipped_item_already_in_Personal_Cloud_is_not_offered_either()
    {
        var store = await CreateAsync("one");
        var one = await SourceAsync(store, "one");
        Assert.True(await store.SkipProviderSourceItemAsync(one.Id));
        await AddCloudTaskAsync(store, "cloud_task_one", "one");

        Assert.Equal([one.Id], await store.GetProviderSourceItemIdsAlreadyInPersonalCloudAsync());
    }

    [Fact]
    public async Task Only_the_same_app_and_item_match()
    {
        var store = await CreateAsync("one");
        await AddCloudTaskAsync(store, "cloud_task_other_item", "another");
        await AddCloudTaskAsync(store, "cloud_task_other_app", "one", IntegrationIds.MicrosoftToDo);

        Assert.Empty(await store.GetProviderSourceItemIdsAlreadyInPersonalCloudAsync());
        Assert.NotNull(await store.AdoptProviderSourceItemAsync((await SourceAsync(store, "one")).Id));
    }

    [Fact]
    public async Task A_cloud_task_that_was_deleted_does_not_hide_the_item()
    {
        var store = await CreateAsync("one", "two");
        await AddCloudTaskAsync(store, "cloud_task_one", "one");
        await AddCloudTaskAsync(store, "cloud_task_two", "two");
        await ExecuteAsync(store,
            "INSERT INTO personal_cloud_tombstones(instance_id,product,entity_id,entity_version,deleted_at,purge_after) VALUES(@i,'tasks',@e,2,0,NULL)",
            ("@i", Instance), ("@e", "cloud_task_one"));
        await ExecuteAsync(store, "DELETE FROM tasks WHERE id=@t", ("@t", "cloud_task_two"));

        Assert.Empty(await store.GetProviderSourceItemIdsAlreadyInPersonalCloudAsync());
    }

    [Fact]
    public async Task An_item_this_computer_already_added_is_left_alone()
    {
        var store = await CreateAsync("one");
        var adopted = await store.AdoptProviderSourceItemAsync((await SourceAsync(store, "one")).Id);
        Assert.NotNull(adopted);
        await ExecuteAsync(store, "INSERT INTO personal_cloud_provider_sources(instance_id,task_id,source_json) VALUES(@i,@t,@s)",
            ("@i", Instance), ("@t", adopted!.Id),
            ("@s", PersonalCloudK0Codec.Serialize(PersonalCloudK0Mapper.CreateSafeSourceDescriptor(adopted)!)));

        Assert.Empty(await store.GetProviderSourceItemIdsAlreadyInPersonalCloudAsync());
        // Adding it again still returns the task this computer already has.
        Assert.Equal(adopted.Id, (await store.AdoptProviderSourceItemAsync((await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true)).Single().Id))?.Id);
    }
}
