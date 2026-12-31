using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Data;

namespace Openza.Tasks.Tests;

/// <summary>Two copies of one connected-app task hold different dates, and the app itself says which is current.</summary>
public sealed partial class PersonalCloudBatchSyncTests
{
    [Theory]
    // The app shows what is here; the cloud copy still has the old app date.
    [InlineData("2027-01-01", "2026-10-02", "2026-10-02", "2027-01-01", "2027-01-01", false)]
    // The app shows the cloud copy's date; here is still the old app date.
    [InlineData("2026-10-02", "2027-01-01", "2026-10-02", "2027-01-01", "2027-01-01", false)]
    // The cloud date was set by someone (it is not what the app had told that computer), so the person chooses.
    [InlineData("2027-01-01", "2026-12-12", "2026-10-02", "2027-01-01", null, true)]
    // The app agrees with neither.
    [InlineData("2027-01-01", "2026-10-02", "2026-10-02", "2027-03-03", null, true)]
    // This computer doesn't see the task in the app.
    [InlineData("2027-01-01", "2026-10-02", "2026-10-02", null, null, true)]
    public async Task Copies_that_differ_only_from_an_old_app_date_take_the_apps(string here, string cloudDate, string cloudSaw,
        string? appSays, string? expected, bool asks)
    {
        var (store, handler) = await ConflictStoreAsync();
        await RefusedCopyAndCloudCopyAsync(store, handler, notesHere: null, notesInCloud: null, plannedOnHere: here, changeCloud: cloud =>
        {
            cloud["plannedOn"] = cloudDate;
            cloud["source"]!["plannedOn"] = cloudSaw;
        });
        if (appSays is not null) await ConnectedAppSaysAsync(store, "task_refused_copy", appSays);

        await (await CreateClientAsync(store, handler)).SyncAsync();

        var cards = await store.GetPersonalCloudTaskConflictsAsync(Instance);
        if (asks)
        {
            Assert.Equal("plannedOn", Assert.Single(Assert.Single(cards).Fields).Name);
            return;
        }
        Assert.Empty(cards);
        Assert.Null(await store.GetTaskAsync("task_refused_copy"));
        Assert.Equal(DateOnly.Parse(expected!), (await store.GetTaskAsync("task_cloud_copy"))!.PlannedOn);
    }

    [Fact]
    public async Task An_app_date_read_before_the_cloud_copys_is_not_taken()
    {
        var (store, handler) = await ConflictStoreAsync();
        await RefusedCopyAndCloudCopyAsync(store, handler, notesHere: null, notesInCloud: null, plannedOnHere: "2027-01-01", changeCloud: cloud =>
        {
            cloud["plannedOn"] = "2026-10-02";
            cloud["source"]!["plannedOn"] = "2026-10-02";
        });
        // The other computer read the app after this one last managed to.
        await ConnectedAppSaysAsync(store, "task_refused_copy", "2027-01-01", seenAt: DateTimeOffset.UnixEpoch);

        await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
    }

    [Fact]
    public async Task An_app_date_not_read_lately_is_not_taken()
    {
        var (store, handler) = await ConflictStoreAsync();
        await RefusedCopyAndCloudCopyAsync(store, handler, notesHere: null, notesInCloud: null, plannedOnHere: "2027-01-01", changeCloud: cloud =>
        {
            cloud["plannedOn"] = "2026-10-02";
            cloud["source"]!["plannedOn"] = "2026-10-02";
        });
        // Read after the cloud copy's values, but this computer's refresh has failed since.
        await ConnectedAppSaysAsync(store, "task_refused_copy", "2027-01-01", seenAt: DateTimeOffset.UtcNow.AddHours(-1));

        await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
    }

    private static async Task ConnectedAppSaysAsync(SqliteTaskStore store, string taskId, string plannedOn, DateTimeOffset? seenAt = null)
    {
        await using var connection = new SqliteConnection($"Data Source={store.DatabasePath};Foreign Keys=False");
        await connection.OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO provider_source_items(id,integration_id,provider_connection_id,external_id,provider_task_id,title,priority,planned_on,adoption_state,adopted_task_id,last_seen_at)
            SELECT 'item_join','todoist','connection_join','synthetic-join','synthetic-join',title,priority,@on,'adopted',id,@seen FROM tasks WHERE id=@id
            """;
        command.Parameters.AddWithValue("@id", taskId);
        command.Parameters.AddWithValue("@on", plannedOn);
        command.Parameters.AddWithValue("@seen", (seenAt ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds());
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }
}
