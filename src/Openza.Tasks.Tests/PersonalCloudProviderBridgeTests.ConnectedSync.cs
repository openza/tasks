using System.Net;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Application.Runtime;
using Openza.Tasks.Application.Sync;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Tests;

// One "Sync now" with the real refresh and the real request delivery against a made-up Todoist account.
public sealed partial class PersonalCloudProviderBridgeTests
{
    private const string OtherAccount = "synthetic-account-b";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Waiting_completion_of_a_task_completed_long_ago_is_confirmed_without_a_call(bool accountWasNotRecorded)
    {
        var run = await ConnectedAsync("complete");
        await run.CompletedLongAgoAsync();
        if (accountWasNotRecorded) await run.ExecuteAsync("UPDATE provider_source_items SET source_account=NULL");

        await run.SyncAsync();

        Assert.Equal("externalCommand.confirm", await run.ResultAsync());
        Assert.Empty(run.Todoist.Writes);
        Assert.Equal("pending_desktop", (await run.CommandAsync()).State);
    }

    [Fact]
    public async Task Waiting_reopen_of_a_task_completed_long_ago_reopens_it_in_Todoist()
    {
        var run = await ConnectedAsync("reopen");
        await run.CompletedLongAgoAsync();

        await run.SyncAsync();

        Assert.Equal(["/tasks/private-id/reopen"], run.Todoist.Writes);
        Assert.Equal("externalCommand.confirm", await run.ResultAsync());
        // Neither this result nor the next refresh completes the task again.
        await run.SyncAsync();
        Assert.Equal(TaskCompletionState.Open, (await run.Store.GetTaskAsync(TaskId))!.CompletionState);
        Assert.Single(run.Todoist.Writes);
    }

    [Fact]
    public async Task Reopen_that_Todoist_refuses_stays_visible_and_can_be_retried()
    {
        var run = await ConnectedAsync("reopen");
        await run.CompletedLongAgoAsync();
        run.Todoist.WriteFailure = HttpStatusCode.NotFound;

        await run.SyncAsync();

        Assert.Equal("externalCommand.reject", await run.ResultAsync());
        await run.Store.ApplyPersonalCloudChangePageAsync(Instance, Device, CommandPage(43, "rejected", "provider_rejected", 42, "reopen"));
        await run.ExecuteAsync("UPDATE personal_cloud_provider_attempts SET state='settled'");
        Assert.True(Assert.Single(await run.Store.GetPersonalCloudProviderRequestStatusAsync(Instance)).CanRetry);
    }

    [Fact]
    public async Task Reopen_waits_while_nobody_knows_whose_task_it_was()
    {
        var run = await ConnectedAsync("reopen", shared: true);
        await run.CompletedLongAgoAsync();
        await run.ExecuteAsync("UPDATE provider_source_items SET source_account=NULL");

        await run.SyncAsync();

        Assert.Equal("pending_desktop", (await run.CommandAsync()).State);
        Assert.Null(await run.ResultAsync());
        Assert.Empty(run.Todoist.Writes);

        // Todoist itself says that the task is completed, so the connected account can see it.
        run.Todoist.CompletedTasksAreNotFound = false;
        await run.SyncAsync();
        Assert.Equal(["/tasks/private-id/reopen"], run.Todoist.Writes);
    }

    [Theory]
    [InlineData("complete", false)]
    [InlineData("reopen", false)]
    [InlineData("complete", true)]
    [InlineData("reopen", true)]
    public async Task Request_waits_while_another_account_is_connected(string command, bool completed)
    {
        var run = await ConnectedAsync(command);
        if (completed) await run.CompletedLongAgoAsync();
        run.Todoist.Account = OtherAccount;

        for (var pass = 0; pass < 2; pass++) await run.SyncAsync();

        Assert.Equal("pending_desktop", (await run.CommandAsync()).State);
        Assert.Null(await run.ResultAsync());
        Assert.Empty(run.Todoist.Writes);
        Assert.Empty(await run.Store.GetMissingProviderTasksAsync());
    }

