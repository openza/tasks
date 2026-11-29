using System.Security.Cryptography;
using System.Text;
using Openza.Tasks.Application.Sync;
using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Core.Sync;

internal sealed class CliConnectedSyncProviderResolver(
    ITaskStore store,
    ICredentialStore credentials,
    Func<string, string, ISyncProvider> providerFactory) : IConnectedSyncProviderResolver
{
    private const string TodoistConnectionId = "todoist_default";

    public async Task<PersonalCloudConfiguredProvider?> ResolveAsync(string integrationId, CancellationToken cancellationToken = default)
    {
        if (!string.Equals(integrationId, IntegrationIds.Todoist, StringComparison.Ordinal)) return null;
        var integration = (await store.GetIntegrationsAsync(cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(item => string.Equals(item.Id, integrationId, StringComparison.Ordinal));
        if (integration?.IsConfigured != true || !integration.IsActive) return null;

        string? token;
        try
        {
            token = await credentials.GetAsync(ProviderCredentialKeys.TodoistToken, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        if (string.IsNullOrWhiteSpace(token)) return null;
        var accountBinding = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();
        return new PersonalCloudConfiguredProvider(providerFactory(token, TodoistConnectionId), accountBinding);
    }
}
