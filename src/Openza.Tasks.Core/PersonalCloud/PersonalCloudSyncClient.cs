using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Openza.Tasks.Core.Data;

namespace Openza.Tasks.Core.PersonalCloud;

public sealed record PersonalCloudSyncResult(int PushedMutations, int PulledChanges, long Checkpoint)
{
    public const string LabelSpacesUpgradeCode = "label_spaces_upgrade_required";
    public const string LabelSpacesUpgradeMessage = "Some label changes wait for a Personal Cloud update";
    public const string ProjectMoveUpgradeCode = "project_move_upgrade_required";
    public const string BulkTaskEditsUpgradeCode = "bulk_task_edits_upgrade_required";
    public const string BulkTaskEditsUpgradeMessage = "Upgrade Personal Cloud to sync pending bulk task edits";
    public const string ProjectMoveConflictCode = "project_move_conflict";
    public const string ProjectMoveConflictMessage = "A project move needs a decision before uploads can resume";
    public const string ProjectMoveUpgradeMessage = "Some project moves wait for a Personal Cloud update";

    public const string TaskLinkWaitingCode = "task_link_waiting";
    public const string TaskLinkWaitingMessage = "A deleted task waits for its connected app link to be removed. The Sync page says why";

    public int TaskConflictCount { get; init; }
    public string? BlockedCode { get; init; }
    public bool CanContinueOtherWork { get; init; }
    /// <summary>Changes that were ready to upload when this Sync stopped, for example because its time was used up.</summary>
    public long RemainingChanges { get; init; }
    public PersonalCloudInitialSyncProgress? InitialSyncProgress { get; init; }
    /// <summary>A refused label was settled, but the caller's limit left the uploads behind it for later.</summary>
    internal bool StoppedByLimit { get; init; }
}

