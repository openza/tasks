using Openza.Tasks.Application.Runtime;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Core.Sync;

namespace Openza.Tasks.Application.Sync;

public interface IConnectedSyncProviderResolver
{
    Task<PersonalCloudConfiguredProvider?> ResolveAsync(string integrationId, CancellationToken cancellationToken = default);
}

public enum ConnectedSyncPhase { Providers, PersonalCloud, ProviderBridge, PersonalCloudFollowUp }
public enum ConnectedSyncPhaseOutcome { Running, Succeeded, Failed, TimedOut, Skipped }

public sealed record ConnectedSyncPhaseStatus(ConnectedSyncPhase Phase, ConnectedSyncPhaseOutcome Outcome)
{
    public string? Detail { get; init; }
    public string? Error { get; init; }
}

public sealed record ConnectedSyncResult(
    IReadOnlyList<SyncSummary> Providers,
    bool CloudAttempted,
    PersonalCloudSyncResult? PersonalCloud,
    PersonalCloudProviderBridgeResult? ProviderBridge,
    string? PersonalCloudError)
{
    public string? PersonalCloudErrorCode { get; init; }
    public IReadOnlyList<ConnectedSyncPhaseStatus> Phases { get; init; } = [];
}

/// <summary>Runs connected providers followed by cloud/bridge reconciliation, without presentation state.</summary>
public sealed class ConnectedSyncApplicationService(
    ITaskStore store,
    IConnectedSyncProviderResolver providers,
    OpenzaRuntimeContext runtime,
    IPersonalCloudSyncService? personalCloud = null)
{
    private readonly TaskSyncEngine _syncEngine = new(store);
    private readonly IPersonalCloudSetupService? desktopSetupService = personalCloud as IPersonalCloudSetupService;

    public TimeSpan PhaseTimeout { get; init; } = TimeSpan.FromMinutes(3);
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    public async Task<ConnectedSyncResult> RunAsync(
        IProgress<PersonalCloudInitialSyncProgress>? progress = null,
        CancellationToken cancellationToken = default,
        Func<Task>? tasksApplied = null,
        Action<ConnectedSyncPhaseStatus>? phaseChanged = null)
    {
        var cloudService = desktopSetupService ?? personalCloud;
        if (store is SqliteTaskStore sqlite)
            sqlite.PersonalCloudConnection = () => cloudService?.CurrentConnection;
        var bridgeProviders = new List<PersonalCloudConfiguredProvider>();
        var phases = new List<ConnectedSyncPhaseStatus>();
        var summaries = new List<SyncSummary>();
        var providerResult = await RunPhaseAsync(ConnectedSyncPhase.Providers, async (token, report) =>
        {
            using var databaseLease = ChannelRuntimeLease.AcquireDatabaseRead(runtime);
            async Task SyncProvider(string integrationId)
            {
                try
                {
                    using var lease = ChannelRuntimeLease.AcquireProviderSync(runtime, integrationId);
                    var configuration = await providers.ResolveAsync(integrationId, token).ConfigureAwait(false);
                    if (configuration is not null)
                    {
                        var summary = await _syncEngine.SyncAsync(configuration.Provider, token,
                            (done, total) => report($"{IntegrationIds.DisplayName(integrationId)}: {done} of {total} items processed")).ConfigureAwait(false);
                        summaries.Add(summary);
                        if (summary.Success) bridgeProviders.Add(configuration);
                    }
                }
                catch (Exception exception) when (!token.IsCancellationRequested || cancellationToken.IsCancellationRequested)
                {
                    summaries.Add(new SyncSummary(integrationId, false, 0, 0, 0, 0, 0, 0, exception.Message)
                    {
                        ErrorCode = SyncSummary.ErrorCodeFor(exception) ?? (exception as PersonalCloudK0ContractException)?.Code,
                    });
                }
            }
            await SyncProvider(IntegrationIds.Todoist);
            await SyncProvider(IntegrationIds.MicrosoftToDo);
            return summaries;
        }, results => results.Count == 0
            ? new(ConnectedSyncPhase.Providers, ConnectedSyncPhaseOutcome.Skipped)
            : new(ConnectedSyncPhase.Providers, results.All(value => value.ErrorCode == "sync_busy") ? ConnectedSyncPhaseOutcome.Skipped
                : results.Any(value => !value.Success && value.ErrorCode != "sync_busy") ? ConnectedSyncPhaseOutcome.Failed : ConnectedSyncPhaseOutcome.Succeeded)
            {
                Detail = string.Join("; ", results.Where(value => value.Success).Select(value =>
                    $"{IntegrationIds.DisplayName(value.Provider)}: {value.TasksAdded} new, {value.TasksUpdated} checked, {value.CompletionsSynced} completions")),
                Error = results.Any(value => !value.Success && value.ErrorCode != "sync_busy") ? string.Join("; ", results.Where(value => !value.Success && value.ErrorCode != "sync_busy")
                    .Select(value => $"{IntegrationIds.DisplayName(value.Provider)}: {value.Error}")) : null,
            });
        if (providerResult.Error is InvalidOperationException && summaries.Count == 0) throw providerResult.Error;
        var providerTimedOut = phases[^1].Outcome == ConnectedSyncPhaseOutcome.TimedOut;
        if ((summaries.Count > 0 || providerResult.Error is not null) && tasksApplied is not null) await tasksApplied();

        PersonalCloudSyncResult? cloudResult = null;
        PersonalCloudProviderBridgeResult? bridgeResult = null;
        string? cloudError = null;
        string? cloudErrorCode = null;
        var cloudAttempted = cloudService?.CurrentConnection is not null;
        if (cloudAttempted)
        {
            // One pass first: a long queue must neither delay nor use up the daily budget of the provider bridge.
            (cloudResult, var error) = await SyncCloudAsync(ConnectedSyncPhase.PersonalCloud, firstPassOnly: true);
            var canContinue = cloudResult is not null && (cloudResult.BlockedCode is null || cloudResult.CanContinueOtherWork);
            var initialSyncContinues = cloudResult is { RemainingChanges: > 0, InitialSyncProgress.IsComplete: false };
            var bridgeAttempted = false;
            if (!providerTimedOut && canContinue && !initialSyncContinues && cloudService is IPersonalCloudProviderBridgeService bridge)
            {
                bridgeAttempted = true;
                (bridgeResult, error) = await RunPhaseAsync(ConnectedSyncPhase.ProviderBridge,
                    (token, report) => bridge.RunProviderBridgeAsync(bridgeProviders, token, report),
                    value => new(ConnectedSyncPhase.ProviderBridge, ConnectedSyncPhaseOutcome.Succeeded) { Detail = value.Summary });
            }
            if (canContinue && (bridgeAttempted || cloudResult!.RemainingChanges > 0) && !cancellationToken.IsCancellationRequested)
            {
                var (resultPass, followUpError) = await SyncCloudAsync(ConnectedSyncPhase.PersonalCloudFollowUp, firstPassOnly: false);
                error = followUpError ?? error;
                if (resultPass is not null)
                    cloudResult = new PersonalCloudSyncResult(cloudResult!.PushedMutations + resultPass.PushedMutations,
                        cloudResult.PulledChanges + resultPass.PulledChanges, resultPass.Checkpoint)
                    { BlockedCode = resultPass.BlockedCode, InitialSyncProgress = resultPass.InitialSyncProgress,
                        CanContinueOtherWork = resultPass.CanContinueOtherWork, TaskConflictCount = resultPass.TaskConflictCount,
                        RemainingChanges = resultPass.RemainingChanges };
                else if (store is SqliteTaskStore local)
                {
                    // The failed pass may have sent some changes before it stopped.
                    try
                    {
                        // Reading the saved connection can fail too.
                        if (cloudService!.CurrentConnection is { } connection)
                        {
                            var waiting = await Task.Run(() => local.GetPersonalCloudWaitingChangesAsync(
                                connection.InstanceId, connection.DeviceId, CancellationToken.None));
                            cloudResult = cloudResult! with { RemainingChanges = waiting.Ready };
                        }
                    }
                    catch (Exception exception)
                    {
                        // The earlier count stands, and the sync error is what the user needs to see.
                        System.Diagnostics.Trace.TraceWarning("Could not count waiting Personal Cloud changes: {0}", exception.GetType().Name);
                    }
                }
            }
            cloudError = error?.Message;
            cloudErrorCode = (error as PersonalCloudK0ContractException)?.Code;
        }
        foreach (var phase in Enum.GetValues<ConnectedSyncPhase>())
            if (phases.All(status => status.Phase != phase)) Publish(new(phase, ConnectedSyncPhaseOutcome.Skipped));
        return new(summaries, cloudAttempted, cloudResult, bridgeResult, cloudError)
        { PersonalCloudErrorCode = cloudErrorCode, Phases = phases };

        async Task<(PersonalCloudSyncResult? Result, Exception? Error)> SyncCloudAsync(ConnectedSyncPhase phase, bool firstPassOnly)
        {
            var (result, error) = await RunPhaseAsync(phase, (token, report) => cloudService!.SyncAsync(
                    new PersonalCloudDrainLimit(firstPassOnly, PhaseTimeout * 2 / 3), token, report),
                value => new(phase, value.BlockedCode switch
                {
                    null => ConnectedSyncPhaseOutcome.Succeeded,
                    "sync_busy" => ConnectedSyncPhaseOutcome.Skipped,
                    _ => ConnectedSyncPhaseOutcome.Failed,
                })
                {
                    Detail = $"{value.PushedMutations} uploaded, {value.PulledChanges} downloaded",
                    Error = value.BlockedCode switch
                    {
                        null => null,
                        PersonalCloudSyncResult.LabelSpacesUpgradeCode => PersonalCloudSyncResult.LabelSpacesUpgradeMessage,
                        PersonalCloudSyncResult.ProjectMoveUpgradeCode => PersonalCloudSyncResult.ProjectMoveUpgradeMessage,
                        PersonalCloudSyncResult.ProjectMoveConflictCode => PersonalCloudSyncResult.ProjectMoveConflictMessage,
                        PersonalCloudSyncResult.TaskLinkWaitingCode => PersonalCloudSyncResult.TaskLinkWaitingMessage,
                        _ => "Personal Cloud could not finish all sync work.",
                    },
                });
            if (tasksApplied is not null) await tasksApplied();
            if (result?.InitialSyncProgress is { } value) progress?.Report(value);
            return (result, error);
        }

        void Publish(ConnectedSyncPhaseStatus status)
        {
            phases.Add(status);
            phaseChanged?.Invoke(status);
        }

        async Task<(T? Value, Exception? Error)> RunPhaseAsync<T>(ConnectedSyncPhase phase,
            Func<CancellationToken, Action<string>, Task<T>> work, Func<T, ConnectedSyncPhaseStatus> describe) where T : class
        {
            var running = new ConnectedSyncPhaseStatus(phase, ConnectedSyncPhaseOutcome.Running);
            phaseChanged?.Invoke(running);
            var active = 1;
            var updates = new Progress<string>(detail =>
            {
                if (Volatile.Read(ref active) != 0) phaseChanged?.Invoke(running with { Detail = detail });
            });
            // The limit is on silence, not on the whole phase: a large backlog on a slow connection is not stuck.
            using var deadline = new CancellationTokenSource(PhaseTimeout, Clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            // Join cancellation cleanup before publishing the terminal state or releasing sync leases.
            var token = cancellationToken.IsCancellationRequested ? cancellationToken : linked.Token;
            try
            {
                void Report(string detail)
                {
                    // Renew here, not in the posted callback, which may run late.
                    if (Volatile.Read(ref active) != 0 && !deadline.IsCancellationRequested) deadline.CancelAfter(PhaseTimeout);
                    ((IProgress<string>)updates).Report(detail);
                }
                var value = await Task.Run(async () => await work(token, Report).ConfigureAwait(false));
                Interlocked.Exchange(ref active, 0);
                if (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested) throw new OperationCanceledException(token);
                Publish(describe(value));
                return (value, null);
            }
            catch (Exception) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                Interlocked.Exchange(ref active, 0);
                Publish(new(phase, ConnectedSyncPhaseOutcome.TimedOut));
                return (null, new TimeoutException("Sync phase timed out."));
            }
            catch (Exception exception)
            {
                Interlocked.Exchange(ref active, 0);
                Publish(exception is PersonalCloudK0ContractException { Code: "sync_busy" }
                    ? new(phase, ConnectedSyncPhaseOutcome.Skipped)
                    : new(phase, ConnectedSyncPhaseOutcome.Failed) { Error = exception.Message });
                return (null, exception);
            }
        }
    }
}
