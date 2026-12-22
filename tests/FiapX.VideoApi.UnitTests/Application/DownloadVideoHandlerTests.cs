using FiapX.VideoApi.Application.Videos;
using FiapX.VideoApi.Domain.Videos;
using Microsoft.Extensions.Time.Testing;

namespace FiapX.VideoApi.UnitTests.Application;

public sealed class DownloadVideoHandlerTests
{
    private static readonly Guid UserId = Guid.Parse("01936f50-0000-7000-8000-000000000042");
    private static readonly Guid VideoId = Guid.Parse("01936f5e-7f00-7aaa-8bbb-ccccdddd0001");
    private static readonly DateTimeOffset Created = new(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);
    private const string ResultKey = "results/01936f50-0000-7000-8000-000000000042/01936f5e-7f00-7aaa-8bbb-ccccdddd0001/frames.zip";

    private readonly FakeRepository _videos = new();
    private readonly FakeDownloadSigner _signer = new();
    private readonly FakeTimeProvider _time = new(Created.AddHours(1));
    private readonly Video _video = Video.CreatePendingUpload(VideoId, UserId, "Aula 01.mp4", "video/mp4", 4096, "uploads/u/v/original.mp4", Created);

    public DownloadVideoHandlerTests() => _videos.Add(_video);

    private Task<DownloadVideoResult> Download(Guid? user = null, Guid? video = null) =>
        new DownloadVideoHandler(_videos, _signer, new DownloadPolicy(), _time)
            .HandleAsync(new DownloadVideoQuery(user ?? UserId, video ?? VideoId), CancellationToken.None);

    private void Complete()
    {
        _video.MarkUploaded(Created);
        _video.Complete(12, ResultKey, 2048, Created.AddMinutes(5));
    }

    [Fact]
    public async Task A_completed_video_gets_a_5_minute_url_of_its_zip_with_a_readable_name()
    {
        Complete();

        var result = await Download();

        result.Outcome.ShouldBe(DownloadVideoOutcome.Ready);
        result.ExpiresAt.ShouldBe(_time.GetUtcNow().AddMinutes(5));
        _signer.Calls.ShouldHaveSingleItem().ShouldBe((ResultKey, "frames-Aula 01.zip", _time.GetUtcNow().AddMinutes(5)));
        result.Url.ShouldBe(_signer.Url);
    }

    [Theory]
    [InlineData(VideoStatus.PendingUpload)]
    [InlineData(VideoStatus.Uploaded)]
    [InlineData(VideoStatus.Processing)]
    [InlineData(VideoStatus.Failed)]
    [InlineData(VideoStatus.Expired)]
    public async Task Without_a_result_it_reports_the_current_status(VideoStatus status)
    {
        switch (status)
        {
            case VideoStatus.Expired:
                _video.Expire(Created);
                break;
            case VideoStatus.Uploaded:
                _video.MarkUploaded(Created);
                break;
            case VideoStatus.Processing:
                _video.MarkUploaded(Created);
                _video.StartProcessing(Created, Created);
                break;
            case VideoStatus.Failed:
                _video.MarkUploaded(Created);
                _video.Fail("INVALID_VIDEO", "inválido", Created);
                break;
        }

        var result = await Download();

        result.Outcome.ShouldBe(DownloadVideoOutcome.NotReady);
        result.Status.ShouldBe(status);
        _signer.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Another_users_video_is_not_found()
    {
        Complete();

        (await Download(user: Guid.CreateVersion7())).Outcome.ShouldBe(DownloadVideoOutcome.NotFound);
        (await Download(video: Guid.CreateVersion7())).Outcome.ShouldBe(DownloadVideoOutcome.NotFound);
        _signer.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("Aula 01.mp4", "frames-Aula 01.zip")]
    [InlineData("pitch.final.MOV", "frames-pitch.final.zip")]
    [InlineData(".mp4", "frames.zip")]
    public void Download_file_name(string original, string expected) =>
        DownloadVideoHandler.DownloadFileName(original).ShouldBe(expected);

    private sealed class FakeDownloadSigner : IDownloadUrlSigner
    {
        public Uri Url { get; } = new("https://s3.test/results/frames.zip?signed");

        public List<(string Key, string FileName, DateTimeOffset ExpiresAt)> Calls { get; } = [];

        public Uri SignDownload(string key, string downloadFileName, DateTimeOffset expiresAt)
        {
            Calls.Add((key, downloadFileName, expiresAt));
            return Url;
        }
    }
}
