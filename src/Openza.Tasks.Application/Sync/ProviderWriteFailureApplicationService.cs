using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;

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
            titled.Add(item with { TaskTitle = task?.Title ?? item.ProviderTaskId });
        }
        return titled;
    }

    public Task<bool> DiscardAsync(string id, CancellationToken cancellationToken = default) =>
        store.DiscardFailedProviderWriteAsync(id, cancellationToken);
}