    [Fact]
    public async Task Completion_request_for_a_deleted_task_is_still_cancelled()
    {
        var run = await ConnectedAsync("complete");
        run.Todoist.Add("private-id", "Provider title").Deleted = true;

        await run.SyncAsync();

        Assert.Empty(await run.Store.GetPersonalCloudProviderCommandsAsync(Instance));
        Assert.Equal(1, await run.CountAsync("personal_cloud_provider_command_cancellations WHERE reason='missing_source'"));
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 120)]
    [InlineData(true, 1)]
    [InlineData(true, 120)]
    public async Task Reopen_that_was_dismissed_or_refused_leaves_the_task_open(bool refused, int completedDaysAgo)
    {
        var run = await ConnectedAsync("reopen");
        await run.CompletedLongAgoAsync(completedDaysAgo);
        await run.KnownToCloudAsync("open");
        if (refused) await run.Store.ApplyPersonalCloudChangePageAsync(Instance, Device, CommandPage(43, "rejected", "provider_rejected", 42, "reopen"));
        else await run.Bridge.DismissAsync(TaskId);

        for (var pass = 0; pass < 2; pass++) await run.SyncAsync();
        await run.Store.PrepareProviderObservedCompletionsAsync(Instance, Device, "test");

        Assert.Equal(TaskCompletionState.Open, (await run.Store.GetTaskAsync(TaskId))!.CompletionState);
        Assert.Equal(0, await run.CountAsync("personal_cloud_provider_observed_reopens"));
        Assert.Equal(0, await run.CountAsync("personal_cloud_outbox WHERE operation='task.providerObservedCompletion'"));
        Assert.Empty(run.Todoist.Writes);

        // Open in Todoist again, and completed there later: that completion counts.
        run.Todoist.Add("private-id", "Provider title");
        await run.SyncAsync();
        run.Todoist.Add("private-id", "Provider title").CompletedAt = DateTimeOffset.UtcNow;
        await run.SyncAsync();
        Assert.Equal(TaskCompletionState.Completed, (await run.Store.GetTaskAsync(TaskId))!.CompletionState);
        Assert.Equal(1, await run.CountAsync("personal_cloud_provider_observed_reopens WHERE observation='completed'"));
    }

    [Fact]
    public async Task Old_result_of_a_dismissed_reopen_does_not_hide_a_new_completion()
    {
        var run = await ConnectedAsync("reopen");
        await run.CompletedLongAgoAsync(1);
        await run.Bridge.DismissAsync(TaskId);
        run.Todoist.Add("private-id", "Provider title");
        await run.SyncAsync();

        // The cloud repeats the cancellation, and a new full download forgets the local copy of the request.
        await run.ExecuteAsync("DELETE FROM personal_cloud_provider_commands");
        await run.Store.ApplyPersonalCloudChangePageAsync(Instance, Device, CommandPage(43, "rejected", "provider_rejected", 42, "reopen"));
        run.Todoist.Add("private-id", "Provider title").CompletedAt = DateTimeOffset.UtcNow;
        await run.SyncAsync();

        Assert.Equal(TaskCompletionState.Completed, (await run.Store.GetTaskAsync(TaskId))!.CompletionState);
    }

    [Fact]
    public async Task Completing_in_Openza_ends_a_dismissed_reopen()
    {
        var run = await ConnectedAsync("reopen");
        await run.CompletedLongAgoAsync(1);
        await run.Bridge.DismissAsync(TaskId);
        await run.Store.CompleteTaskAsync(TaskId);
        await run.ExecuteAsync("DELETE FROM pending_completions; UPDATE tasks SET completion_state='open',completed_at=NULL");

        await run.SyncAsync();

        Assert.Equal(TaskCompletionState.Completed, (await run.Store.GetTaskAsync(TaskId))!.CompletionState);
    }

    [Fact]
    public async Task Reopen_dismissed_on_another_computer_undoes_a_completion_that_was_only_seen_here()
    {
        var run = await ConnectedAsync("reopen");
        await run.CompletedLongAgoAsync(1);
        await run.KnownToCloudAsync("open");
        await run.ExecuteAsync($"UPDATE tasks SET completion_state='completed',completed_at={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");

        await run.Store.ApplyPersonalCloudChangePageAsync(Instance, Device, CommandPage(43, "rejected", "provider_rejected", 42, "reopen"));
        await run.SyncAsync();

        Assert.Equal(TaskCompletionState.Open, (await run.Store.GetTaskAsync(TaskId))!.CompletionState);
    }

    [Theory]
    [InlineData("cancelled", TaskCompletionState.Open)]
    [InlineData("rejected", TaskCompletionState.Open)]
    // Reopened in the app itself: the cloud never had a request, so the app's later completion counts.
    [InlineData(null, TaskCompletionState.Completed)]
    public async Task Reopen_that_ended_on_another_computer_is_not_undone_here(string? endedAs, TaskCompletionState expected)
    {
        var run = await ConnectedAsync("reopen", handler: new DeliveryHandler { Superseded = true, EndedAs = endedAs });
        await run.CompletedLongAgoAsync(1);

        for (var pass = 0; pass < 3; pass++) await run.SyncAsync();

        Assert.Empty(await run.Store.GetPersonalCloudProviderCommandsAsync(Instance));
        Assert.Equal(expected, (await run.Store.GetTaskAsync(TaskId))!.CompletionState);
        Assert.Empty(run.Todoist.Writes);
    }

    private async Task<ConnectedRun> ConnectedAsync(string command, bool shared = false, DeliveryHandler? handler = null)
    {
        var store = await StoreAsync($"connected-{Guid.NewGuid():N}.db");
        var todoist = new FakeTodoist();
        todoist.Add("private-id", "Provider title").Shared = shared;
        handler ??= new DeliveryHandler();
        handler.Command = command;
        var bridge = await BridgeAsync(store, handler);
        var cloud = new BridgeOnlyCloud(bridge);
        var service = new ConnectedSyncApplicationService(store, new TodoistResolver(todoist), OpenzaRuntimeContext.Create(OpenzaChannel.Dev, _directory), cloud);
        var run = new ConnectedRun(store, todoist, service, bridge);
        await new Openza.Tasks.Core.Sync.TaskSyncEngine(store).SyncAsync(todoist.Provider);
        await run.ExecuteAsync($"""
            UPDATE provider_source_items SET adoption_state='adopted',adopted_task_id='{TaskId}';
            UPDATE personal_cloud_provider_commands SET command='{command}';
            {(command == "reopen" ? "UPDATE tasks SET completion_state='open',completed_at=NULL;" : "")}
            """);
        return run;
    }

    private sealed record ConnectedRun(SqliteTaskStore Store, FakeTodoist Todoist, ConnectedSyncApplicationService Service, PersonalCloudProviderBridge Bridge)
    {
        /// <summary>Completed in Todoist and already stored that way by an earlier refresh.</summary>
        public async Task CompletedLongAgoAsync(int days = 120)
        {
            var shared = Todoist.Items["private-id"].Shared;
            var item = Todoist.Add("private-id", "Provider title");
            item.Shared = shared;
            item.CompletedAt = DateTimeOffset.UtcNow.AddDays(-days);
            await ExecuteAsync("UPDATE provider_source_items SET completion_state='completed'");
        }

        public Task KnownToCloudAsync(string state) => ExecuteAsync($$"""
            INSERT OR REPLACE INTO personal_cloud_workspace_records(instance_id,kind,entity_id,entity_version,canonical_json)
            VALUES('{{Instance}}','tasks','{{TaskId}}',99,'{"id":"{{TaskId}}","completionState":"{{state}}","deletedAt":null}');
            """);

        public async Task SyncAsync()
        {
            var result = await Service.RunAsync();
            Assert.All(result.Providers, provider => Assert.True(provider.Success, provider.Error));
            Assert.Null(result.PersonalCloudError);
        }

        public async Task<PersonalCloudProviderCommand> CommandAsync() => Assert.Single(await Store.GetPersonalCloudProviderCommandsAsync(Instance));

        public async Task<string?> ResultAsync() => (await Store.GetPendingPersonalCloudOutboxAsync(Instance, Device))
            .SingleOrDefault(row => row.Operation.StartsWith("externalCommand.", StringComparison.Ordinal))?.Operation;

        public async Task<long> CountAsync(string from)
        {
            await using var connection = new SqliteConnection($"Data Source={Store.DatabasePath};Pooling=False");
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM " + from;
            return Convert.ToInt64(await command.ExecuteScalarAsync());
        }

        public async Task ExecuteAsync(string sql)
        {
            await using var connection = new SqliteConnection($"Data Source={Store.DatabasePath};Pooling=False");
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }
    }

    private sealed class TodoistResolver(FakeTodoist todoist) : IConnectedSyncProviderResolver
    {
        // The binding is the token's hash in the app: the same for both accounts here, so it cannot hide a mix-up.
        public Task<PersonalCloudConfiguredProvider?> ResolveAsync(string integrationId, CancellationToken cancellationToken = default) =>
            Task.FromResult<PersonalCloudConfiguredProvider?>(integrationId == IntegrationIds.Todoist ? new(todoist.Provider, "synthetic-binding") : null);
    }

    private sealed class BridgeOnlyCloud(PersonalCloudProviderBridge bridge) : IPersonalCloudSetupService, IPersonalCloudProviderBridgeService
    {
        public bool IsConfigured => true;
        public PersonalCloudConnectionProfile? CurrentConnection { get; } = new()
        { ServiceOrigin = new("https://bridge.example.test/"), InstanceId = Instance, DeviceId = Device, ArtifactVersion = "1.0.0", ConnectedAt = DateTimeOffset.UtcNow };
        public Task<PersonalCloudSyncResult> SyncAsync(CancellationToken cancellationToken = default) => Task.FromResult(new PersonalCloudSyncResult(0, 0, 0));
        public Task<PersonalCloudProviderBridgeResult> RunProviderBridgeAsync(IReadOnlyList<PersonalCloudConfiguredProvider> providers, CancellationToken cancellationToken = default) =>
            bridge.RunAsync(providers, cancellationToken);
        public Task RetryProviderCommandAsync(string taskId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task OpenAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<PersonalCloudProvisioningResult> ConnectAsync(CancellationToken cancellationToken = default, IProgress<PersonalCloudSetupProgress>? progress = null) => throw new NotSupportedException();
        public Task<PersonalCloudConnectionProfile> PairExistingAsync(Uri origin, string grant, string deviceName, bool providerBridge, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<CloudflareD1Export> ExportAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<PersonalCloudUpgradeResult> UpgradeAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DisconnectAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RemoveAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
