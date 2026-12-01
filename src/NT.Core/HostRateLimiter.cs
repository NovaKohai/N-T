using System.Collections.Concurrent;
using System.Globalization;
using System.Net;

namespace NT.Core;

/// <summary>
/// Thrown when an HTTP 429 or 503 response specifies a Retry-After delay exceeding the 5-minute cap,
/// causing the download to be paused cleanly instead of frozen.
/// </summary>
public sealed class RateLimitExceededException : Exception
{
    public TimeSpan Delay { get; }

    public RateLimitExceededException(TimeSpan delay, string message) : base(message)
    {
        Delay = delay;
    }
}

/// <summary>
/// Result of evaluating an HTTP 429 / 503 rate-limit response.
/// </summary>
public readonly record struct RateLimitDecision(
    bool ExceededCap,
    TimeSpan RawDelay,
    TimeSpan JitteredDelay,
    int AllowedConcurrency);

/// <summary>
/// Coordinates backoff, Retry-After parsing, concurrency reduction, and jitter across hosts.
/// </summary>
public sealed class HostRateLimiter
{
    public static readonly TimeSpan MaxBackoffCap = TimeSpan.FromMinutes(5);

    private sealed class HostState
    {
        public readonly object Sync = new();
        public DateTimeOffset BackoffUntil = DateTimeOffset.MinValue;
        public int ConsecutiveHits = 0;
        public int MaxConcurrency = int.MaxValue;
        public int ExplicitMaxConcurrency = int.MaxValue;
    }

