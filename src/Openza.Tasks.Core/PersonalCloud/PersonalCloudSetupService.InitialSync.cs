using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Openza.Tasks.Core.Data;

namespace Openza.Tasks.Core.PersonalCloud;

public sealed partial class PersonalCloudSetupService
{
    private readonly SemaphoreSlim _syncProgressGate = new(1, 1);
    private readonly SemaphoreSlim _reportGate = new(1, 1);
    private DateTimeOffset _lastReportAt;
    private PersonalCloudInitialSyncPhase? _lastReportedPhase;
    public event Action<PersonalCloudInitialSyncProgress>? InitialSyncProgressChanged;

    public async Task<PersonalCloudInitialSyncProgress?> GetInitialSyncProgressAsync(CancellationToken cancellationToken = default)
    {
        if (taskStore is null || CurrentConnection is not { } current) return null;
        var progress = await taskStore.GetPersonalCloudInitialSyncProgressAsync(current.InstanceId, current.DeviceId, cancellationToken).ConfigureAwait(false);
        if (progress is { Phase: PersonalCloudInitialSyncPhase.Blocked, ErrorCode: "daily_quota_exceeded" or "local_budget_exceeded" or "local_operation_budget_exceeded" or "cloud_retry_backoff" } &&
            await GetDispatchStatusReadOnlyAsync(cancellationToken).ConfigureAwait(false) is not { IsPaused: true })
            return progress with { Phase = PersonalCloudInitialSyncPhase.Interrupted, ErrorCode = "interrupted" };
        // An active phase on disk after a restart describes unfinished work, not a running upload.
        return progress is { Phase: PersonalCloudInitialSyncPhase.Preparing or PersonalCloudInitialSyncPhase.Uploading or PersonalCloudInitialSyncPhase.Downloading }
            && !PersonalCloudSyncLease.IsHeld(taskStore.DatabasePath)
            ? progress with { Phase = PersonalCloudInitialSyncPhase.Interrupted, ErrorCode = "interrupted" } : progress;
    }

    public Task<PersonalCloudSyncResult> SyncAsync(CancellationToken cancellationToken = default) => SyncCoreAsync(cancellationToken, null);

    public Task<PersonalCloudSyncResult> SyncAsync(CancellationToken cancellationToken, Action<string> report) => SyncCoreAsync(cancellationToken, report);

    public Task<PersonalCloudSyncResult> SyncAsync(PersonalCloudDrainLimit limit, CancellationToken cancellationToken, Action<string>? report = null) =>
        SyncCoreAsync(cancellationToken, report, limit);