public sealed partial class PersonalCloudSyncClient(
    HttpClient http,
    PersonalCloudDeviceIdentityClient identity,
    SqliteTaskStore store,
    PersonalCloudConnectionProfile connection,
    Func<PersonalCloudInitialSyncPhase, CancellationToken, Task>? progress = null,
    Action<int, int>? reportCounts = null)
{
    private const int ChangePageLimit = PersonalCloudK3Codec.ChangePageLimit;
    private const int PushBatchLimit = 100;
    private const int MaximumChangePages = 100;
    private const int MaximumResponseBytes = 2 * 1024 * 1024;
    private bool _supportsWorkspacePaging;
    private DateTimeOffset? _responseDate;

    private const int LabelRefusalLimit = 20;
    private (PersonalCloudK1OutboxEntry Entry, string Code)? _refusedLabel;
    private int _earlierPushed, _earlierPulled;
    private int _passPushed;
    private int _queuedReminders;

    public Task<PersonalCloudSyncResult> SyncAsync(CancellationToken cancellationToken = default) => SyncAsync(null, cancellationToken);

    internal async Task<PersonalCloudSyncResult> SyncAsync(Func<bool>? mayStartPass, CancellationToken cancellationToken)
    {
        (_earlierPushed, _earlierPulled) = (0, 0);
        var result = await SyncOnceAsync(cancellationToken).ConfigureAwait(false);
        // A refused label is settled with the labels just downloaded. Then the uploads behind it are sent.
        for (var settled = 0; settled < LabelRefusalLimit && _refusedLabel is { } refused &&
            await store.SettleRefusedLabelAsync(refused.Entry, refused.Code, cancellationToken).ConfigureAwait(false); settled++)
        {
            if (mayStartPass?.Invoke() == false)
                return result with { BlockedCode = result.BlockedCode == refused.Code ? null : result.BlockedCode, StoppedByLimit = true };
            (_earlierPushed, _earlierPulled) = (result.PushedMutations, result.PulledChanges);
            var next = await SyncOnceAsync(cancellationToken).ConfigureAwait(false);
            result = next with { PushedMutations = _earlierPushed + next.PushedMutations, PulledChanges = _earlierPulled + next.PulledChanges };
        }
        if (_queuedReminders > 0 && result.BlockedCode is null && mayStartPass?.Invoke() != false)
        {
            (_earlierPushed, _earlierPulled) = (result.PushedMutations, result.PulledChanges);
            var next = await SyncOnceAsync(cancellationToken).ConfigureAwait(false);
            result = next with { PushedMutations = _earlierPushed + next.PushedMutations, PulledChanges = _earlierPulled + next.PulledChanges };
        }
        return result;
    }

    private async Task<PersonalCloudSyncResult> SyncOnceAsync(CancellationToken cancellationToken)
    {
        _refusedLabel = null;
        _passPushed = 0;
        _queuedReminders = 0;
        // Negotiation is scoped to this pass, including retries on the same client.
        _batchCapabilityKnown = false;
        _catchupReportRejected = false;
        await DiscoverCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
        await PrepareConnectedAppsAccessAsync(cancellationToken).ConfigureAwait(false);
        var (pending, labelsDeferred) = await store.PreparePersonalCloudLabelQueueAsync(connection.InstanceId, connection.DeviceId,
            _supportsLabelSpaces, _supportsProjectMove, cancellationToken, _supportsTaskTrash, _supportsBulkTaskEdits, _supportsSourceUnlink, _supportsChecklistOrder).ConfigureAwait(false);
        var prefix = await SelectBudgetPrefixAsync(pending, cancellationToken).ConfigureAwait(false);
        var access = await identity.IssueAccessTokenAsync(connection.ServiceOrigin, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(access.InstanceId, connection.InstanceId, StringComparison.Ordinal) ||
            !string.Equals(access.DeviceId, connection.DeviceId, StringComparison.Ordinal))
        {
            throw new PersonalCloudK0ContractException(
                "unauthorized",
                "The paired desktop identity does not match the saved Personal Cloud connection.");
        }

        var bootstrapAttempts = 0;
        var catchupUploadReady = await ReportCatchupStatusAsync(cancellationToken).ConfigureAwait(false);
        bool ReserveBootstrapAttempt() => ++bootstrapAttempts <= 3;
        if (progress is not null) await progress(PersonalCloudInitialSyncPhase.Uploading, cancellationToken).ConfigureAwait(false);
        var pushed = 0;
        string? blockedCode = null;
        if (!catchupUploadReady && prefix.Items.Count > 0)
            blockedCode = "catchup_status_unavailable";
        else if (prefix.Items.Count > 0)
            (pushed, blockedCode, labelsDeferred) = await PushBudgetedPendingAsync(prefix, access.AccessToken, labelsDeferred, cancellationToken).ConfigureAwait(false);
        else if (prefix.PauseAfter && PersonalCloudDispatchHttp.PolicyFor(http) is { } pausedDispatch)
            blockedCode = (await pausedDispatch.GetStatusAsync(connection.ServiceOrigin, cancellationToken).ConfigureAwait(false)).Code;
        reportCounts?.Invoke(_earlierPushed + pushed, _earlierPulled);

        var canContinueOtherWork = blockedCode is null &&
            await store.HasDeferredHistoricalCompletionImportsAsync(connection.InstanceId, cancellationToken).ConfigureAwait(false);
        if (canContinueOtherWork)
            blockedCode = "upgrade_required";

        if (progress is not null) await progress(PersonalCloudInitialSyncPhase.Downloading, cancellationToken).ConfigureAwait(false);
        if (_supportsWorkspace && !labelsDeferred && blockedCode is null && !await store.HasPersonalCloudWorkspaceBaselineAsync(connection.InstanceId, cancellationToken).ConfigureAwait(false) &&
            (await store.GetPendingPersonalCloudOutboxAsync(connection.InstanceId, connection.DeviceId, cancellationToken).ConfigureAwait(false)).Count == 0 &&
            (await store.GetPersonalCloudTaskConflictsAsync(connection.InstanceId, cancellationToken).ConfigureAwait(false)).Count == 0 &&
            !await store.HasDeferredProviderCommandCancellationsAsync(connection.InstanceId, cancellationToken).ConfigureAwait(false) &&
            !await store.HasDeferredHistoricalCompletionImportsAsync(connection.InstanceId, cancellationToken).ConfigureAwait(false))
        {
            await ReplaceWorkspaceBaselineAsync(access.AccessToken, ReserveBootstrapAttempt, cancellationToken).ConfigureAwait(false);
        }
        // Changes read before the cloud kept checklist order carried none, so the first pass that can read it
        // downloads the whole cloud copy once. It waits until nothing local is unsent or undecided, because the
        // download replaces the local copy of cloud data.
        else if (_supportsWorkspace && (_supportsChecklistOrder || _supportsReminders) && !labelsDeferred && blockedCode is null &&
            (_supportsChecklistOrder && !await store.IsPersonalCloudChecklistOrderHydratedAsync(connection.InstanceId, cancellationToken).ConfigureAwait(false) ||
                _supportsReminders && !await store.IsPersonalCloudRemindersHydratedAsync(connection.InstanceId, cancellationToken).ConfigureAwait(false)) &&
            await store.HasPersonalCloudWorkspaceBaselineAsync(connection.InstanceId, cancellationToken).ConfigureAwait(false) &&
            (await store.GetPendingPersonalCloudOutboxAsync(connection.InstanceId, connection.DeviceId, cancellationToken).ConfigureAwait(false)).Count == 0 &&
            (await store.GetPersonalCloudTaskConflictsAsync(connection.InstanceId, cancellationToken).ConfigureAwait(false)).Count == 0 &&
            await store.GetDeferredPersonalCloudChangeCountAsync(connection.InstanceId, cancellationToken).ConfigureAwait(false) == 0 &&
            !await store.HasDeferredProviderCommandCancellationsAsync(connection.InstanceId, cancellationToken).ConfigureAwait(false) &&
            !await store.HasDeferredHistoricalCompletionImportsAsync(connection.InstanceId, cancellationToken).ConfigureAwait(false))
        {
            await ReplaceWorkspaceBaselineAsync(access.AccessToken, ReserveBootstrapAttempt, cancellationToken).ConfigureAwait(false);
        }
        var checkpoint = await store.GetPersonalCloudCheckpointAsync(
            connection.InstanceId,
            connection.DeviceId,
            cancellationToken).ConfigureAwait(false);
        var pulled = 0;
        var caughtUp = false;
        for (var pageNumber = 0; pageNumber < MaximumChangePages; pageNumber++)
        {
            var path = $"/sync/changes?after={checkpoint.ToString(CultureInfo.InvariantCulture)}&limit={ChangePageLimit}";
            if (_supportsWorkspace) path += "&workspace=1";
            if (_supportsWorkspacePaging) path += "&paged=1";
            if (_supportsLabelSpaces) path += "&labelSpaces=1";
            if (_supportsProjectMove) path += "&projectMove=1";
            if (_supportsTaskTrash) path += "&taskTrash=1";
            if (_supportsChecklistOrder) path += "&checklistOrder=1";
            if (_supportsReminders) path += "&reminders=1";
            using var request = CreateAuthorizedRequest(HttpMethod.Get, path, access.AccessToken);
            string pageJson;
            try { pageJson = await SendForJsonAsync(request, cancellationToken).ConfigureAwait(false); }
            catch (PersonalCloudK0ContractException exception) when (exception.Code == "checkpoint_expired")
            {
                try { await store.EnsureNoPendingPersonalCloudIntentsAsync(connection.InstanceId, cancellationToken).ConfigureAwait(false); }
                catch (PersonalCloudK0ContractException pendingException) when (pendingException.Code == "pending_intents")
                {
                    throw new PersonalCloudK0ContractException("checkpoint_expired_pending",
                        "Cloud history expired while local edits or deferred changes remain unresolved. They have been preserved; resolve them before replacing the replica.");
                }
                if (_supportsWorkspace) checkpoint = await ReplaceWorkspaceBaselineAsync(access.AccessToken, ReserveBootstrapAttempt, cancellationToken).ConfigureAwait(false);
                else
                {
                    using var bootstrapRequest = CreateAuthorizedRequest(HttpMethod.Get, "/sync/bootstrap", access.AccessToken);
                    var bootstrapJson = await SendForJsonAsync(bootstrapRequest, cancellationToken).ConfigureAwait(false);
                    checkpoint = await store.ReplacePersonalCloudReplicaFromBootstrapAsync(connection.InstanceId, connection.DeviceId, bootstrapJson, cancellationToken).ConfigureAwait(false);
                }
                continue;
            }
            var page = PersonalCloudK3Codec.ParseChangePage(pageJson);
            if (_supportsWorkspacePaging && (page.HasMore is null || page.HasMore == true && page.Changes.Count == 0))
                throw new PersonalCloudK0ContractException("invalid_response", "Personal Cloud returned an invalid paged change response.");
            checkpoint = await store.ApplyPersonalCloudChangePageAsync(
                connection.InstanceId,
                connection.DeviceId,
                pageJson,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            pulled = checked(pulled + page.Changes.Count);
            reportCounts?.Invoke(_earlierPushed + pushed, _earlierPulled + pulled);
            if (page.HasMore is false || page.HasMore is null && page.Changes.Count < ChangePageLimit)
            {
                caughtUp = true;
                break;
            }
        }
        if (!caughtUp)
        {
            throw new PersonalCloudK0ContractException(
                "sync_incomplete",
                "Personal Cloud returned too many change pages for one sync pass.");
        }

        // With the cloud copy read, send the reminders that differ from it. They go in one more pass.
        if (_supportsReminders && blockedCode is null && !labelsDeferred &&
            await store.IsPersonalCloudRemindersHydratedAsync(connection.InstanceId, cancellationToken).ConfigureAwait(false))
            _queuedReminders = await store.QueuePersonalCloudRemindersAsync(connection.InstanceId, connection.DeviceId, cancellationToken).ConfigureAwait(false);

        var acknowledgement = PersonalCloudK4Codec.CreateCheckpointAcknowledgement(
            connection.InstanceId,
            connection.DeviceId,
            checkpoint);
        using (var request = CreateAuthorizedRequest(HttpMethod.Post, "/sync/checkpoints", access.AccessToken))
        {
            request.Content = new StringContent(
                PersonalCloudK0Codec.Serialize(acknowledgement),
                Encoding.UTF8,
                "application/json");
            var receiptJson = await SendForJsonAsync(request, cancellationToken).ConfigureAwait(false);
            var receipt = PersonalCloudK4Codec.ParseCheckpointReceipt(receiptJson, connection.DeviceId);
            if (receipt.AcknowledgedCheckpoint != checkpoint)
            {
                throw new PersonalCloudK0ContractException(
                    "sequence_gap",
                    "Personal Cloud acknowledged a different replica checkpoint.");
            }
        }

        await store.AutoResolvePersonalCloudTaskConflictsAsync(connection.InstanceId, cancellationToken, _supportsSourceClaim).ConfigureAwait(false);
        var conflicts = await store.GetPersonalCloudTaskConflictsAsync(connection.InstanceId, cancellationToken).ConfigureAwait(false);
        if (conflicts.Any(conflict => conflict.IsProjectMove))
        {
            blockedCode = PersonalCloudSyncResult.ProjectMoveConflictCode;
            canContinueOtherWork = false;
        }
        if (await store.GetDeferredPersonalCloudChangeCountAsync(connection.InstanceId, cancellationToken).ConfigureAwait(false) > 0)
            blockedCode ??= "pending_changes";
        if (labelsDeferred && blockedCode is null)
        {
            blockedCode = !_supportsBulkTaskEdits && await store.HasDeferredBulkTaskEditsAsync(connection.InstanceId, connection.DeviceId, cancellationToken).ConfigureAwait(false)
                ? PersonalCloudSyncResult.BulkTaskEditsUpgradeCode
                : await store.HasWaitingSourceUnlinksAsync(connection.InstanceId, connection.DeviceId, cancellationToken).ConfigureAwait(false)
                ? PersonalCloudSyncResult.TaskLinkWaitingCode
                : !_supportsSourceUnlink && await store.HasDeferredSourceUnlinksAsync(connection.InstanceId, connection.DeviceId, cancellationToken).ConfigureAwait(false)
                ? "upgrade_required"
                : !_supportsTaskTrash && await store.HasDeferredTaskTrashAsync(connection.InstanceId, connection.DeviceId, cancellationToken).ConfigureAwait(false)
                ? "upgrade_required"
                : !_supportsChecklistOrder && await store.HasDeferredChecklistOrdersAsync(connection.InstanceId, connection.DeviceId, cancellationToken).ConfigureAwait(false)
                ? "upgrade_required"
                : !_supportsProjectMove && await store.HasDeferredProjectMovesAsync(connection.InstanceId, connection.DeviceId, cancellationToken).ConfigureAwait(false)
                    ? PersonalCloudSyncResult.ProjectMoveUpgradeCode : PersonalCloudSyncResult.LabelSpacesUpgradeCode;
            canContinueOtherWork = true;
        }
        if (pulled > 0)
            await store.ResolveHeldCopiesAlreadyInPersonalCloudAsync(connection.InstanceId, cancellationToken).ConfigureAwait(false);
        if (blockedCode == "fanout_bound_exceeded" && PersonalCloudDispatchHttp.PolicyFor(http) is { } retryPolicy)
            await retryPolicy.RecordFailureAsync(connection.ServiceOrigin, cancellationToken).ConfigureAwait(false);
        await ReportCatchupStatusAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(() => store.PrunePersonalCloudHistoryAsync(connection.InstanceId, connection.DeviceId, checkpoint,
                cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        catch (Microsoft.Data.Sqlite.SqliteException exception) when (exception.SqliteErrorCode is 5 or 6)
        {
            System.Diagnostics.Trace.TraceWarning("Personal Cloud history cleanup deferred because the database is busy.");
        }
        return new PersonalCloudSyncResult(pushed, pulled, checkpoint)
        { BlockedCode = blockedCode, TaskConflictCount = conflicts.Count, CanContinueOtherWork = canContinueOtherWork };
    }

    private HttpRequestMessage CreateAuthorizedRequest(HttpMethod method, string path, string accessToken)
    {
        var request = new HttpRequestMessage(method, new Uri(connection.ServiceOrigin, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return request;
    }

    private async Task<string> SendForJsonAsync(HttpRequestMessage request, CancellationToken cancellationToken, bool batchRequest = false)
    {
        using var response = await identity.SendAuthorizedAsync(http, request, connection, cancellationToken).ConfigureAwait(false);
        _responseDate = response.Headers.Date;
        if (batchRequest && response.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.MethodNotAllowed or System.Net.HttpStatusCode.NotImplemented)
            throw new BatchEndpointUnavailableException();
        if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
        {
            await identity.InvalidateAccessTokenAsync(connection.ServiceOrigin, CancellationToken.None).ConfigureAwait(false);
            throw new PersonalCloudK0ContractException("unauthorized", "Personal Cloud authorization must be renewed. Pending edits have been preserved.");
        }
        if (response.Content.Headers.ContentLength is > MaximumResponseBytes)
        {
            throw new PersonalCloudK0ContractException("sync_failed", "Personal Cloud returned an oversized response.");
        }

        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var destination = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            if (destination.Length + read > MaximumResponseBytes)
            {
                throw new PersonalCloudK0ContractException("sync_failed", "Personal Cloud returned an oversized response.");
            }
            destination.Write(buffer, 0, read);
        }
        if (destination.Length == 0)
        {
            throw new PersonalCloudK0ContractException("sync_failed", "Personal Cloud returned an empty response.");
        }
        var json = Encoding.UTF8.GetString(destination.GetBuffer(), 0, checked((int)destination.Length));
        if (!response.IsSuccessStatusCode)
        {
            var retryableError = false;
            var code = response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden
                ? "unauthorized" : "sync_failed";
            if (code != "unauthorized")
            {
                try
                {
                    using var document = JsonDocument.Parse(json);
                    if (document.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object &&
                        error.TryGetProperty("code", out var value) && value.ValueKind == JsonValueKind.String &&
                        value.GetString() is { } returnedCode &&
                        (IsPermanentMutationRejection(returnedCode) || returnedCode is "unknown_operation" or "checkpoint_expired" or "upgrade_required" or "bootstrap_changed" or "response_too_large" ||
                         returnedCode == "fanout_bound_exceeded" && response.StatusCode == System.Net.HttpStatusCode.Conflict &&
                         _supportsFanoutBudget && request.Options.TryGetValue(PersonalCloudMutationCost.GuardedFanoutBound, out _) &&
                         error.TryGetProperty("retryable", out var retryable) && retryable.ValueKind == JsonValueKind.True))
                    {
                        code = returnedCode;
                        retryableError = error.TryGetProperty("retryable", out var retry) && retry.ValueKind != JsonValueKind.False;
                    }
                }
                catch (JsonException) { /* Do not expose untrusted response contents. */ }
            }
            throw new PersonalCloudK0ContractException(code, code switch
            {
                "bootstrap_changed" => "Personal Cloud changed while downloading its baseline. Retry Sync to download a consistent snapshot.",
                "response_too_large" => "A Personal Cloud record exceeds the supported response size. The current replica and pending edits have been preserved.",
                _ => "Personal Cloud could not complete the sync request. Pending edits have been preserved.",
            })
            {
                IsDefinitiveMutationRejection = (!retryableError || code == "parent_not_found") && (int)response.StatusCode is 400 or 404 or 409 or 422,
            };
        }
        return json;
    }

    private static bool IsPermanentMutationRejection(string code) => code is
        "version_conflict" or "entity_exists" or "entity_not_found" or "invalid_transition" or
        "command_superseded" or "command_busy" or "sequence_gap" or "mutation_id_reuse" or "mutation_id_reused" or "invalid_request" or
        "parent_not_found" or "source_not_found" or "command_not_found" or "source_identity_conflict" or "stale_snapshot" or "response_too_large" or "unknown_operation";
}
