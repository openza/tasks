using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.Sync;

namespace Openza.Tasks.Core.PersonalCloud;

// AccountBinding is local-only: an exact MSAL account identifier or credential fingerprint.
public sealed record PersonalCloudConfiguredProvider(ISyncProvider Provider, string AccountBinding);
public sealed record PersonalCloudProviderBridgeResult(int Confirmed, int Rejected, int Uncertain, int Pending)
{
    /// <summary>Requests dropped because the connected app no longer has the task.</summary>
    public int Cancelled { get; init; }
    public string Summary => $"Changes for connected apps: {Confirmed} done, {Rejected} not accepted, {Uncertain} unclear, {Pending} waiting." +
        (Cancelled == 0 ? "" : $" {Cancelled} cancelled because the task is no longer in the connected app.");
}

public interface IPersonalCloudProviderBridgeService
{
    Task<PersonalCloudProviderBridgeResult> RunProviderBridgeAsync(IReadOnlyList<PersonalCloudConfiguredProvider> providers,
        CancellationToken cancellationToken = default);
    Task<PersonalCloudProviderBridgeResult> RunProviderBridgeAsync(IReadOnlyList<PersonalCloudConfiguredProvider> providers,
        CancellationToken cancellationToken, Action<string> report) => RunProviderBridgeAsync(providers, cancellationToken);
    Task RetryProviderCommandAsync(string taskId, CancellationToken cancellationToken = default);
    Task DismissProviderCommandAsync(string taskId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
}

public sealed partial class PersonalCloudProviderBridge(SqliteTaskStore store, PersonalCloudProviderDeliveryClient delivery,
    PersonalCloudConnectionProfile connection)
{
    // Reading years of history takes many requests, and a task deleted in the app is never in it.
    private static readonly TimeSpan HistorySearchInterval = TimeSpan.FromDays(1);
    private static readonly ConcurrentDictionary<(string Database, string Account, string Hash), DateTimeOffset> SearchedHistory = new();

    public async Task<PersonalCloudProviderBridgeResult> RunAsync(IReadOnlyList<PersonalCloudConfiguredProvider> providers,
        CancellationToken cancellationToken = default, Action<string>? report = null)
    {
        using var connectionLease = PersonalCloudConnectionLease.AcquireAuthoring(store.DatabasePath);
        // A second process may sync/pull while this one runs, but cannot dispatch this replica's attempts.
        using var runLease = AcquireRunLease(store.DatabasePath);
        Openza.Tasks.Core.Services.PrivateFilePermissions.EnsureFile(store.DatabasePath + ".provider-bridge.lock");
        await store.ReconcileUndeliverableProviderCommandsAsync(connection.InstanceId, connection.DeviceId, cancellationToken).ConfigureAwait(false);
        if (providers.Count > 0 && !await delivery.IsEnabledAsync(cancellationToken).ConfigureAwait(false))
            return new(0, 0, 0, (await store.GetPendingPersonalCloudProviderCommandsAsync(connection.InstanceId, cancellationToken: cancellationToken).ConfigureAwait(false)).Count);
        var confirmed = 0; var rejected = 0; var uncertain = 0; var pending = 0;
        // The user kept or deleted these tasks after the app lost them. That needs no answer from the app.
        var cancelled = await EndRequestsWithoutTaskAsync(null, cancellationToken).ConfigureAwait(false);
        var snapshots = new Dictionary<string, (PersonalCloudConfiguredProvider Configuration, IReadOnlyList<ProviderSourceItem> Tasks, DateTimeOffset ObservedAt)>();
        var providerSnapshots = new Dictionary<string, ProviderSnapshot>(StringComparer.Ordinal);
        var catalogProjects = new Dictionary<string, IReadOnlyList<ProjectItem>>();
        var catalogLabels = new Dictionary<string, IReadOnlyList<string>>();
        foreach (var configuration in providers)
        {
            if (string.IsNullOrWhiteSpace(configuration.AccountBinding) || snapshots.ContainsKey(configuration.Provider.IntegrationId) ||
                providers.Count(p => p.Provider.IntegrationId == configuration.Provider.IntegrationId) != 1) continue;
            try
            {
                var snapshot = await configuration.Provider.FetchSnapshotAsync(cancellationToken).ConfigureAwait(false);
                var observedAt = DateTimeOffset.UtcNow;
                var projects = snapshot.Projects.ToDictionary(project => project.Id, project => project.Name, StringComparer.Ordinal);
                var sources = snapshot.Tasks.Concat(snapshot.CompletedTasks)
                    .Where(task => task.IntegrationId == configuration.Provider.IntegrationId && !string.IsNullOrWhiteSpace(task.ExternalId) &&
                        (task.ProviderConnectionId is null || task.ProviderConnectionId == configuration.Provider.ProviderConnectionId))
                    .Select(task => TaskSyncEngine.ToProviderSourceItem(task, configuration.Provider.ProviderConnectionId, projects)).ToArray();
                snapshots.Add(configuration.Provider.IntegrationId, (configuration, sources, observedAt));
                providerSnapshots[configuration.Provider.IntegrationId] = snapshot;
                catalogProjects[configuration.Provider.IntegrationId] = snapshot.Projects;
                catalogLabels[configuration.Provider.IntegrationId] = snapshot.Labels.Select(l => l.Name).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(32).ToArray();
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { /* No fresh account/source evidence: leave every request unclaimed. */ }
        }
        if (providers.Count > 0)
            await TakeOverSourcesAsync(snapshots, cancellationToken).ConfigureAwait(false);
        if (await store.SupportsPersonalCloudWorkspaceAsync(connection.InstanceId, cancellationToken).ConfigureAwait(false) &&
            await delivery.IsCatalogEnabledAsync(cancellationToken).ConfigureAwait(false))
        {
            var catalogResult = await RunCatalogAsync(snapshots, catalogProjects, catalogLabels, cancellationToken).ConfigureAwait(false);
            confirmed += catalogResult.Confirmed; rejected += catalogResult.Rejected; uncertain += catalogResult.Uncertain; pending += catalogResult.Pending;
        }
        var knownSources = await store.GetPersonalCloudProviderSourcesAsync(connection.InstanceId, cancellationToken).ConfigureAwait(false);
        long afterRequestedSequence = 0;
        while (true)
        {
        var commands = await store.GetPendingPersonalCloudProviderCommandsAsync(connection.InstanceId, afterRequestedSequence, cancellationToken).ConfigureAwait(false);
        if (commands.Count == 0) break;
        report?.Invoke($"{confirmed + rejected + uncertain + pending} provider requests checked");
        afterRequestedSequence = commands[^1].RequestedChangeSeq;
        var lookups = await LookUpAbsentSourcesAsync(commands, snapshots, providerSnapshots, cancellationToken).ConfigureAwait(false);
        await FindOldCompletionsAsync(commands, snapshots, lookups, cancellationToken, report).ConfigureAwait(false);
        foreach (var request in commands)
        {
            if (knownSources.Count(item => item.Source.IntegrationKind == request.Source.IntegrationKind &&
                item.Source.ExternalIdHash == request.Source.ExternalIdHash) != 1) { pending++; continue; }
            if (!snapshots.TryGetValue(request.Source.IntegrationKind, out var snapshot)) { pending++; continue; }
            var matches = FindSources(snapshot.Tasks, request.Source);
            if (matches.Length == 0 && lookups.TryGetValue(request.TaskId, out var lookup))
            {
                if (lookup.State == ProviderTaskState.Gone)
                {
                    if (await store.CancelPendingProviderCommandAsync(connection.InstanceId, connection.DeviceId, request.TaskId,
                        request.RequestedChangeSeq, "missing_source", cancellationToken).ConfigureAwait(false) ||
                        await EndRequestsWithoutTaskAsync(request.TaskId, cancellationToken).ConfigureAwait(false) != 0) cancelled++;
                    else pending++;
                    continue;
                }
                // Completed long ago, so the snapshot no longer lists it. A reopen is sent to the app; it is never dropped here.
                if (lookup.State == ProviderTaskState.Completed)
                    matches = [lookup.Source with { CompletionState = TaskCompletionState.Completed }];
            }
            if (matches.Length != 1 || string.IsNullOrWhiteSpace(matches[0].ProviderTaskId)) { pending++; continue; }
            var source = matches[0];
            // The app already shows the requested result. Confirm it without asking the app again.
            var alreadyCompleted = request.Command == "complete" && source.CompletionState == TaskCompletionState.Completed;
            PersonalCloudProviderAttempt attempt;
            try
            {
                attempt = await store.PreparePersonalCloudProviderAttemptAsync(connection.InstanceId, connection.DeviceId,
                    request, snapshot.Configuration.AccountBinding, cancellationToken).ConfigureAwait(false);
            }
            catch (PersonalCloudK0ContractException exception) when (exception.Code is "source_identity_conflict" or "command_superseded")
            { pending++; continue; }
            if (attempt.State is "starting" or "dispatching" or "uncertain")
            {
                if (attempt.State != "uncertain")
                    await store.TransitionPersonalCloudProviderAttemptAsync(attempt.ClaimId, attempt.State, "uncertain", CancellationToken.None).ConfigureAwait(false);
                uncertain++; continue;
            }
            if (attempt.State == "cancelled")
            {
                await store.CloseSupersededProviderCommandAsync(connection.InstanceId, request, null, cancellationToken).ConfigureAwait(false);
                continue;
            }
            if (attempt.State is "outcome" or "settled") { pending++; continue; }
            PersonalCloudProviderClaim claim;
            try
            {
                claim = await delivery.ClaimAsync(attempt.ClaimId, attempt.TaskId, attempt.RequestedChangeSeq,
                    attempt.Source, cancellationToken).ConfigureAwait(false);
                if (claim.Command != attempt.Command) throw new PersonalCloudK0ContractException("invalid_request", "Claim command changed.");
                if (claim.State == "cancelled")
                {
                    // Only a request that really existed has a claim: it was dismissed, or a newer request will follow.
                    await store.CloseSupersededProviderCommandAsync(connection.InstanceId, request, "cancelled", cancellationToken).ConfigureAwait(false);
                    await store.TransitionPersonalCloudProviderAttemptAsync(attempt.ClaimId, attempt.State, "cancelled", cancellationToken).ConfigureAwait(false);
                    pending++; continue;
                }
                if (claim.State != "reserved")
                {
                    await store.TransitionPersonalCloudProviderAttemptAsync(attempt.ClaimId, attempt.State, "uncertain", cancellationToken).ConfigureAwait(false);
                    uncertain++; continue;
                }
                if (attempt.State == "claiming" && !await store.TransitionPersonalCloudProviderAttemptAsync(attempt.ClaimId,
                    "claiming", "reserved", cancellationToken).ConfigureAwait(false)) { pending++; continue; }
                if (!await store.TransitionPersonalCloudProviderAttemptAsync(attempt.ClaimId, "reserved", "starting", cancellationToken).ConfigureAwait(false))
                { pending++; continue; }
            }
            catch (PersonalCloudK0ContractException exception) when (exception.Code is "delivery_busy" or "command_superseded" or "source_identity_conflict")
            {
                if (exception.Code == "command_superseded")
                {
                    // The cloud has no such request, for example after a task was reopened in the connected app itself,
                    // or it ended elsewhere: dismissed or refused on another computer.
                    await store.CloseSupersededProviderCommandAsync(connection.InstanceId, request, exception.RequestState, CancellationToken.None).ConfigureAwait(false);
                    await store.TransitionPersonalCloudProviderAttemptAsync(attempt.ClaimId, attempt.State, "cancelled", CancellationToken.None).ConfigureAwait(false);
                    continue;
                }
                pending++; continue;
            }
            // From the first start request onward, any unknown outcome blocks automatic replay.
            try
            {
                claim = await delivery.StartAsync(claim, cancellationToken).ConfigureAwait(false);
                if (claim.State == "cancelled")
                {
                    await store.TransitionPersonalCloudProviderAttemptAsync(attempt.ClaimId, "starting", "cancelled", cancellationToken).ConfigureAwait(false);
                    pending++; continue;
                }
                if (claim.State != "started") throw new PersonalCloudK0ContractException("invalid_transition", "Delivery cannot start.");
                if (!await store.TransitionPersonalCloudProviderAttemptAsync(attempt.ClaimId, "starting", "dispatching", cancellationToken).ConfigureAwait(false))
                { uncertain++; continue; }
                string? errorCode = null;
                try
                {
                    if (!alreadyCompleted) await snapshot.Configuration.Provider.CompleteTaskAsync(new PendingCompletion
                    {
                        Id = attempt.ClaimId, TaskId = attempt.TaskId, Provider = source.IntegrationId,
                        ProviderTaskId = source.ProviderTaskId, Completed = attempt.Command == "complete",
                        CompletedAt = attempt.Command == "complete" ? DateTimeOffset.UtcNow : null,
                    }, cancellationToken).ConfigureAwait(false);
                }
                catch (HttpRequestException exception) when (KnownNoEffectCode(exception.StatusCode) is { } code)
                { errorCode = code; }
                await store.CompletePersonalCloudProviderAttemptAsync(connection.InstanceId, attempt, errorCode, CancellationToken.None).ConfigureAwait(false);
                if (errorCode is null) confirmed++; else rejected++;
            }
            catch (PersonalCloudK0ContractException exception) when (exception.Code == "command_superseded")
            {
                await store.TransitionPersonalCloudProviderAttemptAsync(attempt.ClaimId, "starting", "cancelled", CancellationToken.None).ConfigureAwait(false);
                pending++;
            }
            catch (Exception)
            {
                await store.TransitionPersonalCloudProviderAttemptAsync(attempt.ClaimId, "starting", "uncertain", CancellationToken.None).ConfigureAwait(false);
                await store.TransitionPersonalCloudProviderAttemptAsync(attempt.ClaimId, "dispatching", "uncertain", CancellationToken.None).ConfigureAwait(false);
                uncertain++;
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        }
        foreach (var item in await store.GetPersonalCloudProviderSourcesAsync(connection.InstanceId, cancellationToken).ConfigureAwait(false))
        {
            if (!snapshots.TryGetValue(item.Source.IntegrationKind, out var snapshot)) continue;
            var matches = snapshot.Tasks.Where(task => SafeIdentity(task) == item.Source.ExternalIdHash &&
                task.IntegrationId == item.Source.IntegrationKind).ToArray();
            if (matches.Length != 1) continue;
            var fresh = matches[0];
            var safe = new K0SafeSourceDescriptor
            {
                IntegrationKind = fresh.IntegrationId, ExternalIdHash = SafeIdentity(fresh), SourceUrl = fresh.SourceUrl,
                Title = fresh.Title, Description = fresh.Description, ProjectName = fresh.SourceProjectName, Priority = fresh.Priority,
                PlannedOn = fresh.PlannedOn?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), PlannedAt = fresh.PlannedAt is { } planned ? PersonalCloudK0Mapper.FormatTimestamp(planned) : null,
                DeadlineOn = fresh.DeadlineOn?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), DeadlineAt = fresh.DeadlineAt is { } deadline ? PersonalCloudK0Mapper.FormatTimestamp(deadline) : null,
                RecurrenceRule = fresh.RecurrenceRule, RefreshedAt = PersonalCloudK0Mapper.FormatTimestamp(snapshot.ObservedAt),
            };
            await store.EnqueuePersonalCloudSourceSnapshotAsync(connection.InstanceId, connection.DeviceId, item.TaskId, safe, cancellationToken).ConfigureAwait(false);
        }
        return new(confirmed, rejected, uncertain, pending) { Cancelled = cancelled };
    }

    /// <summary>
    /// Ends this computer's started requests without a known result, for tasks that the connected app no longer has. Whatever happened to
    /// the request, there is nothing left in the app to change or to check. The run lease guarantees that no request is still being sent.
    /// </summary>
    private async Task<int> EndRequestsWithoutTaskAsync(string? taskId, CancellationToken cancellationToken)
    {
        var ended = 0;
        foreach (var attempt in await store.GetUnsettledProviderAttemptsAsync(connection.InstanceId, connection.DeviceId, taskId, cancellationToken).ConfigureAwait(false))
        {
            PersonalCloudProviderClaim claim;
            try { claim = await delivery.ClaimAsync(attempt.ClaimId, attempt.TaskId, attempt.RequestedChangeSeq, attempt.Source, cancellationToken).ConfigureAwait(false); }
            // The request stays as it is, and the next run tries again.
            catch (PersonalCloudK0ContractException) { continue; }
            // The cloud takes a result only for a request that started. One that did not start does not hold anything back.
            if (claim.State != "started") continue;
            await store.CompletePersonalCloudProviderAttemptAsync(connection.InstanceId, attempt, "provider_rejected", CancellationToken.None, attempt.State).ConfigureAwait(false);
            ended++;
        }
        return ended;
    }

    // An open entry is newer than completed ones: the user reopened the task, or a repeating task moved on.
    private static ProviderSourceItem[] FindSources(IReadOnlyList<ProviderSourceItem> tasks, K0SafeSourceDescriptor source)
    {
        var matches = tasks.Where(task => task.IntegrationId == source.IntegrationKind && SafeIdentity(task) == source.ExternalIdHash).ToArray();
        var open = matches.Where(task => task.CompletionState == TaskCompletionState.Open).ToArray();
        return open.Length != 0 ? open : matches.Take(1).ToArray();
    }

    // The cloud knows only a hash of the app's task id. This desktop can ask the app only about tasks it has seen itself.
    private async Task<Dictionary<string, (ProviderSourceItem Source, ProviderTaskState State)>> LookUpAbsentSourcesAsync(
        IReadOnlyList<PersonalCloudProviderCommand> commands,
        IReadOnlyDictionary<string, (PersonalCloudConfiguredProvider Configuration, IReadOnlyList<ProviderSourceItem> Tasks, DateTimeOffset ObservedAt)> snapshots,
        IReadOnlyDictionary<string, ProviderSnapshot> providerSnapshots, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, (ProviderSourceItem, ProviderTaskState)>(StringComparer.Ordinal);
        foreach (var (integrationId, snapshot) in snapshots)
        {
            if (snapshot.Configuration.Provider is not ITaskLookupProvider provider) continue;
            var absent = commands.Where(command => command.Source.IntegrationKind == integrationId &&
                FindSources(snapshot.Tasks, command.Source).Length == 0).ToArray();
            if (absent.Length == 0) continue;
            var known = (await store.GetPersonalCloudCatalogSourceItemsAsync(cancellationToken).ConfigureAwait(false))
                .Where(item => item.IntegrationId == integrationId && item.ProviderConnectionId == provider.ProviderConnectionId)
                .GroupBy(SafeIdentity, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            var sources = absent.Where(command => known.ContainsKey(command.Source.ExternalIdHash))
                .Select(command => (command.TaskId, command.Command, Source: known[command.Source.ExternalIdHash])).ToArray();
            // The app already said that these are completed, so there is nothing left to ask. Reopening one is a real
            // change in the app and needs the account that the task came from.
            var stored = sources.Where(item => item.Source.CompletionState == TaskCompletionState.Completed &&
                ProviderTaskLookups.IsConnectedAccount(item.Source, providerSnapshots[integrationId]) is var connected &&
                (connected == true || connected is null && item.Command == "complete")).ToArray();
            foreach (var item in stored) result[item.TaskId] = (item.Source, ProviderTaskState.Completed);
            var unanswered = sources.Except(stored).ToArray();
            var states = await ProviderTaskLookups.LookUpAsync(provider, providerSnapshots[integrationId],
                unanswered.Select(item => item.Source).ToArray(), cancellationToken).ConfigureAwait(false);
            foreach (var item in unanswered)
            {
                var state = states.GetValueOrDefault(item.Source.ExternalId);
                result[item.TaskId] = (item.Source, state == ProviderTaskState.Gone && item.Source.CompletionState == TaskCompletionState.Completed
                    ? ProviderTaskState.Unknown : state);
            }
        }
        return result;
    }

    // A request can be about a task that this computer never saw, completed before the period in the snapshot. Its id is
    // then only in the app's older history. Only completions are matched: finding one confirms the request without
    // changing anything in the app. A reopen is never sent on the strength of old history.
    private async Task FindOldCompletionsAsync(IReadOnlyList<PersonalCloudProviderCommand> commands,
        IReadOnlyDictionary<string, (PersonalCloudConfiguredProvider Configuration, IReadOnlyList<ProviderSourceItem> Tasks, DateTimeOffset ObservedAt)> snapshots,
        Dictionary<string, (ProviderSourceItem Source, ProviderTaskState State)> lookups, CancellationToken cancellationToken, Action<string>? report)
    {
        foreach (var (integrationId, snapshot) in snapshots)
        {
            if (snapshot.Configuration.Provider is not ICompletedHistoryProvider provider) continue;
            var now = DateTimeOffset.UtcNow;
            var wanted = commands.Where(command => command.Command == "complete" && command.Source.IntegrationKind == integrationId &&
                    !lookups.ContainsKey(command.TaskId) && FindSources(snapshot.Tasks, command.Source).Length == 0 &&
                    !(SearchedHistory.TryGetValue((store.DatabasePath, snapshot.Configuration.AccountBinding, command.Source.ExternalIdHash), out var at) && now - at < HistorySearchInterval))
                .GroupBy(command => command.Source.ExternalIdHash, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
            if (wanted.Count == 0) continue;
            report?.Invoke($"Looking through older {IntegrationIds.DisplayName(integrationId)} history");
            try
            {
                await provider.ReadCompletedHistoryAsync(id =>
                {
                    var source = new ProviderSourceItem
                    {
                        Id = id, IntegrationId = integrationId, ProviderConnectionId = provider.ProviderConnectionId,
                        ExternalId = id, ProviderTaskId = id, Title = string.Empty, CompletionState = TaskCompletionState.Completed,
                    };
                    if (wanted.Remove(SafeIdentity(source), out var found))
                        foreach (var command in found) lookups[command.TaskId] = (source, ProviderTaskState.Completed);
                    return wanted.Count > 0;
                }, cancellationToken).ConfigureAwait(false);
                // The whole history was read. What is still missing is not asked about again for a while.
                foreach (var hash in wanted.Keys) SearchedHistory[(store.DatabasePath, snapshot.Configuration.AccountBinding, hash)] = now;
            }
            catch (Exception exception) when (exception is HttpRequestException or System.Text.Json.JsonException ||
                exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                // What was found is kept. The next sync looks for the rest.
            }
        }
    }

    private static string SafeIdentity(ProviderSourceItem task) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes($"{task.IntegrationId}:{task.ExternalId}"))).ToLowerInvariant();

    private static string? KnownNoEffectCode(HttpStatusCode? status) => status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "authentication_required",
        HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity => "provider_rejected",
        HttpStatusCode.TooManyRequests => "retry_exhausted",
        _ => null,
    };

    public async Task RetryAsync(string taskId, CancellationToken cancellationToken = default)
    {
        using var connectionLease = PersonalCloudConnectionLease.AcquireAuthoring(store.DatabasePath);
        var command = await store.GetPersonalCloudProviderCommandAsync(connection.InstanceId, taskId, cancellationToken).ConfigureAwait(false);
        if (command is not { State: "rejected" })
            throw new PersonalCloudK0ContractException("invalid_transition", "Only a rejected provider request can be retried.");
        var retryId = await store.PreparePersonalCloudProviderRetryAsync(connection.InstanceId, taskId,
            command.RequestedChangeSeq, cancellationToken).ConfigureAwait(false);
        await delivery.RetryAsync(retryId, taskId, command.RequestedChangeSeq, command.Source, cancellationToken).ConfigureAwait(false);
        // The new request is downloaded through the normal ordered feed, never fabricated locally.
    }

    /// <summary>Drops a request that is still waiting. The task keeps its state in Openza.</summary>
    public async Task DismissAsync(string taskId, CancellationToken cancellationToken = default)
    {
        using var connectionLease = PersonalCloudConnectionLease.AcquireAuthoring(store.DatabasePath);
        using var runLease = AcquireRunLease(store.DatabasePath);
        var command = await store.GetPersonalCloudProviderCommandAsync(connection.InstanceId, taskId, cancellationToken).ConfigureAwait(false);
        if (command is not { State: "pending_desktop" } || !await store.CancelPendingProviderCommandAsync(connection.InstanceId, connection.DeviceId,
                taskId, command.RequestedChangeSeq, "cancelled_attempt", cancellationToken).ConfigureAwait(false))
            throw new PersonalCloudK0ContractException("invalid_transition", "This request already started or changed, so it cannot be dismissed. Sync and check again.");
    }

    private static FileStream AcquireRunLease(string databasePath)
    {
        var path = databasePath + ".provider-bridge.lock";
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException exception)
        {
            throw new PersonalCloudK0ContractException("sync_busy", "Another Personal Cloud provider bridge is already running.", exception);
        }
    }
}
