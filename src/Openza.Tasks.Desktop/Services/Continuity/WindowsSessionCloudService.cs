using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Desktop.Services.Continuity;

// The composed service is the barrier, so callers outside the window also stay offline.
internal sealed class WindowsSessionCloudService(WindowsContinuitySession session, IPersonalCloudSetupService inner)
    : IPersonalCloudSetupService, IPersonalCloudProviderBridgeService, IPersonalCloudInitialSyncProgressService, IPersonalCloudDispatchStatusService, IPersonalCloudReleaseStatusService, IPersonalCloudPairingChoiceService, IPersonalCloudReplaceTasksService
{
    public Task<PersonalCloudReleaseStatus> CheckForCloudUpdateAsync(CancellationToken cancellationToken = default) =>
        inner is IPersonalCloudReleaseStatusService releases
            ? releases.CheckForCloudUpdateAsync(cancellationToken)
            : Task.FromResult(new PersonalCloudReleaseStatus(null, false));
    internal WindowsContinuitySession Session => session;
    public bool IsConfigured => inner.IsConfigured;
    // Keep local authoring attached to the existing identity and its durable outbox.
    public PersonalCloudConnectionProfile? CurrentConnection => inner.CurrentConnection;
    private T Run<T>(Func<T> operation) { session.EnsureCloudAccess(); return operation(); }
    public Task OpenAsync(CancellationToken cancellationToken = default) => Run(() => inner.OpenAsync(cancellationToken));
    public Task<PersonalCloudProvisioningResult> ConnectAsync(CancellationToken cancellationToken = default, IProgress<PersonalCloudSetupProgress>? progress = null) => Run(() => inner.ConnectAsync(cancellationToken, progress));
    public Task<PersonalCloudConnectionProfile> PairExistingAsync(Uri serviceOrigin, string grant, string deviceName, bool providerBridge, CancellationToken cancellationToken = default) => Run(() => inner.PairExistingAsync(serviceOrigin, grant, deviceName, providerBridge, cancellationToken));
    public Task<PersonalCloudSyncResult> SyncAsync(CancellationToken cancellationToken = default) => Run(() => inner.SyncAsync(cancellationToken));
    public Task<PersonalCloudSyncResult> SyncAsync(PersonalCloudDrainLimit limit, CancellationToken cancellationToken, Action<string>? report = null) =>
        Run(() => inner.SyncAsync(limit, cancellationToken, report));
    public Task<CloudflareD1Export> ExportAsync(CancellationToken cancellationToken = default) => Run(() => inner.ExportAsync(cancellationToken));
    public Task<PersonalCloudUpgradeResult> UpgradeAsync(CancellationToken cancellationToken = default) => Run(() => inner.UpgradeAsync(cancellationToken));
    public Task DisconnectAsync(CancellationToken cancellationToken = default) => Run(() => inner.DisconnectAsync(cancellationToken));
    public Task RemoveAsync(CancellationToken cancellationToken = default) => Run(() => inner.RemoveAsync(cancellationToken));
    public Task<PersonalCloudProviderBridgeResult> RunProviderBridgeAsync(IReadOnlyList<PersonalCloudConfiguredProvider> providers, CancellationToken cancellationToken = default) =>
        Run(() => ((IPersonalCloudProviderBridgeService)inner).RunProviderBridgeAsync(providers, cancellationToken));
    public Task RetryProviderCommandAsync(string taskId, CancellationToken cancellationToken = default) =>
        Run(() => ((IPersonalCloudProviderBridgeService)inner).RetryProviderCommandAsync(taskId, cancellationToken));
    public Task DismissProviderCommandAsync(string taskId, CancellationToken cancellationToken = default) =>
        Run(() => ((IPersonalCloudProviderBridgeService)inner).DismissProviderCommandAsync(taskId, cancellationToken));
    public event Action<PersonalCloudInitialSyncProgress>? InitialSyncProgressChanged
    {
        add { if (inner is IPersonalCloudInitialSyncProgressService progress) progress.InitialSyncProgressChanged += value; }
        remove { if (inner is IPersonalCloudInitialSyncProgressService progress) progress.InitialSyncProgressChanged -= value; }
    }
    public Task<PersonalCloudInitialSyncProgress?> GetInitialSyncProgressAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        session.EnsureActive();
        if (session.CloudAccessInhibited) return Task.FromResult<PersonalCloudInitialSyncProgress?>(null);
        return Run(() => inner is IPersonalCloudInitialSyncProgressService progress ? progress.GetInitialSyncProgressAsync(cancellationToken) : Task.FromResult<PersonalCloudInitialSyncProgress?>(null));
    }
    public Task<PersonalCloudDispatchStatus?> GetDispatchStatusAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        session.EnsureActive();
        if (session.CloudAccessInhibited) return Task.FromResult<PersonalCloudDispatchStatus?>(null);
        return Run(() => inner is IPersonalCloudDispatchStatusService dispatch ? dispatch.GetDispatchStatusAsync(cancellationToken)
            : Task.FromResult<PersonalCloudDispatchStatus?>(null));
    }
    private IPersonalCloudPairingChoiceService PairingChoice => inner as IPersonalCloudPairingChoiceService
        ?? throw new PersonalCloudK0ContractException("sync_unavailable", "Personal Cloud sync is not available in this build.");
    public Task<PersonalCloudPairingComparison?> GetWaitingPairingChoiceAsync(CancellationToken cancellationToken = default) =>
        inner is IPersonalCloudPairingChoiceService choice ? Run(() => choice.GetWaitingPairingChoiceAsync(cancellationToken))
            : Task.FromResult<PersonalCloudPairingComparison?>(null);
    public Task<int> CountEditsSincePairingAsync(CancellationToken cancellationToken = default) =>
        Run(() => PairingChoice.CountEditsSincePairingAsync(cancellationToken));
    public Task<Openza.Tasks.Core.Data.PersonalCloudPairingChoiceResult> ApplyPairingChoiceAsync(Openza.Tasks.Core.Data.PersonalCloudPairingChoice choice,
        PersonalCloudPairingCounts shown, CancellationToken cancellationToken = default) =>
        Run(() => PairingChoice.ApplyPairingChoiceAsync(choice, shown, cancellationToken));
    public Task CancelPairingAsync(CancellationToken cancellationToken = default) =>
        Run(() => PairingChoice.CancelPairingAsync(cancellationToken));
    private IPersonalCloudReplaceTasksService ReplaceTasks => inner as IPersonalCloudReplaceTasksService
        ?? throw new PersonalCloudK0ContractException("sync_unavailable", "Personal Cloud sync is not available in this build.");
    public Task<Openza.Tasks.Core.Data.PersonalCloudReplaceBlocker?> GetReplaceTasksBlockerAsync(CancellationToken cancellationToken = default) =>
        Run(() => ReplaceTasks.GetReplaceTasksBlockerAsync(cancellationToken));
    public Task<Openza.Tasks.Core.Data.PersonalCloudReplacePreview> PreviewReplaceTasksAsync(CancellationToken cancellationToken = default) =>
        Run(() => ReplaceTasks.PreviewReplaceTasksAsync(cancellationToken));
    public Task<Openza.Tasks.Core.Data.PersonalCloudReplaceResult> ReplaceTasksAsync(Openza.Tasks.Core.Data.PersonalCloudReplacePreview shown,
        Func<CancellationToken, Task> saveCopy, CancellationToken cancellationToken = default) =>
        Run(() => ReplaceTasks.ReplaceTasksAsync(shown, saveCopy, cancellationToken));
}
