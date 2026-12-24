using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Desktop.Services;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Tests;

/// <summary>Ordinary edits after the first sync: one Sync empties the queue or says what is left.</summary>
public sealed partial class PersonalCloudInitialSyncProgressTests
{
    [Theory]
    [InlineData(false, 250)]
    [InlineData(true, 125)]
    public async Task One_sync_uploads_all_250_queued_changes(bool batch, int expectedPosts)
    {
        var (store, service, handler, _, _) = await CreateAsync(beginInitialSync: false);
        handler.BatchEnabled = batch;
        await QueueAsync(store, 250);
        Assert.Equal(new(250, 0), await store.GetPersonalCloudWaitingChangesAsync(Instance, Device));

        var result = await service.SyncAsync();

        Assert.Null(result.BlockedCode);
        Assert.Equal(250, result.PushedMutations);
        Assert.Equal(expectedPosts, handler.MutationPosts);
        Assert.Equal(new(0, 0), await store.GetPersonalCloudWaitingChangesAsync(Instance, Device));
    }

    [Fact]
    public async Task Small_queue_still_uses_a_single_pass()
    {
        var (store, service, handler, _, _) = await CreateAsync(beginInitialSync: false);
        await QueueAsync(store, 3);
        Assert.Equal(3, (await service.SyncAsync()).PushedMutations);
        Assert.Equal(1, handler.Checkpoints);
        Assert.Equal(0, (await service.SyncAsync()).PushedMutations);
        Assert.Equal(2, handler.Checkpoints);
    }

    [Fact]
    public async Task Daily_budget_stops_the_drain_and_keeps_the_remaining_changes()
    {
        var policy = new PersonalCloudDispatchPolicy(Path.Combine(_directory, "dispatch"),
            new(120, 10000, 45000), resumeJitter: () => TimeSpan.Zero);
        var (store, service, handler, _, _) = await CreateAsync(beginInitialSync: false, policy);
        await QueueAsync(store, 250);

        var result = await service.SyncAsync();

        Assert.Equal("local_budget_exceeded", result.BlockedCode);
        Assert.Equal(120, result.PushedMutations);
        Assert.Equal(120, handler.Mutations);
        Assert.Equal(new(130, 0), await store.GetPersonalCloudWaitingChangesAsync(Instance, Device));
        Assert.Equal(130, (await service.GetDispatchStatusAsync())!.PendingEnvelopes);
    }

    [Fact]
    public async Task Rejected_change_ends_the_drain_without_repeating_requests()
    {
        var (store, service, handler, _, _) = await CreateAsync(beginInitialSync: false);
        await QueueAsync(store, 150);
        handler.Conflict = true;
        handler.ConflictCode = "mutation_id_reused";

        var result = await service.SyncAsync();

        Assert.Equal("mutation_id_reused", result.BlockedCode);
        Assert.Equal(1, handler.MutationPosts);
        Assert.Equal(new(150, 0), await store.GetPersonalCloudWaitingChangesAsync(Instance, Device));
    }

    [Theory]
    [InlineData(null, "Connected", "Sync complete", 0)]
    [InlineData(120, "Uploads paused", "130 changes still waiting to upload", 130)]
    public async Task Desktop_status_after_one_sync_of_250_changes_matches_the_queue(int? dailyLimit, string status, string notice, int waiting)
    {
        using var ui = new TestUiThread();
        await ui.SwitchTo();
        var policy = dailyLimit is { } limit ? new PersonalCloudDispatchPolicy(Path.Combine(_directory, "dispatch"),
            new(limit, 10000, 45000), resumeJitter: () => TimeSpan.Zero) : null;
        var (store, service, _, _, _) = await CreateAsync(beginInitialSync: false, policy);
        await QueueAsync(store, 250);
        var preferences = new DesktopPreferencesStore(Path.Combine(_directory, "settings.json"));
        await preferences.SaveAsync(new() { AutomaticSyncEnabled = false, AutomaticRestorePointsEnabled = false });
        var vm = new MainWindowViewModel(store, new InMemoryCredentialStore(), preferencesStore: preferences, personalCloudSetup: service);

        await vm.RunTodoistSyncAsync();

        Assert.Equal(waiting, vm.CloudChangesWaiting);
        Assert.Equal(status, vm.PersonalCloudStatusText);
        Assert.EndsWith(notice, vm.SyncNotice);
        if (waiting > 0) Assert.Contains("130 changes remain pending", vm.PersonalCloudSummaryText);
    }

    private static async Task QueueAsync(SqliteTaskStore store, int count)
    {
        for (var index = 0; index < count; index++)
            await store.CreateTaskWithPersonalCloudIntentAsync(
                new() { Id = $"local_queued_{index:D8}", Title = "Synthetic", SpaceId = SpaceIds.Default }, Instance, Device);
    }
}
