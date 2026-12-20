using FiapX.VideoApi.Application.RateLimiting;
using FiapX.VideoApi.Infrastructure.RateLimiting;

namespace FiapX.VideoApi.UnitTests.Infrastructure;

public sealed class RateLimitWindowTests
{
    private static readonly FixedWindowPolicy PerMinute = new("create-video", 30, TimeSpan.FromMinutes(1));

    [Fact]
    public void Requests_in_the_same_minute_share_the_window_and_retry_after_counts_to_its_end()
    {
        var start = new DateTimeOffset(2026, 12, 19, 22, 0, 0, TimeSpan.Zero);

        var first = RedisFixedWindowRateLimiter.Window(PerMinute, start);
        var last = RedisFixedWindowRateLimiter.Window(PerMinute, start.AddSeconds(59.5));
        var next = RedisFixedWindowRateLimiter.Window(PerMinute, start.AddMinutes(1));

        last.Index.ShouldBe(first.Index);
        next.Index.ShouldBe(first.Index + 1);
        first.Remaining.ShouldBe(TimeSpan.FromMinutes(1));
        last.Remaining.ShouldBe(TimeSpan.FromSeconds(0.5));
    }
}
