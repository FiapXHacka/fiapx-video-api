using System.Diagnostics.Metrics;
using System.Text.Json;
using FiapX.VideoApi.Application.Videos;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace FiapX.VideoApi.Infrastructure.Caching;

public sealed class CacheOptions
{
    public const string SectionName = "Cache";

    /// <summary>ADR-0010: 30 s, which also bounds how stale a page can be if an invalidation is lost.</summary>
    public TimeSpan VideoListTtl { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// List pages in Redis under a per-user generation: <c>videos:user:{userId}:gen</c> is part of every page key, and
/// invalidating means incrementing it. Old pages are never read again and expire with the TTL. Unlike deleting the keys,
/// this has no race: a request that read the database before a commit stores its page under the old generation.
/// Every Redis failure is swallowed (and counted): the list is then served from the database.
/// </summary>
internal sealed partial class RedisVideoListCache(
    IConnectionMultiplexer? redis,
    CacheOptions options,
    CacheMetrics metrics,
    ILogger<RedisVideoListCache> logger) : IVideoListCache
{
    private const string CacheName = "video-list";

    // The generation must outlive the pages; if it expires and restarts at 0, the old 0 pages expired long ago.
    private const string BumpScript = """
        local gen = redis.call('INCR', KEYS[1])
        redis.call('PEXPIRE', KEYS[1], ARGV[1])
        return gen
        """;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<VideoPage?> GetAsync(VideoListQuery query, CancellationToken cancellationToken)
    {
        if (redis is null)
        {
            metrics.Record(CacheName, "error");
            return null;
        }

        try
        {
            var db = redis.GetDatabase();
            var value = await db.StringGetAsync(PageKey(query, await GenerationAsync(db, query.UserId)));
            if (value.IsNullOrEmpty)
            {
                metrics.Record(CacheName, "miss");
                return null;
            }

            metrics.Record(CacheName, "hit");
            return JsonSerializer.Deserialize<VideoPage>((string)value!, Json);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException or JsonException)
        {
            metrics.Record(CacheName, "error");
            LogCacheError(logger, "read", ex);
            return null;
        }
    }

    public async Task SetAsync(VideoListQuery query, VideoPage page, CancellationToken cancellationToken)
    {
        if (redis is null)
        {
            return;
        }

        try
        {
            var db = redis.GetDatabase();
            await db.StringSetAsync(PageKey(query, await GenerationAsync(db, query.UserId)), JsonSerializer.Serialize(page, Json), options.VideoListTtl);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            LogCacheError(logger, "write", ex);
        }
    }

    public async Task InvalidateAsync(Guid userId, CancellationToken cancellationToken)
    {
        if (redis is null)
        {
            return;
        }

        try
        {
            await redis.GetDatabase().ScriptEvaluateAsync(
                BumpScript, [new RedisKey(GenerationKey(userId))], [(long)TimeSpan.FromHours(1).TotalMilliseconds]);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            // The pages of this user may be stale until the TTL ends (ADR-0010 accepts that window).
            LogCacheError(logger, "invalidate", ex);
        }
    }

    internal static string GenerationKey(Guid userId) => $"videos:user:{userId:D}:gen";

    internal static string PageKey(VideoListQuery query, long generation) =>
        $"videos:user:{query.UserId:D}:g{generation}:page:{query.Page}:size:{query.PageSize}:status:{(query.Status is { } s ? s.ToString() : "all")}";

    private static async Task<long> GenerationAsync(IDatabase db, Guid userId)
    {
        var value = await db.StringGetAsync(GenerationKey(userId));
        return value.IsNullOrEmpty ? 0 : (long)value;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Video list cache {Operation} failed; serving from the database")]
    private static partial void LogCacheError(ILogger logger, string operation, Exception exception);
}

/// <summary>Meter <see cref="MeterName"/>: <c>fiapx.cache.requests{cache, result=hit|miss|error}</c>.</summary>
public sealed class CacheMetrics : IDisposable
{
    public const string MeterName = "FiapX.VideoApi.Cache";

    private readonly Meter _meter;
    private readonly Counter<long> _requests;

    public CacheMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        _meter = meterFactory.Create(MeterName);
        _requests = _meter.CreateCounter<long>("fiapx.cache.requests", description: "Cache lookups by result (hit, miss, error)");
    }

    internal void Record(string cache, string result) =>
        _requests.Add(1, new KeyValuePair<string, object?>("cache", cache), new KeyValuePair<string, object?>("result", result));

    public void Dispose() => _meter.Dispose();
}
