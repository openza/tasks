using System.Text.Json;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Core.Sync;

/// <summary>Asks a connected app about linked tasks that its snapshot does not contain.</summary>
internal static class ProviderTaskLookups
{
    /// <summary>
    /// To another account a task looks deleted. "Gone" is therefore kept only when the connected account is the one that
    /// the task came from, and tasks known to belong to another account are not asked about.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, ProviderTaskState>> LookUpAsync(ITaskLookupProvider provider, ProviderSnapshot snapshot,
        IReadOnlyList<ProviderSourceItem> items, CancellationToken cancellationToken)
    {
        var asked = items.Where(item => IsConnectedAccount(item, snapshot) != false)
            // A restore clears when the task was last seen. It was there when it was first seen.
            .Select(item => new ProviderTaskLookup(item.ExternalId, item.LastSeenAt > DateTimeOffset.UnixEpoch ? item.LastSeenAt : item.FirstSeenAt)).ToArray();
        if (asked.Length == 0) return new Dictionary<string, ProviderTaskState>();
        var states = await provider.LookUpTasksAsync(asked, cancellationToken).ConfigureAwait(false);
        var owned = items.Where(item => IsConnectedAccount(item, snapshot) == true).Select(item => item.ExternalId).ToHashSet(StringComparer.Ordinal);
        return states.ToDictionary(state => state.Key,
            state => state.Value == ProviderTaskState.Gone && !owned.Contains(state.Key) ? ProviderTaskState.Unknown : state.Value, StringComparer.Ordinal);
    }

    /// <returns>Null when nobody can say which account the task came from.</returns>
    public static bool? IsConnectedAccount(ProviderSourceItem item, ProviderSnapshot snapshot)
    {
        if (snapshot.Account is null) return null;
        if (item.SourceAccount is { } account) return account == snapshot.Account;
        // Recorded before accounts were stored. Only the owner sees a project that is not shared.
        return snapshot.Projects.Any(project => project.Id == item.SourceProjectId && IsPrivate(project)) ? true : null;
    }

    private static bool IsPrivate(ProjectItem project)
    {
        if (project.ProviderMetadataJson is not { } json) return false;
        using var document = JsonDocument.Parse(json);
        return document.RootElement.TryGetProperty("is_shared", out var shared) && shared.ValueKind == JsonValueKind.False &&
            (!document.RootElement.TryGetProperty("workspace_id", out var workspace) || workspace.ValueKind == JsonValueKind.Null);
    }
}