    private readonly ConcurrentDictionary<string, HostState> _hosts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Parses the Retry-After header as integer seconds or HTTP-Date.
    /// Returns null if the header is missing, malformed, or references a past date.
    /// </summary>
    public static TimeSpan? ParseRetryAfter(HttpResponseMessage? response, DateTimeOffset? now = null)
    {
        if (response == null) return null;
        var current = now ?? DateTimeOffset.UtcNow;

        // 1. Try strongly typed response.Headers.RetryAfter
        if (response.Headers.RetryAfter is { } retryAfter)
        {
            if (retryAfter.Delta.HasValue && retryAfter.Delta.Value > TimeSpan.Zero)
            {
                return retryAfter.Delta.Value;
            }
            if (retryAfter.Date.HasValue)
            {
                var diff = retryAfter.Date.Value - current;
                if (diff > TimeSpan.Zero) return diff;
                return null; // Past date -> invalid, trigger fallback
            }
        }

        // 2. Try raw header values if typed header wasn't populated
        if (response.Headers.TryGetValues("Retry-After", out var values))
        {
            var raw = values.FirstOrDefault()?.Trim();
            if (!string.IsNullOrEmpty(raw))
            {
                if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int seconds))
                {
                    if (seconds > 0) return TimeSpan.FromSeconds(seconds);
                    return null;
                }
                if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
                {
                    var diff = date - current;
                    if (diff > TimeSpan.Zero) return diff;
                    return null;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Applies random jitter of ±15% to a base delay.
    /// </summary>
    public static TimeSpan ApplyJitter(TimeSpan delay, double? randomFraction = null)
    {
        if (delay <= TimeSpan.Zero) return TimeSpan.Zero;
        // Jitter factor between 0.85 and 1.15 (±15%)
        double factor = randomFraction.HasValue
            ? 0.85 + (randomFraction.Value * 0.30)
            : 0.85 + (Random.Shared.NextDouble() * 0.30);

        var ms = Math.Max(50, delay.TotalMilliseconds * factor);
        return TimeSpan.FromMilliseconds(ms);
    }

    /// <summary>
    /// Computes exponential backoff for a given consecutive attempt count.
    /// </summary>
    public static TimeSpan ComputeExponentialBackoff(int attempt)
    {
        int cappedAttempt = Math.Min(6, Math.Max(0, attempt));
        double seconds = Math.Min(60, Math.Pow(2, cappedAttempt + 1));
        return TimeSpan.FromSeconds(seconds);
    }

    /// <summary>
    /// Normalizes a URL to its host key.
    /// </summary>
    public static string GetHostKey(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return uri.Host.ToLowerInvariant();
        }
        return url.Trim().ToLowerInvariant();
    }

    /// <summary>
    /// Records a 429 or 503 response for a host, calculates backoff with Retry-After or exponential fallback,
    /// checks the 5-minute cap, applies ±15% jitter, and reduces allowed concurrency to 1.
    /// </summary>
    public RateLimitDecision RecordHit(string host, HttpResponseMessage? response, int attempt = 0, DateTimeOffset? now = null)
    {
        var key = GetHostKey(host);
        var current = now ?? DateTimeOffset.UtcNow;
        var state = _hosts.GetOrAdd(key, _ => new HostState());

        lock (state.Sync)
        {
            state.ConsecutiveHits++;
            var parsed = ParseRetryAfter(response, current);
            var rawDelay = parsed ?? ComputeExponentialBackoff(attempt > 0 ? attempt : state.ConsecutiveHits - 1);

            if (rawDelay > MaxBackoffCap)
            {
                return new RateLimitDecision(
                    ExceededCap: true,
                    RawDelay: rawDelay,
                    JitteredDelay: rawDelay,
                    AllowedConcurrency: 1);
            }

            var jitteredDelay = ApplyJitter(rawDelay);
            state.BackoffUntil = current + jitteredDelay;
            state.MaxConcurrency = 1; // Coordinate host: reduce concurrent connections

            return new RateLimitDecision(
                ExceededCap: false,
                RawDelay: rawDelay,
                JitteredDelay: jitteredDelay,
                AllowedConcurrency: 1);
        }
    }

    /// <summary>
    /// Records a successful HTTP request, resetting consecutive hits and restoring concurrency.
    /// </summary>
    public void RecordSuccess(string host)
    {
        var key = GetHostKey(host);
        if (_hosts.TryGetValue(key, out var state))
        {
            lock (state.Sync)
            {
                state.ConsecutiveHits = 0;
                state.MaxConcurrency = int.MaxValue;
                state.BackoffUntil = DateTimeOffset.MinValue;
            }
        }
    }

    /// <summary>
    /// Returns the remaining wait duration for a host, or TimeSpan.Zero if clear.
    /// </summary>
    public TimeSpan GetRemainingWait(string host, DateTimeOffset? now = null)
    {
        var key = GetHostKey(host);
        if (_hosts.TryGetValue(key, out var state))
        {
            lock (state.Sync)
            {
                var current = now ?? DateTimeOffset.UtcNow;
                var remaining = state.BackoffUntil - current;
                return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
            }
        }
        return TimeSpan.Zero;
    }

    public void SetHostMaxConcurrency(string host, int maxConcurrency)
    {
        if (maxConcurrency < 1) throw new ArgumentOutOfRangeException(nameof(maxConcurrency));
        var key = GetHostKey(host);
        if (string.IsNullOrEmpty(key)) return;
        var state = _hosts.GetOrAdd(key, _ => new HostState());
        lock (state.Sync)
        {
            state.ExplicitMaxConcurrency = maxConcurrency;
        }
    }

    public DateTimeOffset? GetBackoffUntil(string host, DateTimeOffset? now = null)
    {
        var key = GetHostKey(host);
        if (_hosts.TryGetValue(key, out var state))
        {
            lock (state.Sync)
            {
                var current = now ?? DateTimeOffset.UtcNow;
                if (state.BackoffUntil > current) return state.BackoffUntil;
            }
        }
        return null;
    }

    /// <summary>
    /// Returns the allowed connection concurrency for this host (1 when throttled, otherwise defaultLimit).
    /// </summary>
    public int GetAllowedConcurrency(string host, int defaultLimit)
    {
        var key = GetHostKey(host);
        if (_hosts.TryGetValue(key, out var state))
        {
            lock (state.Sync)
            {
                int explicitCap = Math.Min(defaultLimit, state.ExplicitMaxConcurrency);
                if (DateTimeOffset.UtcNow < state.BackoffUntil || state.MaxConcurrency == 1)
                {
                    return Math.Min(1, explicitCap);
                }
                return Math.Max(1, explicitCap);
            }
        }
        return defaultLimit;
    }

    /// <summary>
    /// Awaits any active host backoff using the passed CancellationToken for immediate responsiveness.
    /// </summary>
    public async Task WaitIfNeededAsync(string host, CancellationToken token)
    {
        var wait = GetRemainingWait(host);
        if (wait > TimeSpan.Zero)
        {
            await Task.Delay(wait, token).ConfigureAwait(false);
        }
    }
}
