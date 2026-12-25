namespace Openza.Tasks.Core.PersonalCloud;

public sealed partial class PersonalCloudSyncClient
{
    /// <summary>
    /// Downloads the cloud's whole copy into staging and returns its transfer, for "Replace this computer's
    /// tasks". Nothing here changes; the caller applies or discards it. Needs a Personal Cloud with paged downloads.
    /// </summary>
    internal async Task<string> StageWorkspaceBaselineAsync(CancellationToken cancellationToken)
    {
        await DiscoverCapabilitiesAsync(cancellationToken, prepareWaitingChanges: false).ConfigureAwait(false);
        if (!_supportsWorkspace || !_supportsWorkspacePaging)
            throw new PersonalCloudK0ContractException("upgrade_required", "Update your Personal Cloud first, then try again.");
        var access = await identity.IssueAccessTokenAsync(connection.ServiceOrigin, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(access.InstanceId, connection.InstanceId, StringComparison.Ordinal) ||
            !string.Equals(access.DeviceId, connection.DeviceId, StringComparison.Ordinal))
            throw new PersonalCloudK0ContractException("unauthorized", "The paired desktop identity does not match the saved Personal Cloud connection.");
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var transfer = await store.BeginPersonalCloudWorkspaceBootstrapAsync(connection.InstanceId, connection.DeviceId, cancellationToken).ConfigureAwait(false);
            var kept = false;
            try
            {
                string? cursor = null;
                do
                {
                    var path = "/sync/bootstrap?workspace=1&paged=1" + (_supportsLabelSpaces ? "&labelSpaces=1" : "") + (_supportsTaskTrash ? "&taskTrash=1" : "") + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
                    using var request = CreateAuthorizedRequest(HttpMethod.Get, path, access.AccessToken);
                    var json = await SendForJsonAsync(request, cancellationToken).ConfigureAwait(false);
                    cursor = await store.StagePersonalCloudWorkspaceBootstrapPageAsync(transfer, cursor, json, cancellationToken).ConfigureAwait(false);
                } while (cursor is not null);
                kept = true;
                return transfer;
            }
            catch (PersonalCloudK0ContractException error) when (error.Code == "bootstrap_changed")
            {
                // The cloud changed during the download: start again from the first page.
            }
            finally
            {
                if (!kept) await store.DiscardPersonalCloudWorkspaceBootstrapAsync(transfer, CancellationToken.None).ConfigureAwait(false);
            }
        }
        throw new PersonalCloudK0ContractException("bootstrap_changed", "Personal Cloud kept changing during the download. Try again.");
    }
}
