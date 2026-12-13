using System.Net;
using Openza.Tasks.Core.Sync;

namespace Openza.Tasks.Desktop.Services;

internal sealed class TodoistFilingThrottle
{
    public const int Concurrency = 3;
    private const int MaxAttempts = 3;
    private readonly object _gate = new();
    private DateTimeOffset _retryAt;

    public async Task MoveAsync(
        ITaskProjectMoveProvider provider, string taskId, string projectId, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                while (true)
                {
                    TimeSpan delay;
                    lock (_gate)
                    {
                        delay = _retryAt - DateTimeOffset.UtcNow;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    if (delay <= TimeSpan.Zero)
                    {
                        break;
                    }

                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds, int.MaxValue)), cancellationToken).ConfigureAwait(false);
                }

                await provider.MoveTaskAsync(taskId, projectId, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (HttpRequestException exception) when (exception.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var retryAfter = (exception as TodoistRateLimitException)?.RetryAfter ?? TimeSpan.FromSeconds(attempt);
                var retryAt = DateTimeOffset.UtcNow + (retryAfter > TimeSpan.Zero ? retryAfter : TimeSpan.Zero);
                lock (_gate)
                {
                    if (retryAt > _retryAt)
                    {
                        _retryAt = retryAt;
                    }
                }

                if (attempt == MaxAttempts)
                {
                    throw;
                }
            }
        }
    }
}
