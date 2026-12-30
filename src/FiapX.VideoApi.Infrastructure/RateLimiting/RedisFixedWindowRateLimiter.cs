using System.Diagnostics.Metrics;
using FiapX.VideoApi.Application.RateLimiting;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace FiapX.VideoApi.Infrastructure.RateLimiting;

/// <summary>
/// Fixed window in Redis, shared by every replica (ADR-0010): one counter per policy, partition and window,
/// incremented and given its expiry atomically. Redis is disposable: when it is down or slow the request is allowed
/// (fail open) and counted in <c>fiapx.rate_limit.fail_open</c>.
/// </summary>
internal sealed partial class RedisFixedWindowRateLimiter(
    IConnectionMultiplexer? redis,
    TimeProvider timeProvider,
    RateLimitMetrics metrics,
    ILogger<RedisFixedWindowRateLimiter> logger) : IRateLimiter
{
    private const string IncrementScript = """
        local count = redis.call('INCR', KEYS[1])
        if count == 1 then redis.call('PEXPIRE', KEYS[1], ARGV[1]) end
        return count
        """;

    public async Task<RateLimitDecision> AcquireAsync(FixedWindowPolicy policy, string partition, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (redis is null)
        {
            return FailOpen(policy, exception: null);
        }

        var window = Window(policy, timeProvider.GetUtcNow());
        try
        {
            // The key outlives the window by a second so a clock skew between replicas does not reset it early.
            var count = (long)await redis.GetDatabase().ScriptEvaluateAsync(
                IncrementScript,
                [new RedisKey($"ratelimit:{policy.Name}:{partition}:{window.Index}")],
                [(long)policy.Window.TotalMilliseconds + 1000]);

            if (count <= policy.PermitLimit)
            {
                return RateLimitDecision.Allow;
            }

            metrics.Rejected(policy.Name);
            return new RateLimitDecision(false, window.Remaining);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            return FailOpen(policy, ex);
        }
    }

    internal static (long Index, TimeSpan Remaining) Window(FixedWindowPolicy policy, DateTimeOffset now)
    {
        var windowMs = (long)policy.Window.TotalMilliseconds;
        var nowMs = now.ToUnixTimeMilliseconds();
        var index = nowMs / windowMs;
        return (index, TimeSpan.FromMilliseconds(((index + 1) * windowMs) - nowMs));
    }

    private RateLimitDecision FailOpen(FixedWindowPolicy policy, Exception? exception)
    {
        metrics.FailedOpen(policy.Name);
        LogFailOpen(logger, policy.Name, exception);
        return RateLimitDecision.Allow;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Rate limit {Policy} skipped: Redis is unavailable (fail open)")]
    private static partial void LogFailOpen(ILogger logger, string policy, Exception? exception);
}

/// <summary>Meter <see cref="MeterName"/>: requests refused and requests let through because Redis was unavailable.</summary>
public sealed class RateLimitMetrics : IDisposable
{
    public const string MeterName = "FiapX.VideoApi.RateLimiting";

    private readonly Meter _meter;
    private readonly Counter<long> _rejected;
    private readonly Counter<long> _failOpen;

    public RateLimitMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        _meter = meterFactory.Create(MeterName);
        _rejected = _meter.CreateCounter<long>("fiapx.rate_limit.rejected", description: "Requests refused with 429");
        _failOpen = _meter.CreateCounter<long>("fiapx.rate_limit.fail_open", description: "Requests allowed because Redis was unavailable");
    }

    internal void Rejected(string policy) => _rejected.Add(1, new KeyValuePair<string, object?>("policy", policy));

    internal void FailedOpen(string policy) => _failOpen.Add(1, new KeyValuePair<string, object?>("policy", policy));

    public void Dispose() => _meter.Dispose();
}
