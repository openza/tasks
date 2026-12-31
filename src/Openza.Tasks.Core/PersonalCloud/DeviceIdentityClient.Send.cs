using System.Net;
using System.Net.Http.Headers;

namespace Openza.Tasks.Core.PersonalCloud;

public sealed partial class PersonalCloudDeviceIdentityClient
{
    /// <summary>
    /// Sends a signed-in request. Access lasts only minutes and a sync can take longer, so the current token is put on
    /// every request, and a refusal is believed only after a fresh token was refused too.
    /// </summary>
    internal async Task<HttpResponseMessage> SendAuthorizedAsync(HttpClient sender, HttpRequestMessage request,
        PersonalCloudConnectionProfile connection, CancellationToken cancellationToken)
    {
        var content = request.Content is null ? null
            : await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        var response = await SendOnceAsync().ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Unauthorized) return response;
        response.Dispose();
        await InvalidateAccessTokenAsync(connection.ServiceOrigin, CancellationToken.None).ConfigureAwait(false);
        return await SendOnceAsync().ConfigureAwait(false);

        async Task<HttpResponseMessage> SendOnceAsync()
        {
            var access = await IssueAccessTokenAsync(connection.ServiceOrigin, cancellationToken).ConfigureAwait(false);
            if (access.InstanceId != connection.InstanceId || access.DeviceId != connection.DeviceId)
                throw new PersonalCloudK0ContractException("unauthorized",
                    "The paired desktop identity does not match the saved Personal Cloud connection.");
            // A request can be sent only once, so each attempt is a copy.
            using var attempt = new HttpRequestMessage(request.Method, request.RequestUri) { Version = request.Version };
            foreach (var header in request.Headers) attempt.Headers.TryAddWithoutValidation(header.Key, header.Value);
            foreach (var option in request.Options) ((IDictionary<string, object?>)attempt.Options)[option.Key] = option.Value;
            attempt.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access.AccessToken);
            if (content is not null)
            {
                attempt.Content = new ByteArrayContent(content);
                foreach (var header in request.Content!.Headers) attempt.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            return await PersonalCloudDispatchHttp.SendAsync(sender, attempt, cancellationToken).ConfigureAwait(false);
        }
    }
}