    private async Task<PersonalCloudSyncResult> SyncCoreAsync(CancellationToken cancellationToken, Action<string>? report,
        PersonalCloudDrainLimit? limit = null)
    {
        using var syncLease = taskStore is null ? null : PersonalCloudSyncLease.Acquire(taskStore.DatabasePath);
        await _syncProgressGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        using var heartbeatCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task? heartbeat = null;
        PersonalCloudSyncClient? client = null;
        try
        {
            using var connectionLease = taskStore is null ? null : PersonalCloudConnectionLease.AcquireAuthoring(taskStore.DatabasePath);
            var current = CurrentConnection ?? throw new PersonalCloudK0ContractException("not_connected", "Personal Cloud is not connected.");
            if (deviceIdentity is null || syncHttp is null || taskStore is null)
                throw new PersonalCloudK0ContractException("sync_unavailable", "Personal Cloud sync is not available in this build.");
            await EnsureDispatchAvailableAsync(cancellationToken).ConfigureAwait(false);

            var initial = await taskStore.GetPersonalCloudInitialSyncProgressAsync(current.InstanceId, current.DeviceId, cancellationToken).ConfigureAwait(false);
            // Nothing is sent or applied until the user chooses what happens to this computer's tasks.
            if (await taskStore.GetPersonalCloudPairingComparisonAsync(current.InstanceId, current.DeviceId, cancellationToken).ConfigureAwait(false)
                is { State: PersonalCloudPairingComparisonState.AwaitingChoice })
                return await PairingChoiceRequiredAsync(current, cancellationToken).ConfigureAwait(false);
            var uploaded = 0;
            var downloaded = 0;
            // Legacy journals do not identify their initial seed. Pending ordinary edits are not evidence of first sync.
            var tracking = initial is { IsComplete: false };
            var started = Clock.GetTimestamp();
            var passStarted = started;
            var longestPass = TimeSpan.Zero;
            // Stopping between passes is a normal result; being cancelled inside one would look like a failure.
            bool MayStartPass()
            {
                var now = Clock.GetTimestamp();
                var passTime = Clock.GetElapsedTime(passStarted, now);
                if (passTime > longestPass) longestPass = passTime;
                passStarted = now;
                return (tracking || limit is not { FirstPassOnly: true }) &&
                    !(limit?.Time is { } time && Clock.GetElapsedTime(started, now) + longestPass > time);
            }
            client = new PersonalCloudSyncClient(syncHttp, deviceIdentity, taskStore, current,
                tracking ? (phase, token) => PublishInitialProgressAsync(current, phase, cancellationToken: token) : null,
                report is null ? null : (pushed, pulled) => report($"{uploaded + pushed} uploaded, {downloaded + pulled} downloaded"));
            async Task<PersonalCloudSyncResult> FinishAsync(PersonalCloudSyncResult result)
            {
                var finished = await FinishPassAsync(current, result, tracking, cancellationToken).ConfigureAwait(false);
                await client.ReportCatchupStatusAsync(cancellationToken).ConfigureAwait(false);
                return finished;
            }
            await client.DiscoverCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
            if (initial is { IsComplete: true })
                await ReportInitialProgressAsync(current, initial, true, cancellationToken).ConfigureAwait(false);
            if (tracking)
            {
                _lastReportedPhase = null;
                await PublishInitialProgressAsync(current, initial!.Total is null ? PersonalCloudInitialSyncPhase.Preparing : PersonalCloudInitialSyncPhase.Uploading,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                heartbeat = HeartbeatAsync(current, client, heartbeatCancellation.Token);
            }
            // The baseline below would otherwise delete these tasks again.
            if (tracking && initial!.Total is null)
                await taskStore.StageUnconnectedTaskRestoresAsync(current.InstanceId, current.DeviceId, cancellationToken).ConfigureAwait(false);
            PersonalCloudSyncResult firstPass;
            try { firstPass = await client.SyncAsync(MayStartPass, cancellationToken).ConfigureAwait(false); }
            catch (PersonalCloudK0ContractException exception) when (exception.Code == "pairing_choice_required")
            {
                return await PairingChoiceRequiredAsync(current, cancellationToken).ConfigureAwait(false);
            }
            uploaded = firstPass.PushedMutations;
            downloaded = firstPass.PulledChanges;
            if (firstPass.StoppedByLimit || firstPass.BlockedCode is not null && !firstPass.CanContinueOtherWork)
                return await FinishAsync(firstPass).ConfigureAwait(false);

            // The first pass compares tasks when it downloads the cloud's copy. If it could not, the first upload goes on as before.
            if (tracking) await taskStore.FinishPersonalCloudPairingComparisonAsync(current.InstanceId, current.DeviceId, cancellationToken).ConfigureAwait(false);
            var staged = await taskStore.ApplyPendingMicrosoftCategoriesAfterPullAsync(current, cancellationToken).ConfigureAwait(false);
            staged += await taskStore.StageUnpublishedTasksForPersonalCloudAsync(current.InstanceId, current.DeviceId, cancellationToken).ConfigureAwait(false);
            var pushed = firstPass.PushedMutations;
            var pulled = firstPass.PulledChanges;
            var checkpoint = firstPass.Checkpoint;
            var blockedCode = firstPass.BlockedCode;
            var canContinueOtherWork = firstPass.CanContinueOtherWork;
            // One Sync drains the whole queue, not only its first batch. A pass that is blocked, out of budget
            // or makes no progress ends the loop; the remaining changes stay queued and are counted for the user.
            var pending = await taskStore.GetPendingPersonalCloudOutboxAsync(current.InstanceId, current.DeviceId, cancellationToken).ConfigureAwait(false);
            var remaining = pending.Count;
            var canDrain = staged > 0 || tracking || firstPass.BlockedCode is null || firstPass.PushedMutations > 0;
            while (canDrain && remaining > 0 && MayStartPass())
            {
                var pass = await client.SyncAsync(MayStartPass, cancellationToken).ConfigureAwait(false);
                pushed = checked(pushed + pass.PushedMutations);
                pulled = checked(pulled + pass.PulledChanges);
                uploaded = pushed;
                downloaded = pulled;
                checkpoint = pass.Checkpoint;
                blockedCode = pass.BlockedCode;
                canContinueOtherWork = pass.CanContinueOtherWork;
                if (pass.StoppedByLimit || pass.BlockedCode is not null && (!pass.CanContinueOtherWork || pass.PushedMutations == 0)) break;
                var before = pending;
                pending = await taskStore.GetPendingPersonalCloudOutboxAsync(current.InstanceId, current.DeviceId, cancellationToken).ConfigureAwait(false);
                remaining = pending.Count;
                // New edits may grow the queue during a pass, so a moved front counts as progress too.
                canDrain = remaining < before.Count || pass.PushedMutations > 0 && remaining > 0 && pending[0].MutationId != before[0].MutationId;
            }
            return await FinishAsync(new(pushed, pulled, checkpoint)
                { BlockedCode = blockedCode, CanContinueOtherWork = canContinueOtherWork }).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            await heartbeatCancellation.CancelAsync().ConfigureAwait(false);
            PersonalCloudK0ContractException? backedOff = null;
            if (!cancellationToken.IsCancellationRequested &&
                exception is PersonalCloudK0ContractException { DispatchStatus: null, Code: "invalid_response" or "sync_failed" or "health_mismatch" or "health_unavailable" } failure &&
                syncHttp is not null && PersonalCloudDispatchHttp.PolicyFor(syncHttp) is { } dispatch && CurrentConnection is { } failedConnection)
            {
                var status = await dispatch.RecordFailureAsync(failedConnection.ServiceOrigin, cancellationToken).ConfigureAwait(false);
                backedOff = new(failure.Code, failure.Message, failure) { DispatchStatus = status };
            }
            if (CurrentConnection is { } current && taskStore is not null)
            {
                var code = exception is PersonalCloudK0ContractException contract ? contract.Code : null;
                var phase = code is not null ? PersonalCloudInitialSyncPhase.Blocked : PersonalCloudInitialSyncPhase.Interrupted;
                var error = backedOff?.DispatchStatus?.Code ?? (exception is PersonalCloudK0ContractException { DispatchStatus: not null } ? code
                    : code == "unauthorized" ? "unauthorized" : code is "version_conflict" or "entity_exists" or "pending_changes" ? "conflict"
                    : exception is OperationCanceledException ? "interrupted" : exception is HttpRequestException ? "offline" : "cloud_unavailable");
                await PublishInitialProgressAsync(current, phase, error, CancellationToken.None,
                    reportToCloud: client?.HasCurrentCapabilities == true && !cancellationToken.IsCancellationRequested,
                    reportCancellationToken: cancellationToken).ConfigureAwait(false);
            }
            if (backedOff is not null) throw backedOff;
            throw;
        }
        finally
        {
            await heartbeatCancellation.CancelAsync().ConfigureAwait(false);
            if (heartbeat is not null)
            {
                try { await heartbeat.ConfigureAwait(false); }
                catch (Exception) { /* The optional heartbeat cannot fail actual sync or retain the sync gate. */ }
            }
            _syncProgressGate.Release();
        }
    }

    private async Task<PersonalCloudSyncResult> PairingChoiceRequiredAsync(PersonalCloudConnectionProfile current, CancellationToken cancellationToken)
    {
        await PublishInitialProgressAsync(current, PersonalCloudInitialSyncPhase.Blocked, PairingChoiceRequiredCode, cancellationToken,
            reportToCloud: false).ConfigureAwait(false);
        var checkpoint = await taskStore!.GetPersonalCloudCheckpointAsync(current.InstanceId, current.DeviceId, cancellationToken).ConfigureAwait(false);
        return new PersonalCloudSyncResult(0, 0, checkpoint)
        {
            BlockedCode = PairingChoiceRequiredCode,
            InitialSyncProgress = await GetInitialSyncProgressAsync(cancellationToken).ConfigureAwait(false),
        };
    }

    public const string PairingChoiceRequiredCode = "pairing_choice_required";
    public const string TaskConflictsOpenCode = "task_conflicts_open";

    /// <summary>What the first comparison found, for the choice window. Null when no choice is waiting.</summary>
    public async Task<PersonalCloudPairingComparison?> GetWaitingPairingChoiceAsync(CancellationToken cancellationToken = default)
    {
        if (taskStore is null || CurrentConnection is not { } current) return null;
        var comparison = await taskStore.GetPersonalCloudPairingComparisonAsync(current.InstanceId, current.DeviceId, cancellationToken).ConfigureAwait(false);
        return comparison is { State: PersonalCloudPairingComparisonState.AwaitingChoice, Counts: not null } ? comparison : null;
    }

    /// <summary>How many tasks here were added, changed or removed since pairing.</summary>
    public async Task<int> CountEditsSincePairingAsync(CancellationToken cancellationToken = default) =>
        taskStore is null || CurrentConnection is not { } current ? 0
            : await taskStore.CountPersonalCloudPairingEditsAsync(current.InstanceId, current.DeviceId, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Applies the user's choice. The caller saves a restore point first, then applies the returned edits
    /// again as ordinary edits, and syncs. When <see cref="PersonalCloudPairingChoiceResult.CountsChanged"/>
    /// is true nothing was applied: show the new counts and ask again.
    /// </summary>
    public async Task<PersonalCloudPairingChoiceResult> ApplyPairingChoiceAsync(PersonalCloudPairingChoice choice, PersonalCloudPairingCounts shown,
        CancellationToken cancellationToken = default)
    {
        using var syncLease = taskStore is null ? null : PersonalCloudSyncLease.Acquire(taskStore.DatabasePath);
        var current = CurrentConnection ?? throw new PersonalCloudK0ContractException("not_connected", "Personal Cloud is not connected.");
        if (taskStore is null) throw new PersonalCloudK0ContractException("sync_unavailable", "Personal Cloud sync is not available in this build.");
        var result = await taskStore.ApplyPersonalCloudPairingChoiceAsync(current.InstanceId, current.DeviceId, choice, shown, cancellationToken).ConfigureAwait(false);
        if (!result.CountsChanged)
            await PublishInitialProgressAsync(current, PersonalCloudInitialSyncPhase.Preparing, cancellationToken: cancellationToken, reportToCloud: false).ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// Cancel before the choice: revokes this computer's access, forgets the connection and the staged
    /// download. Tasks here stay as they are, edits after pairing included; nothing was sent. If the cloud
    /// cannot be reached, nothing changes and Cancel can be repeated.
    /// </summary>
    public async Task CancelPairingAsync(CancellationToken cancellationToken = default)
    {
        var current = CurrentConnection ?? throw new PersonalCloudK0ContractException("not_connected", "Personal Cloud is not connected.");
        await DisconnectAsync(cancellationToken).ConfigureAwait(false);
        if (taskStore is not null)
            await taskStore.ForgetPersonalCloudPairingAsync(current.InstanceId, current.DeviceId, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<PersonalCloudSyncResult> FinishPassAsync(PersonalCloudConnectionProfile current,
        PersonalCloudSyncResult result, bool tracking, CancellationToken cancellationToken)
    {
        if (tracking && taskStore is not null)
        {
            var progress = await taskStore.GetPersonalCloudInitialSyncProgressAsync(current.InstanceId, current.DeviceId, cancellationToken).ConfigureAwait(false);
            if (result.BlockedCode is not null)
                await PublishInitialProgressAsync(current, PersonalCloudInitialSyncPhase.Blocked,
                    result.BlockedCode is PairingChoiceRequiredCode or "local_budget_exceeded" or "local_operation_budget_exceeded" or "fanout_bound_exceeded" or "catchup_status_unavailable" or PersonalCloudSyncResult.LabelSpacesUpgradeCode
                        ? result.BlockedCode : "conflict", cancellationToken).ConfigureAwait(false);
            else if (progress is { Total: not null } && progress.Acknowledged == progress.Total
                && await taskStore.GetDeferredPersonalCloudChangeCountAsync(current.InstanceId, cancellationToken).ConfigureAwait(false) == 0)
            {
                // Everything is uploaded, but the first sync is complete only once no conflict is open.
                if ((await taskStore.GetPersonalCloudTaskConflictsAsync(current.InstanceId, cancellationToken).ConfigureAwait(false)).Count > 0)
                    await PublishInitialProgressAsync(current, PersonalCloudInitialSyncPhase.Blocked, TaskConflictsOpenCode, cancellationToken).ConfigureAwait(false);
                else
                    await PublishInitialProgressAsync(current, PersonalCloudInitialSyncPhase.Complete, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            else
                await PublishInitialProgressAsync(current, PersonalCloudInitialSyncPhase.Interrupted, "interrupted", cancellationToken).ConfigureAwait(false);
        }
        return result with { InitialSyncProgress = await GetInitialSyncProgressAsync(cancellationToken).ConfigureAwait(false),
            RemainingChanges = taskStore is null ? 0 : (await taskStore.GetPersonalCloudWaitingChangesAsync(current.InstanceId, current.DeviceId, cancellationToken).ConfigureAwait(false)).Ready,
            TaskConflictCount = taskStore is null ? 0 : (await taskStore.GetPersonalCloudTaskConflictsAsync(current.InstanceId, cancellationToken).ConfigureAwait(false)).Count };
    }

    private async Task PublishInitialProgressAsync(PersonalCloudConnectionProfile current, PersonalCloudInitialSyncPhase phase,
        string? errorCode = null, CancellationToken cancellationToken = default, bool reportToCloud = true,
        CancellationToken? reportCancellationToken = null)
    {
        if (taskStore is null) return;
        var before = await taskStore.GetPersonalCloudInitialSyncProgressAsync(current.InstanceId, current.DeviceId, cancellationToken).ConfigureAwait(false);
        if (before is null || before.IsComplete) return;
        // Counts become available only after the staging transaction has frozen the complete seed range.
        if (before.Total is null && phase is PersonalCloudInitialSyncPhase.Uploading or PersonalCloudInitialSyncPhase.Downloading)
            phase = PersonalCloudInitialSyncPhase.Preparing;
        if (before.Phase != phase || before.ErrorCode != errorCode)
            await taskStore.SetPersonalCloudInitialSyncPhaseAsync(current.InstanceId, current.DeviceId, phase, errorCode, cancellationToken).ConfigureAwait(false);
        var progress = before with { Phase = phase, ErrorCode = errorCode };
        InitialSyncProgressChanged?.Invoke(progress);
        var reportToken = reportCancellationToken ?? cancellationToken;
        if (reportToCloud && !reportToken.IsCancellationRequested)
            await ReportInitialProgressAsync(current, progress, false, reportToken).ConfigureAwait(false);
    }

    private async Task HeartbeatAsync(PersonalCloudConnectionProfile current, PersonalCloudSyncClient client, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            if (taskStore is null) return;
            if (!client.HasCurrentCapabilities) continue;
            var progress = await taskStore.GetPersonalCloudInitialSyncProgressAsync(current.InstanceId, current.DeviceId, cancellationToken).ConfigureAwait(false);
            if (progress is null || progress.IsComplete) return;
            await ReportInitialProgressAsync(current, progress, true, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ReportInitialProgressAsync(PersonalCloudConnectionProfile current, PersonalCloudInitialSyncProgress progress,
        bool heartbeat, CancellationToken cancellationToken)
    {
        if (taskStore is null || syncHttp is null || deviceIdentity is null) return;
        await _reportGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Global brakes stop optional traffic too. Upload-only holds can still
            // report an incomplete seed without blocking downloads.
            if (await GetDispatchStatusAsync(cancellationToken).ConfigureAwait(false) is { BlocksReads: true }) return;
            if (!heartbeat && _lastReportedPhase == progress.Phase && DateTimeOffset.UtcNow - _lastReportAt < TimeSpan.FromSeconds(30)) return;
            _lastReportAt = DateTimeOffset.UtcNow;
            _lastReportedPhase = progress.Phase;
            // Reserve durably before sending: a failed/late request must never reuse a sequence after restart.
            var sequence = await taskStore.AdvancePersonalCloudInitialReportSequenceAsync(current.InstanceId, current.DeviceId, cancellationToken).ConfigureAwait(false);
            if (sequence <= 0) return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            var access = await deviceIdentity.IssueAccessTokenAsync(current.ServiceOrigin, timeout.Token).ConfigureAwait(false);
            var blocked = progress.Phase is PersonalCloudInitialSyncPhase.Blocked or PersonalCloudInitialSyncPhase.Interrupted;
            var payload = new Dictionary<string, object?>
            {
                ["protocolVersion"] = 1, ["reportSequence"] = sequence,
                ["state"] = progress.IsComplete ? "complete" : blocked ? "blocked" : "uploading",
                ["acknowledged"] = progress.Acknowledged, ["total"] = progress.Total,
            };
            // The legacy initial-status endpoint has a fixed allowlist. Keep
            // detailed local dispatch reasons local; this endpoint is not general
            // catch-up telemetry after its terminal initial-complete state.
            if (blocked) payload["errorCode"] = progress.ErrorCode is "offline" or "unauthorized" or "cloud_unavailable" or "conflict" or "interrupted" or "unknown"
                ? progress.ErrorCode : "cloud_unavailable";
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(current.ServiceOrigin, "/sync/initial-status"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access.AccessToken);
            request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var response = await PersonalCloudDispatchHttp.SendAsync(syncHttp, request, timeout.Token).ConfigureAwait(false);
            // Optional diagnostics: unsupported endpoints, revoked auth, timeouts and all HTTP failures preserve real sync.
        }
        catch (Exception) { /* Progress reporting must never discard or fail task delivery. */ }
        finally { _reportGate.Release(); }
    }
}
