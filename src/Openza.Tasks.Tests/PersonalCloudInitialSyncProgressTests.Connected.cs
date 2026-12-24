using Microsoft.Data.Sqlite;
using Openza.Tasks.Application.Runtime;
using Openza.Tasks.Application.Sync;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Tests;

/// <summary>The upload queue inside the phased Sync: the phase limit and the provider bridge come before a long queue.</summary>
public sealed partial class PersonalCloudInitialSyncProgressTests
{
    [Fact]
    public async Task Slow_server_ends_with_changes_remaining_instead_of_a_timeout_and_the_next_sync_continues()
    {
        var clock = new SteppingClock();
        var (store, service, handler, _, _) = await CreateAsync(beginInitialSync: false, clock: clock);
        handler.OnMutation = _ => { clock.Advance(TimeSpan.FromSeconds(1)); return Task.CompletedTask; };
        await QueueAsync(store, 350);
        var connected = Connected(store, service, clock);

        var result = await connected.RunAsync();

        Assert.DoesNotContain(result.Phases, phase => phase.Outcome == ConnectedSyncPhaseOutcome.TimedOut);
        Assert.NotNull(result.ProviderBridge);
        Assert.Null(result.PersonalCloudError);
        Assert.Null(result.PersonalCloud!.BlockedCode);
        Assert.Equal(200, result.PersonalCloud.PushedMutations);
        Assert.Equal(150, result.PersonalCloud.RemainingChanges);
        Assert.Equal(new(150, 0), await store.GetPersonalCloudWaitingChangesAsync(Instance, Device));

        Assert.Equal(0, (await connected.RunAsync()).PersonalCloud!.RemainingChanges);
        Assert.Equal(350, handler.Mutations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Deletion_behind_a_refused_unlink_does_not_stop_a_long_queue_and_is_counted_apart(bool batch)
    {
        const string taskId = "local_linked_00000001";
        var (store, service, handler, _, _) = await CreateAsync(beginInitialSync: false);
        handler.SupportsUnlink = handler.UnlinkIsBusy = true;
        handler.BatchEnabled = batch;
        await store.UpsertTaskAsync(new() { Id = taskId, Title = "Synthetic linked", SpaceId = SpaceIds.Default });
        var source = PersonalCloudK0Codec.Serialize(PersonalCloudK0Mapper.CreateSafeSourceDescriptor(new()
        {
            Id = taskId, Title = "Synthetic source", SourceIntegrationId = IntegrationIds.Todoist, SourceExternalId = taskId,
        })!);
        await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO personal_cloud_entity_versions VALUES(@i,'tasks',@t,3,0);
                INSERT INTO personal_cloud_provider_sources(instance_id,task_id,source_json) VALUES(@i,@t,@s);
                INSERT INTO personal_cloud_provider_observed_reopens(instance_id,task_id,observation_id,observed_at,observation)
                  VALUES(@i,@t,'mutation_unlink_first',strftime('%s','now')*1000,'unlink');
                """;
            command.Parameters.AddWithValue("@i", Instance); command.Parameters.AddWithValue("@t", taskId); command.Parameters.AddWithValue("@s", source);
            await command.ExecuteNonQueryAsync();
        }
        await new Openza.Tasks.Application.Tasks.TaskApplicationService(store, () => service.CurrentConnection)
            .DeleteTaskFromSnapshotAsync((await store.GetTaskAsync(taskId))!);
        await QueueAsync(store, 250);
        var connected = Connected(store, service);
        var held = new PersonalCloudWaitingChanges(0, 2) { HeldForTaskLink = 2 };

        var first = await connected.RunAsync();
        Assert.Null(first.PersonalCloudError);
        Assert.NotNull(first.ProviderBridge);
        Assert.Equal(PersonalCloudSyncResult.TaskLinkWaitingCode, first.PersonalCloud!.BlockedCode);
        Assert.Equal(250, first.PersonalCloud.PushedMutations);
        Assert.Equal(0, first.PersonalCloud.RemainingChanges);
        Assert.Equal(250, handler.Mutations);
        // Once in each pass, and never again and again.
        Assert.InRange(handler.RefusedUnlinks, 1, 4);
        Assert.Equal(held, await store.GetPersonalCloudWaitingChangesAsync(Instance, Device));

        var tries = handler.RefusedUnlinks;
        await store.CreateTaskWithPersonalCloudIntentAsync(new() { Id = "local_later_00000001", Title = "Synthetic", SpaceId = SpaceIds.Default }, Instance, Device);
        Assert.Equal(1, (await connected.RunAsync()).PersonalCloud!.PushedMutations);
        Assert.InRange(handler.RefusedUnlinks - tries, 1, 2);
        Assert.Equal(held, await store.GetPersonalCloudWaitingChangesAsync(Instance, Device));

        handler.UnlinkIsBusy = false;
        Assert.Null((await connected.RunAsync()).PersonalCloud!.BlockedCode);
        Assert.Equal(["source.unlink", "task.delete"], handler.Operations.TakeLast(2));
        Assert.Equal(PersonalCloudWaitingChanges.None, await store.GetPersonalCloudWaitingChangesAsync(Instance, Device));
    }

    [Fact]
    public async Task Pairing_first_sync_is_not_cut_short_by_the_phase_limit()
    {
        var clock = new SteppingClock();
        var (store, service, handler, _, _) = await CreateAsync(clock: clock);
        handler.OnMutation = _ => { clock.Advance(TimeSpan.FromSeconds(1)); return Task.CompletedTask; };
        for (var index = 0; index < 350; index++)
            await store.UpsertTaskAsync(new() { Id = $"local_seed_{index:D8}", Title = "Synthetic", SpaceId = SpaceIds.Default });

        var result = await service.SyncAsync();

        Assert.Equal(350, result.PushedMutations);
        Assert.True(result.InitialSyncProgress!.IsComplete);
    }

    [Fact]
    public async Task Long_first_sync_continues_in_the_follow_up_before_the_provider_bridge_runs()
    {
        var clock = new SteppingClock();
        var (store, service, handler, _, _) = await CreateAsync(clock: clock);
        handler.OnMutation = _ => { clock.Advance(TimeSpan.FromSeconds(1)); return Task.CompletedTask; };
        for (var index = 0; index < 350; index++)
            await store.UpsertTaskAsync(new() { Id = $"local_seed_{index:D8}", Title = "Synthetic", SpaceId = SpaceIds.Default });
        var connected = Connected(store, service, clock);

        var first = await connected.RunAsync();
        Assert.DoesNotContain(first.Phases, phase => phase.Outcome == ConnectedSyncPhaseOutcome.TimedOut);
        Assert.Null(first.ProviderBridge);
        Assert.InRange(first.PersonalCloud!.PushedMutations, 200, 350);
        for (var run = 0; run < 3 && !(await service.GetInitialSyncProgressAsync())!.IsComplete; run++) await connected.RunAsync();
        Assert.True((await service.GetInitialSyncProgressAsync())!.IsComplete);
        Assert.Equal(350, handler.Mutations);
    }

    [Fact]
    public async Task Backlog_over_the_daily_budget_still_runs_the_provider_bridge_before_the_rest_of_the_queue()
    {
        var policy = new PersonalCloudDispatchPolicy(Path.Combine(_directory, "dispatch"), new(120, 10000, 45000), resumeJitter: () => TimeSpan.Zero);
        var (store, service, handler, _, _) = await CreateAsync(beginInitialSync: false, policy);
        await QueueAsync(store, 250);
        var uploadedBeforeBridge = -1;

        var result = await Connected(store, service).RunAsync(phaseChanged: status =>
        {
            if (status is { Phase: ConnectedSyncPhase.ProviderBridge, Outcome: ConnectedSyncPhaseOutcome.Running }) uploadedBeforeBridge = handler.Mutations;
        });

        Assert.NotNull(result.ProviderBridge);
        Assert.Equal(100, uploadedBeforeBridge);
        Assert.Equal("local_budget_exceeded", result.PersonalCloud!.BlockedCode);
        Assert.Equal(120, result.PersonalCloud.PushedMutations);
        Assert.Equal(130, result.PersonalCloud.RemainingChanges);
    }

    [Fact]
    public async Task Network_failure_in_a_later_pass_keeps_what_was_sent_and_the_next_sync_sends_the_rest_once()
    {
        var (store, service, handler, _, _) = await CreateAsync(beginInitialSync: false);
        await QueueAsync(store, 250);
        handler.FailAfterMutations = 150;
        var connected = Connected(store, service);

        var result = await connected.RunAsync();

        Assert.NotNull(result.ProviderBridge);
        Assert.Contains("Synthetic offline", result.PersonalCloudError);
        Assert.Equal(ConnectedSyncPhaseOutcome.Failed, result.Phases.Single(phase => phase.Phase == ConnectedSyncPhase.PersonalCloudFollowUp).Outcome);
        Assert.Equal(new(100, 0), await store.GetPersonalCloudWaitingChangesAsync(Instance, Device));
        handler.FailAfterMutations = null;
        Assert.Null((await connected.RunAsync()).PersonalCloudError);
        Assert.Equal(250, handler.Mutations);
        Assert.Equal(new(0, 0), await store.GetPersonalCloudWaitingChangesAsync(Instance, Device));
    }

    [Fact]
    public async Task Cancellation_in_a_later_pass_stops_at_once_and_keeps_the_remaining_changes()
    {
        var (store, service, handler, _, _) = await CreateAsync(beginInitialSync: false);
        await QueueAsync(store, 250);
        using var cancellation = new CancellationTokenSource();
        handler.OnMutation = number => { if (number == 151) cancellation.Cancel(); return Task.CompletedTask; };
        var connected = Connected(store, service);

        var result = await connected.RunAsync(cancellationToken: cancellation.Token);

        Assert.NotNull(result.PersonalCloudError);
        Assert.Equal(150, handler.Mutations);
        Assert.Equal(new(100, 0), await store.GetPersonalCloudWaitingChangesAsync(Instance, Device));
        await connected.RunAsync();
        Assert.Equal(250, handler.Mutations);
    }

    [Fact]
    public async Task Edit_made_during_the_drain_is_sent_by_the_same_sync()
    {
        var (store, service, handler, _, _) = await CreateAsync(beginInitialSync: false);
        await QueueAsync(store, 250);
        handler.OnMutation = async number =>
        {
            if (number == 180) await store.CreateTaskWithPersonalCloudIntentAsync(
                new() { Id = "local_edited_00000001", Title = "Synthetic", SpaceId = SpaceIds.Default }, Instance, Device);
        };

        var result = await Connected(store, service).RunAsync();

        Assert.Equal(251, result.PersonalCloud!.PushedMutations);
        Assert.Equal(0, result.PersonalCloud.RemainingChanges);
        Assert.Equal(new(0, 0), await store.GetPersonalCloudWaitingChangesAsync(Instance, Device));
    }

    [Fact]
    public async Task Ready_changes_are_all_sent_while_held_changes_stay_and_are_named()
    {
        var (store, service, handler, _, _) = await CreateAsync(beginInitialSync: false);
        handler.WorkspaceEnabled = true;
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, false);
        var target = new SpaceItem { Id = "space_synthetic_target", Name = "Target" };
        var project = new ProjectItem { Id = "project_synthetic_move", Name = "Project" };
        await store.UpsertSpaceWithPersonalCloudIntentAsync(target, Instance, Device);
        await store.UpsertProjectWithPersonalCloudIntentAsync(project, Instance, Device);
        await ExecuteAsync("UPDATE personal_cloud_workspace_capabilities SET hydrated=1");
        await store.MoveProjectAsync(project.Id, target.Id, null, service.CurrentConnection!);
        await QueueAsync(store, 250);
        Assert.Equal(253, (await store.GetPersonalCloudWaitingChangesAsync(Instance, Device)).Total);

        var result = await Connected(store, service).RunAsync();

        Assert.Null(result.PersonalCloudError);
        Assert.Equal(252, handler.Mutations);
        Assert.Equal(PersonalCloudSyncResult.ProjectMoveUpgradeCode, result.PersonalCloud!.BlockedCode);
        Assert.Equal(0, result.PersonalCloud.RemainingChanges);
        Assert.NotNull(result.ProviderBridge);
        // The default Space is queued during the first sync and waits behind the project move.
        Assert.Equal(["project.move:project_synthetic_move", "space.put:space_default"], await HeldAsync());
        Assert.Equal(new(0, 2), await store.GetPersonalCloudWaitingChangesAsync(Instance, Device));
    }

    [Fact]
    public async Task Pass_that_leaves_the_same_change_first_in_the_queue_ends_the_drain()
    {
        var (store, service, handler, _, _) = await CreateAsync(beginInitialSync: false);
        await QueueAsync(store, 5);
        // Simulates a queue that does not move although the cloud accepts every change.
        await ExecuteAsync("""
            CREATE TRIGGER synthetic_stuck AFTER UPDATE OF acknowledged_at ON personal_cloud_outbox WHEN NEW.acknowledged_at IS NOT NULL
            BEGIN UPDATE personal_cloud_outbox SET acknowledged_at=NULL WHERE local_sequence=NEW.local_sequence; END
            """);
        handler.OnMutation = number => number > 50 ? throw new InvalidOperationException("The drain did not stop.") : Task.CompletedTask;

        var result = await service.SyncAsync();

        Assert.Equal(5, result.RemainingChanges);
        Assert.InRange(handler.Mutations, 5, 10);
    }

    private ConnectedSyncApplicationService Connected(SqliteTaskStore store, PersonalCloudSetupService service, TimeProvider? clock = null) =>
        new(store, new NoProviders(), OpenzaRuntimeContext.Create(OpenzaChannel.Dev, _directory), service) { Clock = clock ?? TimeProvider.System };

    private async Task<string[]> HeldAsync()
    {
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(_directory, "tasks.db")}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT operation||':'||entity_id FROM personal_cloud_outbox WHERE acknowledged_at IS NULL ORDER BY local_sequence";
        await using var reader = await command.ExecuteReaderAsync();
        var held = new List<string>();
        while (await reader.ReadAsync()) held.Add(reader.GetString(0));
        return [.. held];
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(_directory, "tasks.db")}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private sealed class NoProviders : IConnectedSyncProviderResolver
    {
        public Task<PersonalCloudConfiguredProvider?> ResolveAsync(string integrationId, CancellationToken cancellationToken = default) =>
            Task.FromResult<PersonalCloudConfiguredProvider?>(null);
    }

    /// <summary>Time moves only when the synthetic server says so, so a slow server needs no real waiting.</summary>
    private sealed class SteppingClock : TimeProvider
    {
        private readonly Lock _gate = new();
        private readonly List<Timer> _timers = [];
        private DateTimeOffset _now = DateTimeOffset.Parse("2026-10-19T12:00:00Z");
        public override DateTimeOffset GetUtcNow() { lock (_gate) return _now; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => GetUtcNow().Ticks;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(this, () => callback(state));
            timer.Change(dueTime, period);
            lock (_gate) _timers.Add(timer);
            return timer;
        }
        public void Advance(TimeSpan time)
        {
            Timer[] due;
            lock (_gate)
            {
                _now += time;
                due = _timers.Where(timer => timer.Due <= _now).ToArray();
                foreach (var timer in due) timer.Due = null;
            }
            foreach (var timer in due) timer.Fire();
        }

        private sealed class Timer(SteppingClock clock, Action fire) : ITimer
        {
            public DateTimeOffset? Due { get; set; }
            public void Fire() => fire();
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Due = dueTime < TimeSpan.Zero ? null : clock.GetUtcNow() + dueTime;
                return true;
            }
            public void Dispose() => Due = null;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
