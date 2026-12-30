using FiapX.VideoApi.Application.Videos;
using FiapX.VideoApi.Domain.Videos;
using FiapX.VideoApi.Infrastructure.Caching;

namespace FiapX.VideoApi.UnitTests.Infrastructure;

public sealed class RedisVideoListCacheTests
{
    private static readonly Guid User = Guid.Parse("01936f50-0000-7000-8000-000000000042");

    [Fact]
    public void Page_keys_carry_the_user_generation_and_every_query_parameter()
    {
        RedisVideoListCache.PageKey(new VideoListQuery(User, 2, 10, VideoStatus.Processing), 7)
            .ShouldBe("videos:user:01936f50-0000-7000-8000-000000000042:g7:page:2:size:10:status:Processing");
        RedisVideoListCache.PageKey(new VideoListQuery(User, 1, 20, null), 0)
            .ShouldBe("videos:user:01936f50-0000-7000-8000-000000000042:g0:page:1:size:20:status:all");
        RedisVideoListCache.GenerationKey(User).ShouldBe("videos:user:01936f50-0000-7000-8000-000000000042:gen");
    }
}
