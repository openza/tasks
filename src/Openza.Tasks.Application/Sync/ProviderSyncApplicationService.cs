using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.Sync;

namespace Openza.Tasks.Application.Sync;

public static class ProviderCredentialKeys
{
    public const string TodoistToken = "todoist-token";
}

public sealed record ProviderSyncPreflight(
    string Provider,
    string Direction,
    string Scope,
    bool Supported,
    bool Configured,
    bool Active,
    bool CredentialAvailable,
    DateTimeOffset? LastFullSyncAt,
    PendingProviderWriteSummary Pending)
{
    public bool Ready => Supported && Configured && Active && CredentialAvailable;
}

public sealed record ProviderPushResult(
    string Provider,
    string Direction,
    string Scope,
    bool Success,
    PendingProviderWriteSummary Planned,
    PendingProviderWriteSummary Applied,
    PendingProviderWriteSummary Remaining,
    string? Error = null)
{
    public SyncSummary? FullSync { get; init; }
}

public sealed class ProviderSyncApplicationService(
    ITaskStore store,
    ICredentialStore credentials,
    Func<string, string, ISyncProvider> providerFactory)
{
    public const string TodoistProvider = IntegrationIds.Todoist;
    public const string PushDirection = "push";
    public const string PendingScope = "pending";
    public const string BothDirection = "both";
    public const string AllScope = "all";
    private const string TodoistConnectionId = "todoist_default";

    public async Task<ProviderSyncPreflight> GetPreflightAsync(
        string provider,
        string direction,
        string scope,
        CancellationToken cancellationToken = default)
    {
        ValidateContract(provider, direction, scope);
        var integration = (await store.GetIntegrationsAsync(cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(item => string.Equals(item.Id, provider, StringComparison.Ordinal));
        var credential = await TryGetCredentialAsync(cancellationToken).ConfigureAwait(false);
        var pending = await store.GetPendingProviderWriteSummaryAsync(provider, cancellationToken).ConfigureAwait(false);
        return new ProviderSyncPreflight(
            provider,
            direction,
            scope,
            Supported: true,
            Configured: integration?.IsConfigured == true,
            Active: integration?.IsActive == true,
            CredentialAvailable: !string.IsNullOrWhiteSpace(credential),
            integration?.LastSyncAt,
            pending);
    }

    public async Task<ProviderPushResult> PushPendingAsync(
        string provider,
        string direction,
        string scope,
        CancellationToken cancellationToken = default)
    {
        var preflight = await GetPreflightAsync(provider, direction, scope, cancellationToken).ConfigureAwait(false);
        if (preflight.Pending.Total == 0)
        {
            return new ProviderPushResult(
                provider,
                direction,
                scope,
                Success: true,
                preflight.Pending,
                new PendingProviderWriteSummary(0, 0, 0),
                preflight.Pending);
        }
        if (!preflight.Ready)
        {
            throw new InvalidOperationException(
                "Todoist is not ready for CLI sync. Connect and enable it in Openza Tasks Settings first.");
        }

        var credential = await credentials.GetAsync(ProviderCredentialKeys.TodoistToken, cancellationToken).ConfigureAwait(false);
        var engine = new TaskSyncEngine(store);
        var applied = new PendingProviderWriteSummary(0, 0, 0);
        try
        {
            var failedBefore = (await store.GetFailedProviderWritesAsync(provider, cancellationToken).ConfigureAwait(false))
                .Select(write => write.Id).ToHashSet(StringComparer.Ordinal);
            var syncProvider = providerFactory(credential!, TodoistConnectionId);
            applied = await engine.SyncPendingProviderWritesAsync(syncProvider, cancellationToken).ConfigureAwait(false);
            var remaining = await store.GetPendingProviderWriteSummaryAsync(provider, cancellationToken).ConfigureAwait(false);
            var newFailures = (await store.GetFailedProviderWritesAsync(provider, cancellationToken).ConfigureAwait(false))
                .Where(write => !failedBefore.Contains(write.Id)).ToArray();
            var failed = remaining.Total > 0 || newFailures.Length > 0;
            return new ProviderPushResult(
                provider,
                direction,
                scope,
                Success: !failed,
                preflight.Pending,
                applied,
                remaining,
                failed ? "One or more provider writes remain queued or failed." : null);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var remaining = await store.GetPendingProviderWriteSummaryAsync(provider, cancellationToken).ConfigureAwait(false);
            return new ProviderPushResult(
                provider,
                direction,
                scope,
                Success: false,
                preflight.Pending,
                applied,
                remaining,
                exception.Message);
        }
    }

    public async Task<ProviderPushResult> SyncBothAsync(
        string provider,
        string direction,
        string scope,
        CancellationToken cancellationToken = default)
    {
        var preflight = await GetPreflightAsync(provider, direction, scope, cancellationToken).ConfigureAwait(false);
        if (!preflight.Ready)
        {
            throw new InvalidOperationException(
                "Todoist is not ready for CLI sync. Connect and enable it in Openza Tasks Settings first.");
        }

        var credential = await credentials.GetAsync(ProviderCredentialKeys.TodoistToken, cancellationToken).ConfigureAwait(false);
        var summary = await new TaskSyncEngine(store)
            .SyncAsync(providerFactory(credential!, TodoistConnectionId), cancellationToken)
            .ConfigureAwait(false);
        var remaining = await store.GetPendingProviderWriteSummaryAsync(provider, cancellationToken).ConfigureAwait(false);
        return new ProviderPushResult(
            provider,
            direction,
            scope,
            summary.Success,
            preflight.Pending,
            new PendingProviderWriteSummary(
                summary.CompletionsSynced - summary.ReopensSynced,
                summary.ReopensSynced,
                summary.DateUpdatesSynced),
            remaining,
            summary.Error)
        { FullSync = summary };
    }

    public static void ValidateContract(string provider, string direction, string scope)
    {
        if (!string.Equals(provider, TodoistProvider, StringComparison.Ordinal))
        {
            throw new ArgumentException("--provider must be todoist. Other providers are not supported by CLI sync yet.");
        }
        if (string.Equals(direction, PushDirection, StringComparison.Ordinal) &&
            string.Equals(scope, PendingScope, StringComparison.Ordinal))
        {
            return;
        }
        if (string.Equals(direction, BothDirection, StringComparison.Ordinal) &&
            string.Equals(scope, AllScope, StringComparison.Ordinal)) return;
        throw new ArgumentException("Use --direction push --scope pending or --direction both --scope all.");
    }

    private async Task<string?> TryGetCredentialAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await credentials.GetAsync(ProviderCredentialKeys.TodoistToken, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

}
