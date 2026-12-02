using System.Net;
using Serilog;

namespace ConfluenceSynkMD.Services;

/// <summary>
/// HTTP delegating handler providing automatic retries with exponential backoff
/// and <c>Retry-After</c> support for transient Confluence Cloud failures
/// (429 Too Many Requests, 408, 502, 503, 504).
/// </summary>
public sealed class ConfluenceRetryHandler : DelegatingHandler
{
    public const int DefaultMaxRetries = 3;
    public static readonly TimeSpan DefaultBaseDelay = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan DefaultMaxDelay = TimeSpan.FromSeconds(30);

    private readonly ILogger _logger;
    private readonly int _maxRetries;
    private readonly TimeSpan _baseDelay;
    private readonly TimeSpan _maxDelay;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;

    public ConfluenceRetryHandler(ILogger logger)
        : this(logger, DefaultMaxRetries, DefaultBaseDelay, DefaultMaxDelay, Task.Delay)
    {
    }

    internal ConfluenceRetryHandler(
        ILogger logger,
        int maxRetries,
        TimeSpan baseDelay,
        TimeSpan maxDelay,
        Func<TimeSpan, CancellationToken, Task> delayAsync)
    {
        _logger = logger.ForContext<ConfluenceRetryHandler>();
        _maxRetries = Math.Max(0, maxRetries);
        _baseDelay = baseDelay;
        _maxDelay = maxDelay;
        _delayAsync = delayAsync;
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        // Multipart stream uploads cannot be safely replayed once the stream is consumed.
        var canRetry = request.Content is not MultipartFormDataContent;
        if (canRetry && request.Content is not null)
        {
            await request.Content.LoadIntoBufferAsync(cancellationToken).ConfigureAwait(false);
        }

        for (var attempt = 0; ; attempt++)
        {
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

            if (!canRetry || attempt >= _maxRetries || !IsTransientStatusCode(response.StatusCode))
            {
                return response;
            }

            var delay = ComputeDelay(response, attempt);
            _logger.Warning(
                "Confluence HTTP {StatusCode} on {Method} {Uri}; retrying in {DelayMs}ms (attempt {Attempt}/{MaxRetries}).",
                (int)response.StatusCode,
                request.Method.Method,
                request.RequestUri,
                (int)delay.TotalMilliseconds,
                attempt + 1,
                _maxRetries);

            response.Dispose();
            await _delayAsync(delay, cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool IsTransientStatusCode(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.TooManyRequests
            or HttpStatusCode.RequestTimeout
            or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout;

    private TimeSpan ComputeDelay(HttpResponseMessage response, int attempt)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter is not null)
        {
            if (retryAfter.Delta is { } delta && delta > TimeSpan.Zero)
            {
                return delta <= _maxDelay ? delta : _maxDelay;
            }

            if (retryAfter.Date is { } date)
            {
                var wait = date - DateTimeOffset.UtcNow;
                if (wait > TimeSpan.Zero)
                {
                    return wait <= _maxDelay ? wait : _maxDelay;
                }
            }
        }

        var exponentialMs = _baseDelay.TotalMilliseconds * Math.Pow(2, attempt);
        var cappedMs = Math.Min(exponentialMs, _maxDelay.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(cappedMs);
    }
}
