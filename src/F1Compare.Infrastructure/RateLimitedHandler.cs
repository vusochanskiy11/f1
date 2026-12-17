using System.Net;
using System.Threading.RateLimiting;

namespace F1Compare.Infrastructure;

/// <summary>Keeps requests under an API's published limits and retries when it still pushes back.</summary>
public sealed class RateLimitedHandler(RateLimiter limiter, ApiLimiters limiters) : DelegatingHandler
{
    private const int Attempts = 4;
    private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(65);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            using (var lease = await limiter.AcquireAsync(1, ct))
            {
                if (!lease.IsAcquired) throw new HttpRequestException("Too many requests are already waiting.");
            }

            var response = await base.SendAsync(request, ct);
            var retryable = response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500;
            if (!retryable || attempt == Attempts) return response;

            var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(Math.Pow(2, attempt));
            if (wait > LongestWait) return response;
            response.Dispose();
            limiters.Paused?.Invoke(wait);
            await Task.Delay(wait, ct);
        }
    }
}

/// <summary>One limiter per API, shared by every handler instance.</summary>
public sealed class ApiLimiters : IDisposable
{
    /// <summary>Jolpica allows 4 requests a second and 500 an hour.</summary>
    public RateLimiter Jolpica { get; } = PerWindow(3, TimeSpan.FromSeconds(1));

    /// <summary>OpenF1 allows 3 requests a second and 30 a minute.</summary>
    public RateLimiter OpenF1 { get; } = RateLimiter.CreateChained(
        PerWindow(2, TimeSpan.FromSeconds(1)),
        PerWindow(28, TimeSpan.FromMinutes(1)));

    /// <summary>Called when an API asks for a pause, so the wait can be shown.</summary>
    public Action<TimeSpan>? Paused { get; set; }

    private static SlidingWindowRateLimiter PerWindow(int permits, TimeSpan window) => new(new()
    {
        PermitLimit = permits,
        Window = window,
        SegmentsPerWindow = 4,
        QueueLimit = 1000,
        QueueProcessingOrder = QueueProcessingOrder.OldestFirst
    });

    public void Dispose()
    {
        Jolpica.Dispose();
        OpenF1.Dispose();
    }
}
