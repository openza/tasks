using Microsoft.Data.Sqlite;
using Openza.Tasks.Application.Runtime;
using Openza.Tasks.Application.Sync;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Core.Sync;

namespace Openza.Tasks.Tests;

public sealed class ConnectedSyncApplicationServiceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "openza-connected-sync", Guid.NewGuid().ToString("N"));
    private readonly List<string> _trace = [];

    private async Task<ConnectedSyncApplicationService> CreateAsync(Resolver resolver, Cloud? cloud = null, TimeSpan? timeout = null)
    {
        var runtime = OpenzaRuntimeContext.Create(OpenzaChannel.Dev, _directory);
        var store = new SqliteTaskStore(runtime.DatabasePath);
        await store.InitializeAsync();
        return new(store, resolver, runtime, cloud) { PhaseTimeout = timeout ?? TimeSpan.FromMinutes(3) };
    }

    [Fact]
    public async Task Providers_then_cloud_bridge_cloud_keep_order_and_combine_only_successful_passes()
    {
        var cloud = new Cloud(_trace) { FinalTaskConflictCount = 7 };
        var service = await CreateAsync(new(_trace), cloud);
        var progress = new ProgressLog();
        var result = await service.RunAsync(progress);
        Assert.Equal(new[] { "resolve:todoist", "fetch:todoist", "resolve:msToDo", "fetch:msToDo", "cloud:1", "bridge", "cloud:2" }, _trace);
        Assert.All(result.Providers, x => Assert.True(x.Success));
        Assert.Equal(new[] { IntegrationIds.Todoist, IntegrationIds.MicrosoftToDo }, cloud.BridgeProviders.Select(x => x.Provider.IntegrationId));
        Assert.True(result.CloudAttempted);
        Assert.Null(result.PersonalCloudError);
        Assert.Equal((3L, 5L, 20L), ((long)result.PersonalCloud!.PushedMutations, (long)result.PersonalCloud.PulledChanges, result.PersonalCloud.Checkpoint));
        Assert.Equal(new long?[] { 1, 2 }, progress.Values.Select(x => x.Acknowledged));
        Assert.Equal(2, result.PersonalCloud.InitialSyncProgress!.Acknowledged);
        Assert.Equal(7, result.PersonalCloud.TaskConflictCount);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 3)]
    public async Task Failed_follow_up_reports_what_is_still_waiting(bool countUnreadable, long expected)
    {
        var path = OpenzaRuntimeContext.Create(OpenzaChannel.Dev, _directory).DatabasePath;
        var passes = 0;
        var cloud = new Cloud(_trace)
        {
            OnSync = async _ =>
            {
                if (++passes == 1) return new(1, 0, 1) { RemainingChanges = 3 };
                await using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                // The follow-up sends two of the three changes before it fails.
                command.CommandText = countUnreadable ? "DROP TABLE personal_cloud_outbox" : """
                    UPDATE personal_cloud_outbox SET acknowledged_at=1
                    WHERE rowid IN (SELECT rowid FROM personal_cloud_outbox ORDER BY device_sequence LIMIT 2)
                    """;
                await command.ExecuteNonQueryAsync();
                throw new InvalidOperationException("Synthetic follow-up failure");
            },
        };
        var service = await CreateAsync(new(_trace), cloud);
        var store = new SqliteTaskStore(path);
        for (var index = 0; index < 3; index++)
            await store.CreateTaskWithPersonalCloudIntentAsync(
                new() { Id = $"local_follow_up_{index:D8}", Title = "Synthetic", SpaceId = SpaceIds.Default },
                "synthetic-instance", "synthetic-device");

        var result = await service.RunAsync();

        Assert.Equal("Synthetic follow-up failure", result.PersonalCloudError);
        Assert.Equal(1, result.PersonalCloud!.PushedMutations);
        Assert.Equal(expected, result.PersonalCloud.RemainingChanges);
    }

    [Fact]
    public async Task Failed_follow_up_keeps_its_error_when_the_saved_connection_cannot_be_read()
    {
        var passes = 0;
        Cloud cloud = null!;
        cloud = new Cloud(_trace)
        {
            OnSync = _ =>
            {
                if (++passes == 1) return Task.FromResult(new PersonalCloudSyncResult(1, 0, 1) { RemainingChanges = 3 });
                cloud.ConnectionUnreadable = true;
                return Task.FromException<PersonalCloudSyncResult>(new InvalidOperationException("Synthetic follow-up failure"));
            },
        };
        var service = await CreateAsync(new(_trace), cloud);

        var result = await service.RunAsync();

        Assert.Equal("Synthetic follow-up failure", result.PersonalCloudError);
        Assert.Equal(3, result.PersonalCloud!.RemainingChanges);
    }

    [Fact]
    public async Task Phase_changes_stay_on_the_callers_context_when_the_follow_up_fails_without_a_bridge_run()
    {
        using var ui = new TestUiThread();
        await ui.SwitchTo();
        var passes = 0;
        // An unfinished first sync skips the bridge, so its "Skipped" state is published after the follow-up.
        var cloud = new Cloud(_trace)
        {
            OnSync = _ => ++passes == 1
                ? Task.FromResult(new PersonalCloudSyncResult(1, 0, 1)
                {
                    RemainingChanges = 3,
                    InitialSyncProgress = new("synthetic-instance", "synthetic-device", PersonalCloudInitialSyncPhase.Uploading, 1, 4),
                })
                : Task.FromException<PersonalCloudSyncResult>(new InvalidOperationException("Synthetic follow-up failure")),
        };
        var service = await CreateAsync(new(_trace), cloud);
        var contexts = new List<SynchronizationContext?>();

        var result = await service.RunAsync(phaseChanged: _ => contexts.Add(SynchronizationContext.Current));

        Assert.Equal("Synthetic follow-up failure", result.PersonalCloudError);
        Assert.DoesNotContain("bridge", _trace);
        Assert.All(contexts, context => Assert.Same(ui, context));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resolver_or_provider_failure_does_not_skip_the_other_provider_or_bridge_failed_configuration(bool resolverFails)
    {
        var resolver = new Resolver(_trace) { ResolverFailure = resolverFails, FetchFailure = !resolverFails };
        var cloud = new Cloud(_trace);
        var service = await CreateAsync(resolver, cloud);
        var result = await service.RunAsync();
        Assert.False(result.Providers[0].Success);
        Assert.Contains("Synthetic provider failure", result.Providers[0].Error);
        Assert.True(result.Providers[1].Success);
        Assert.Equal(IntegrationIds.MicrosoftToDo, Assert.Single(cloud.BridgeProviders).Provider.IntegrationId);
        Assert.Equal(new[] { "cloud:1", "bridge", "cloud:2" }, _trace.Where(x => x.StartsWith("cloud:") || x == "bridge"));
        Assert.Null(result.PersonalCloudError);
    }

    [Fact]
    public async Task Task_refresh_completes_after_each_provider_or_cloud_pass_before_the_next_phase()
    {
        var service = await CreateAsync(new(_trace), new Cloud(_trace));

        await service.RunAsync(tasksApplied: () =>
        {
            _trace.Add("refresh");
            return Task.CompletedTask;
        });

        Assert.Equal(new[]
        {
            "resolve:todoist", "fetch:todoist", "resolve:msToDo", "fetch:msToDo", "refresh",
            "cloud:1", "refresh", "bridge", "cloud:2", "refresh",
        }, _trace);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Cloud_failures_preserve_partial_results_and_do_not_replace_the_saved_connection(int failureStage)
    {
        var cloud = new Cloud(_trace) { FailureStage = failureStage };
        var connection = cloud.CurrentConnection;
        var service = await CreateAsync(new(_trace), cloud);
        var result = await service.RunAsync();
        Assert.Equal("Synthetic cloud failure", result.PersonalCloudError);
        Assert.Same(connection, cloud.CurrentConnection);
        Assert.True(result.CloudAttempted);
        Assert.All(result.Providers, x => Assert.True(x.Success));
        Assert.Equal(failureStage switch { 1 => null, 2 => 20L, _ => 10L }, result.PersonalCloud?.Checkpoint);
        Assert.Equal(failureStage == 3, result.ProviderBridge is not null);
        Assert.Equal(failureStage == 1 ? 1 : 2, cloud.SyncCalls);
        var failedPhase = Assert.Single(result.Phases, phase => phase.Outcome == ConnectedSyncPhaseOutcome.Failed);
        Assert.Equal((ConnectedSyncPhase)failureStage, failedPhase.Phase);
        Assert.Equal("Synthetic cloud failure", failedPhase.Error);
    }

    [Fact]
    public async Task Hanging_cloud_phase_times_out_only_after_cancellation_cleanup_and_skips_dependent_phases()
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cloud = new Cloud(_trace) { OnSync = async token =>
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { cancelled.SetResult(); await cleanup.Task; }
            throw new InvalidOperationException("Unreachable");
        } };
        var service = await CreateAsync(new(_trace) { Missing = true }, cloud, TimeSpan.FromMilliseconds(300));
        var run = service.RunAsync();
        try
        {
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(run.IsCompleted);
        }
        finally { cleanup.TrySetResult(); }
        var result = await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Collection(result.Phases,
            provider => Assert.Equal(ConnectedSyncPhaseOutcome.Skipped, provider.Outcome),
            timedOut =>
            {
                Assert.Equal(ConnectedSyncPhase.PersonalCloud, timedOut.Phase);
                Assert.Equal(ConnectedSyncPhaseOutcome.TimedOut, timedOut.Outcome);
            },
            bridge => Assert.Equal(ConnectedSyncPhaseOutcome.Skipped, bridge.Outcome),
            followUp => Assert.Equal(ConnectedSyncPhaseOutcome.Skipped, followUp.Outcome));
        Assert.DoesNotContain("bridge", _trace);
    }

    [Fact]
    public async Task Cloud_pass_that_keeps_making_progress_is_not_timed_out()
    {
        var cloud = new Cloud(_trace) { OnReportingSync = async (report, token) =>
        {
            // Four times the limit in all, never silent for that long.
            for (var sent = 1; sent <= 16; sent++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), token);
                report($"{sent} uploaded, 0 downloaded");
            }
            return new(16, 0, 1);
        } };
        var service = await CreateAsync(new(_trace) { Missing = true }, cloud, TimeSpan.FromSeconds(1));

        var result = await service.RunAsync();

        Assert.Equal(ConnectedSyncPhaseOutcome.Succeeded, result.Phases.Single(phase => phase.Phase == ConnectedSyncPhase.PersonalCloud).Outcome);
        Assert.Null(result.PersonalCloudError);
    }

    [Fact]
    public async Task Provider_timeout_skips_bridge_catalog_publication_from_an_incomplete_provider_pass()
    {
        var cloud = new Cloud(_trace);
        var service = await CreateAsync(new(_trace) { HangTodoist = true }, cloud, TimeSpan.FromMilliseconds(300));

        var result = await service.RunAsync();

        Assert.Equal(new[] { "resolve:todoist", "cloud:1" }, _trace);
        Assert.Equal(ConnectedSyncPhaseOutcome.TimedOut, result.Phases.Single(phase => phase.Phase == ConnectedSyncPhase.Providers).Outcome);
        Assert.Equal(ConnectedSyncPhaseOutcome.Skipped, result.Phases.Single(phase => phase.Phase == ConnectedSyncPhase.ProviderBridge).Outcome);
        Assert.Null(result.ProviderBridge);
    }

    [Fact]
    public async Task Provider_timeout_still_uploads_the_rest_of_the_queue_without_the_bridge()
    {
        var cloud = new Cloud(_trace) { RemainingAfterFirstPass = 5 };
        var service = await CreateAsync(new(_trace) { HangTodoist = true }, cloud, TimeSpan.FromMilliseconds(300));

        var result = await service.RunAsync();

        Assert.Equal(new[] { "resolve:todoist", "cloud:1", "cloud:2" }, _trace);
        Assert.Null(result.ProviderBridge);
        Assert.Equal(0, result.PersonalCloud!.RemainingChanges);
    }

    [Fact]
    public async Task Cancellation_while_applying_provider_snapshot_rolls_back_the_snapshot()
    {
        var store = new SqliteTaskStore(Path.Combine(_directory, "tasks.db"));
        await store.InitializeAsync();
        using var cancellation = new CancellationTokenSource();
        var snapshot = new ProviderSnapshot(
            Enumerable.Range(1, 51).Select(index => new TaskItem
            {
                Id = $"synthetic-{index}", ExternalId = index.ToString(), IntegrationId = IntegrationIds.Todoist,
                Title = $"Synthetic task {index}",
            }).ToArray(), [], []);
        var provider = new Provider(IntegrationIds.Todoist, _trace, false) { Snapshot = snapshot };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new TaskSyncEngine(store).SyncAsync(provider, cancellation.Token,
            (done, _) => { if (done == 50) cancellation.Cancel(); }));
        Assert.Empty(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist));
        Assert.True((await new TaskSyncEngine(store).SyncAsync(provider)).Success);
        Assert.Equal(51, (await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist)).Count);
    }

    [Fact]
    public async Task Blocked_cloud_pass_does_not_dispatch_bridge_or_post_pass()
    {
        var cloud = new Cloud(_trace) { Blocked = true };
        var service = await CreateAsync(new(_trace), cloud);
        var result = await service.RunAsync();
        Assert.Equal("synthetic_block", result.PersonalCloud!.BlockedCode);
        Assert.Null(result.PersonalCloudError);
        Assert.Null(result.ProviderBridge);
        Assert.DoesNotContain("bridge", _trace);
        Assert.Equal(1, cloud.SyncCalls);
    }

    [Fact]
    public async Task Deferred_historical_import_does_not_block_provider_bridge_or_report_sync_success()
    {
        var cloud = new Cloud(_trace) { DeferredHistory = true };
        var service = await CreateAsync(new(_trace), cloud);

        var result = await service.RunAsync();

        Assert.Equal("upgrade_required", result.PersonalCloud!.BlockedCode);
        Assert.True(result.PersonalCloud.CanContinueOtherWork);
        Assert.NotNull(result.ProviderBridge);
        Assert.Equal(2, cloud.SyncCalls);
        Assert.Contains("bridge", _trace);
    }

    [Theory]
    [InlineData("unauthorized")]
    [InlineData("health_mismatch")]
    [InlineData("daily_quota_exceeded")]
    [InlineData("local_budget_exceeded")]
    [InlineData("cloud_retry_backoff")]
    public async Task Cloud_contract_error_code_survives_the_extracted_result_without_dispatching_bridge(string code)
    {
        var cloud = new Cloud(_trace) { ContractErrorCode = code };
        var service = await CreateAsync(new(_trace), cloud);
        var result = await service.RunAsync();
        Assert.Equal(code, result.PersonalCloudErrorCode);
        Assert.Equal("Synthetic contract rejection", result.PersonalCloudError);
        Assert.Null(result.PersonalCloud);
        Assert.Null(result.ProviderBridge);
        Assert.DoesNotContain("bridge", _trace);
        Assert.All(result.Providers, value => Assert.True(value.Success));
    }

    [Fact]
    public async Task Missing_providers_and_unpaired_cloud_remain_a_quiet_empty_result()
    {
        var cloud = new Cloud(_trace) { Paired = false };
        var service = await CreateAsync(new(_trace) { Missing = true }, cloud);
        var result = await service.RunAsync();
        Assert.Empty(result.Providers);
        Assert.False(result.CloudAttempted);
        Assert.Null(result.PersonalCloud);
        Assert.Equal(new[] { "resolve:todoist", "resolve:msToDo" }, _trace);
    }

    [Fact]
    public async Task Provider_lease_contention_is_isolated_before_credentials_and_other_providers_still_run()
    {
        var runtime = OpenzaRuntimeContext.Create(OpenzaChannel.Dev, _directory);
        var cloud = new Cloud(_trace);
        var service = await CreateAsync(new(_trace), cloud);
        using (ChannelRuntimeLease.AcquireProviderSync(runtime, IntegrationIds.Todoist))
        {
            var result = await service.RunAsync();
            Assert.False(result.Providers[0].Success);
            Assert.Contains("already running", result.Providers[0].Error);
            Assert.DoesNotContain("resolve:todoist", _trace);
            Assert.True(result.Providers[1].Success);
            Assert.Equal(IntegrationIds.MicrosoftToDo, Assert.Single(cloud.BridgeProviders).Provider.IntegrationId);
        }
    }

    [Fact]
    public async Task Database_replacement_blocks_the_run_before_resolving_credentials_and_releases_for_retry()
    {
        var runtime = OpenzaRuntimeContext.Create(OpenzaChannel.Dev, _directory);
        var service = await CreateAsync(new(_trace));
        using (ChannelRuntimeLease.AcquireDatabaseReplacement(runtime))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.RunAsync());
            Assert.Empty(_trace);
        }
        var result = await service.RunAsync();
        Assert.All(result.Providers, x => Assert.True(x.Success));
        Assert.Equal(2, result.Providers.Count);
    }

    [Fact]
    public async Task Cancellation_keeps_the_existing_per_provider_fault_isolation_and_cloud_error_result()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var cloud = new Cloud(_trace) { Cancel = true };
        var resolver = new Resolver(_trace) { Cancel = true };
        var service = await CreateAsync(resolver, cloud);
        var result = await service.RunAsync(cancellationToken: cancellation.Token);
        Assert.Equal(2, result.Providers.Count);
        Assert.All(result.Providers, x => Assert.False(x.Success));
        Assert.Equal(cancellation.Token, resolver.LastToken);
        Assert.Equal(cancellation.Token, cloud.LastToken);
        Assert.Equal("Synthetic cancellation", result.PersonalCloudError);
        Assert.Equal(new[] { "resolve:todoist", "resolve:msToDo", "cloud:1" }, _trace);
    }

    private sealed class ProgressLog : IProgress<PersonalCloudInitialSyncProgress>
    {
        public List<PersonalCloudInitialSyncProgress> Values { get; } = [];
        public void Report(PersonalCloudInitialSyncProgress value) => Values.Add(value);
    }

    private sealed class Resolver(List<string> trace) : IConnectedSyncProviderResolver
    {
        public bool ResolverFailure { get; init; }
        public bool FetchFailure { get; init; }
        public bool HangTodoist { get; init; }
        public bool Missing { get; init; }
        public bool Cancel { get; init; }
        public CancellationToken LastToken { get; private set; }
        public async Task<PersonalCloudConfiguredProvider?> ResolveAsync(string integrationId, CancellationToken cancellationToken = default)
        {
            trace.Add("resolve:" + integrationId);
            LastToken = cancellationToken;
            if (Cancel) throw new OperationCanceledException("Synthetic cancellation", cancellationToken);
            if (ResolverFailure && integrationId == IntegrationIds.Todoist) throw new InvalidOperationException("Synthetic provider failure");
            if (HangTodoist && integrationId == IntegrationIds.Todoist)
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return Missing ? null : new(new Provider(integrationId, trace, FetchFailure), "synthetic-binding");
        }
    }

    private sealed class Provider(string integrationId, List<string> trace, bool fail) : ISyncProvider
    {
        public string IntegrationId => integrationId;
        public ProviderSnapshot Snapshot { get; init; } = new([], [], []);
        public Task<ProviderSnapshot> FetchSnapshotAsync(CancellationToken cancellationToken = default)
        {
            trace.Add("fetch:" + integrationId);
            if (fail && integrationId == IntegrationIds.Todoist) throw new InvalidOperationException("Synthetic provider failure");
            return Task.FromResult(Snapshot);
        }
        public Task CompleteTaskAsync(PendingCompletion completion, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class Cloud(List<string> trace) : IPersonalCloudSetupService, IPersonalCloudProviderBridgeService
    {
        public bool IsConfigured => true;
        public bool Paired { get; init; } = true;
        public bool Blocked { get; init; }
        public bool DeferredHistory { get; init; }
        public bool Cancel { get; init; }
        public int FailureStage { get; init; }
        public Func<CancellationToken, Task<PersonalCloudSyncResult>>? OnSync { get; init; }
        public Func<Action<string>, CancellationToken, Task<PersonalCloudSyncResult>>? OnReportingSync { get; init; }
        public Task<PersonalCloudSyncResult> SyncAsync(PersonalCloudDrainLimit limit, CancellationToken cancellationToken, Action<string>? report = null) =>
            OnReportingSync is not null && report is not null ? OnReportingSync(report, cancellationToken) : SyncAsync(cancellationToken);
        public string? ContractErrorCode { get; init; }
        public int FinalTaskConflictCount { get; init; }
        public long RemainingAfterFirstPass { get; init; }
        public int SyncCalls { get; private set; }
        public CancellationToken LastToken { get; private set; }
        private readonly PersonalCloudConnectionProfile _connection = new()
        { ServiceOrigin = new("https://synthetic.invalid/"), InstanceId = "synthetic-instance", DeviceId = "synthetic-device", ArtifactVersion = "1.0.0", ConnectedAt = DateTimeOffset.Parse("2026-10-18T00:00:00Z") };
        public bool ConnectionUnreadable { get; set; }
        public PersonalCloudConnectionProfile? CurrentConnection => ConnectionUnreadable
            ? throw new PersonalCloudK0ContractException("connection_invalid", "Synthetic unreadable connection")
            : Paired ? _connection : null;
        public IReadOnlyList<PersonalCloudConfiguredProvider> BridgeProviders { get; private set; } = [];
        public Task<PersonalCloudSyncResult> SyncAsync(CancellationToken cancellationToken = default)
        {
            trace.Add("cloud:" + ++SyncCalls);
            LastToken = cancellationToken;
            if (OnSync is not null) return OnSync(cancellationToken);
            if (Cancel) throw new OperationCanceledException("Synthetic cancellation", cancellationToken);
            if (ContractErrorCode is { } code) throw new PersonalCloudK0ContractException(code, "Synthetic contract rejection");
            if (FailureStage == 1 || (FailureStage == 3 && SyncCalls == 2)) throw new InvalidOperationException("Synthetic cloud failure");
            return Task.FromResult(new PersonalCloudSyncResult(SyncCalls, SyncCalls + 1, SyncCalls * 10)
            { BlockedCode = DeferredHistory ? "upgrade_required" : Blocked ? "synthetic_block" : null,
              TaskConflictCount = SyncCalls == 2 ? FinalTaskConflictCount : 0,
              CanContinueOtherWork = DeferredHistory,
              RemainingChanges = SyncCalls == 1 ? RemainingAfterFirstPass : 0,
              InitialSyncProgress = new("synthetic-instance", "synthetic-device", PersonalCloudInitialSyncPhase.Uploading, SyncCalls, 2) });
        }
        public Task<PersonalCloudProviderBridgeResult> RunProviderBridgeAsync(IReadOnlyList<PersonalCloudConfiguredProvider> providers, CancellationToken cancellationToken = default)
        {
            trace.Add("bridge");
            BridgeProviders = providers;
            if (FailureStage == 2) throw new InvalidOperationException("Synthetic cloud failure");
            return Task.FromResult(new PersonalCloudProviderBridgeResult(0, 0, 0, 0));
        }
        public Task RetryProviderCommandAsync(string taskId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task OpenAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<PersonalCloudProvisioningResult> ConnectAsync(CancellationToken cancellationToken = default, IProgress<PersonalCloudSetupProgress>? progress = null) => throw new NotSupportedException();
        public Task<PersonalCloudConnectionProfile> PairExistingAsync(Uri origin, string grant, string deviceName, bool providerBridge, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<CloudflareD1Export> ExportAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<PersonalCloudUpgradeResult> UpgradeAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DisconnectAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RemoveAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    public void Dispose() => TestDirectory.Delete(_directory);
}
