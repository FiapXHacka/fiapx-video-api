using FiapX.VideoApi.Application.Videos;
using FiapX.VideoApi.Domain.Videos;

namespace FiapX.VideoApi.UnitTests.Application;

public sealed class ListVideosHandlerTests
{
    private static readonly VideoListQuery Query = new(Guid.Parse("01936f50-0000-7000-8000-000000000042"), 1, 20, null);
    private static readonly VideoPage Page = new(
        [new VideoSummary(Guid.CreateVersion7(), "aula.mp4", VideoStatus.Processing, null, null, null, DateTimeOffset.UnixEpoch, null)], 1, 20, 1);

    private readonly FakeReader _reader = new();
    private readonly FakeCache _cache = new();

    private ListVideosHandler Handler => new(_reader, _cache);

    [Fact]
    public async Task A_hit_does_not_touch_the_database()
    {
        _cache.Stored[Query] = Page;

        (await Handler.HandleAsync(Query, CancellationToken.None)).ShouldBe(Page);
        _reader.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task A_miss_reads_the_database_and_fills_the_cache()
    {
        _reader.Page = Page;

        (await Handler.HandleAsync(Query, CancellationToken.None)).ShouldBe(Page);
        _reader.Calls.ShouldBe(1);
        _cache.Stored[Query].ShouldBe(Page);
    }

    [Theory]
    [InlineData(0, 20, "page")]
    [InlineData(1, 0, "pageSize")]
    [InlineData(1, 51, "pageSize")]
    public void Paging_is_validated(int page, int pageSize, string field) =>
        ListVideosHandler.Validate(page, pageSize).Keys.ShouldBe([field]);

    [Fact]
    public void Fifty_is_the_largest_page() => ListVideosHandler.Validate(1, 50).ShouldBeEmpty();

    private sealed class FakeReader : IVideoReader
    {
        public VideoPage Page { get; set; } = new([], 1, 20, 0);

        public int Calls { get; private set; }

        public Task<VideoPage> ListAsync(VideoListQuery query, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(Page);
        }

        public Task<VideoDetail?> GetAsync(Guid userId, Guid videoId, CancellationToken cancellationToken) =>
            Task.FromResult<VideoDetail?>(null);
    }

    private sealed class FakeCache : IVideoListCache
    {
        public Dictionary<VideoListQuery, VideoPage> Stored { get; } = [];

        public Task<VideoPage?> GetAsync(VideoListQuery query, CancellationToken cancellationToken) =>
            Task.FromResult(Stored.GetValueOrDefault(query));

        public Task SetAsync(VideoListQuery query, VideoPage page, CancellationToken cancellationToken)
        {
            Stored[query] = page;
            return Task.CompletedTask;
        }

        public Task InvalidateAsync(Guid userId, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
