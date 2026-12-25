using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Core.PersonalCloud;

public sealed partial class PersonalCloudProviderBridge
{
    /// <summary>
    /// Issue 251, step 4: takes over tasks that a removed computer added from a connected app. Only tasks whose item this
    /// computer sees in its own app right now are asked for, so a different account never takes over tasks it cannot refresh.
    /// A task the cloud has handed over is linked to its Connected item on the next run.
    /// </summary>
    private async Task TakeOverSourcesAsync(
        IReadOnlyDictionary<string, (PersonalCloudConfiguredProvider Configuration, IReadOnlyList<ProviderSourceItem> Tasks, DateTimeOffset ObservedAt)> snapshots,
        CancellationToken cancellationToken)
    {
        await store.LinkPersonalCloudTakenOverSourcesAsync(connection.InstanceId, connection.DeviceId, cancellationToken).ConfigureAwait(false);
        if (snapshots.Count == 0) return;
        IReadOnlyList<Data.PersonalCloudTakeoverCandidate> candidates;
        try { candidates = await delivery.GetTakeoverCandidatesAsync(cancellationToken).ConfigureAwait(false); }
        catch (PersonalCloudK0ContractException) { return; } // Asked again on the next sync; nothing else depends on it.
        var visible = candidates.Where(candidate => snapshots.TryGetValue(candidate.IntegrationKind, out var snapshot) &&
            snapshot.Tasks.Count(task => SafeIdentity(task) == candidate.ExternalIdHash) == 1).ToArray();
        if (visible.Length > 0)
            await store.QueuePersonalCloudSourceTakeoversAsync(connection.InstanceId, connection.DeviceId, visible, cancellationToken).ConfigureAwait(false);
    }
}
