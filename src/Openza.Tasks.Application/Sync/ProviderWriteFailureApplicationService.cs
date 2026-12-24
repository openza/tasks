using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.Sync;

namespace Openza.Tasks.Application.Sync;

public sealed class ProviderWriteFailureApplicationService(ITaskStore store)
{
    public async Task<IReadOnlyList<FailedProviderWrite>> ListAsync(CancellationToken cancellationToken = default)
    {
        var failed = await store.GetFailedProviderWritesAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        var titled = new List<FailedProviderWrite>(failed.Count);
        foreach (var item in failed)
        {
            var task = await store.GetTaskAsync(item.TaskId, cancellationToken).ConfigureAwait(false);
            titled.Add(item with
            {
                TaskTitle = task?.Title ?? item.ProviderTaskId,
                // Worked out now, because syncing or connecting an app changes what can be sent.
                ErrorMessage = item.IsFromRestoredBackup
                    ? await RestoredProviderWrites.DescribeAsync(store, item, cancellationToken).ConfigureAwait(false)
                    : item.ErrorMessage,
            });
        }
        return titled;
    }

    public Task<bool> DiscardAsync(string id, CancellationToken cancellationToken = default) =>
        RestoredProviderWrites.DiscardAsync(store, id, cancellationToken);

    /// <summary>Queues a change from a restored backup for the next sync. Refusal says why it was not queued.</summary>
    public async Task<(bool Found, string? Refusal)> SendAsync(string id, CancellationToken cancellationToken = default)
    {
        var write = (await store.GetFailedProviderWritesAsync(cancellationToken: cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(item => item.Id == id);
        return write is null ? (false, null)
            : (true, await RestoredProviderWrites.TryQueueAsync(store, write, cancellationToken).ConfigureAwait(false));
    }
}
