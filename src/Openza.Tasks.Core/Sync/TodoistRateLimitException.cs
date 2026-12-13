using System.Net;

namespace Openza.Tasks.Core.Sync;

public sealed class TodoistRateLimitException(TimeSpan? retryAfter)
    : HttpRequestException("Todoist rate limit reached. Try again later.", null, HttpStatusCode.TooManyRequests)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}
