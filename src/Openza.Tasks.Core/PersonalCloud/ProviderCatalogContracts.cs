using System.Net.Http.Headers;
using System.Text.Json;

namespace Openza.Tasks.Core.PersonalCloud;

public sealed partial class PersonalCloudProviderDeliveryClient
{
    public async Task<bool> IsCatalogEnabledAsync(CancellationToken cancellationToken = default)
    {
        var access = await identity.IssueAccessTokenAsync(connection.ServiceOrigin, cancellationToken).ConfigureAwait(false);
        if (access.InstanceId != connection.InstanceId || access.DeviceId != connection.DeviceId)
            throw new PersonalCloudK0ContractException("unauthorized", "The provider catalog identity has changed.");
        if (!access.Capabilities.Contains("provider_bridge", StringComparer.Ordinal)) return false;
        return (await new PersonalCloudHealthClient(http).InspectAsync(connection.ServiceOrigin, cancellationToken).ConfigureAwait(false)).SupportsProviderCatalog;
    }

    /// <summary>
    /// Tasks whose connected-app link this computer may take over because their computer was removed.
    /// Empty when the cloud does not offer takeover yet or this computer has no access to connected apps.
    /// </summary>
    public async Task<IReadOnlyList<Data.PersonalCloudTakeoverCandidate>> GetTakeoverCandidatesAsync(CancellationToken cancellationToken = default)
    {
        var access = await identity.IssueAccessTokenAsync(connection.ServiceOrigin, cancellationToken).ConfigureAwait(false);
        if (access.InstanceId != connection.InstanceId || access.DeviceId != connection.DeviceId)
            throw new PersonalCloudK0ContractException("unauthorized", "The provider catalog identity has changed.");
        if (!access.Capabilities.Contains("provider_bridge", StringComparer.Ordinal) ||
            !(await new PersonalCloudHealthClient(http).InspectAsync(connection.ServiceOrigin, cancellationToken).ConfigureAwait(false)).SupportsSourceTakeover)
            return [];
        var result = new List<Data.PersonalCloudTakeoverCandidate>();
        var tasks = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        // Bounded, so a cloud that keeps returning pages cannot hold the sync.
        for (var page = 0; page < 20; page++)
        {
            var path = PersonalCloudK0Protocol.SourceTakeoverCandidatesPath + (cursor is null ? "" : "?cursor=" + Uri.EscapeDataString(cursor));
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(connection.ServiceOrigin, path));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access.AccessToken);
            using var response = await identity.SendAuthorizedAsync(http, request, connection, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                    await identity.InvalidateAccessTokenAsync(connection.ServiceOrigin, CancellationToken.None).ConfigureAwait(false);
                throw new PersonalCloudK0ContractException("sync_failed", "The bridge could not read which tasks it may take over.");
            }
            await response.Content.LoadIntoBufferAsync(2 * 1024 * 1024, cancellationToken).ConfigureAwait(false);
            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(json); var root = document.RootElement;
            PersonalCloudWorkspaceCodec.Keys(root, "protocolVersion product instanceId candidates nextCursor");
            if (root.GetProperty("protocolVersion").GetInt32() != 1 || root.GetProperty("product").GetString() != "tasks" ||
                root.GetProperty("instanceId").GetString() != connection.InstanceId) throw PersonalCloudWorkspaceCodec.Invalid();
            var candidates = root.GetProperty("candidates");
            if (candidates.ValueKind != JsonValueKind.Array || candidates.GetArrayLength() > 500) throw PersonalCloudWorkspaceCodec.Invalid();
            foreach (var candidate in candidates.EnumerateArray())
            {
                PersonalCloudWorkspaceCodec.Keys(candidate, "taskId integrationKind externalIdHash");
                var taskId = PersonalCloudWorkspaceCodec.Text(candidate, "taskId");
                var kind = PersonalCloudWorkspaceCodec.Text(candidate, "integrationKind");
                var hash = PersonalCloudWorkspaceCodec.Text(candidate, "externalIdHash");
                if (taskId is null || kind is null || hash is null) throw PersonalCloudWorkspaceCodec.Invalid();
                PersonalCloudK0Codec.ValidateIdentifier(taskId, "taskId");
                if (kind.Length is < 1 or > 64 || hash.Length != 64 || hash.Any(c => !char.IsAsciiHexDigit(c) || char.IsUpper(c)) || !tasks.Add(taskId))
                    throw PersonalCloudWorkspaceCodec.Invalid();
                result.Add(new(taskId, kind, hash));
            }
            var next = root.GetProperty("nextCursor");
            if (next.ValueKind == JsonValueKind.Null) return result;
            if (next.ValueKind != JsonValueKind.String || next.GetString() is not { Length: > 0 } value || value == cursor) throw PersonalCloudWorkspaceCodec.Invalid();
            cursor = value;
        }
        return result;
    }

    public async Task<IReadOnlyList<JsonElement>> GetOwnedIntentsAsync(CancellationToken cancellationToken = default)
    {
        var access = await identity.IssueAccessTokenAsync(connection.ServiceOrigin, cancellationToken).ConfigureAwait(false);
        if (access.InstanceId != connection.InstanceId || access.DeviceId != connection.DeviceId || !access.Capabilities.Contains("provider_bridge", StringComparer.Ordinal))
            throw new PersonalCloudK0ContractException("unauthorized", "Provider catalog intents require this owning bridge.");
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(connection.ServiceOrigin, "/v1/provider/intents"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access.AccessToken);
        using var response = await identity.SendAuthorizedAsync(http, request, connection, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                await identity.InvalidateAccessTokenAsync(connection.ServiceOrigin, CancellationToken.None).ConfigureAwait(false);
            throw new PersonalCloudK0ContractException("sync_failed", "The bridge could not read its intents. Pending actions are preserved.");
        }
        await response.Content.LoadIntoBufferAsync(2 * 1024 * 1024, cancellationToken).ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        _ = PersonalCloudK0Codec.Canonicalize(json);
        using var document = JsonDocument.Parse(json); var root = document.RootElement;
        PersonalCloudWorkspaceCodec.Keys(root, "protocolVersion product instanceId serverReadAt intents");
        if (root.GetProperty("protocolVersion").GetInt32() != 1 || root.GetProperty("product").GetString() != "tasks" || root.GetProperty("instanceId").GetString() != connection.InstanceId) throw PersonalCloudWorkspaceCodec.Invalid();
        PersonalCloudK0Codec.ValidateTimestamp(PersonalCloudWorkspaceCodec.Text(root, "serverReadAt")!, "serverReadAt");
        var intents = root.GetProperty("intents");
        if (intents.ValueKind != JsonValueKind.Array || intents.GetArrayLength() > 100) throw PersonalCloudWorkspaceCodec.Invalid();
        var result = new List<JsonElement>(); var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var intent in intents.EnumerateArray())
        {
            PersonalCloudWorkspaceCodec.ValidateRecord("intents", intent);
            if (PersonalCloudWorkspaceCodec.Text(intent, "bridgeDeviceId") != connection.DeviceId ||
                PersonalCloudWorkspaceCodec.Text(intent, "state") is not ("pending_desktop" or "started" or "uncertain") ||
                !ids.Add(PersonalCloudWorkspaceCodec.Text(intent, "id")!)) throw PersonalCloudWorkspaceCodec.Invalid();
            result.Add(intent.Clone());
        }
        return result;
    }
}
