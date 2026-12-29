using FiapX.VideoApi.Application.Videos;
using FiapX.VideoApi.Domain.Videos;
using Microsoft.Extensions.Time.Testing;

namespace FiapX.VideoApi.UnitTests.Application;

public sealed class CreateVideoHandlerTests
{
    private static readonly Guid UserId = Guid.Parse("01936f50-0000-7000-8000-000000000042");
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 22, 0, 0, TimeSpan.Zero);

    private readonly FakeRepository _videos = new();
    private readonly FakeSigner _signer = new();
    private readonly FakeTimeProvider _time = new(Now);

    private CreateVideoHandler Handler(UploadPolicy? policy = null) => new(_videos, _signer, policy ?? new UploadPolicy(), _time);

    private Task<CreateVideoResult> Create(string? fileName = "aula.mp4", string? contentType = "video/mp4", long? size = 1024) =>
        Handler().HandleAsync(new CreateVideoCommand(UserId, fileName, contentType, size), CancellationToken.None);

    [Fact]
    public async Task Creates_a_pending_upload_with_a_deterministic_key_and_signs_it()
    {
        var result = await Create(fileName: "  Minha Aula.MKV ", contentType: "Video/X-Matroska", size: 2048);

        result.IsValid.ShouldBeTrue();
        var video = _videos.Added.ShouldHaveSingleItem();
        video.Id.ShouldBe(result.Video!.VideoId);
        video.Status.ShouldBe(VideoStatus.PendingUpload);
        video.OriginalFileName.ShouldBe("Minha Aula.MKV");
        video.ContentType.ShouldBe("video/x-matroska");
        video.StorageKey.ShouldBe($"uploads/{UserId}/{video.Id}/original.mkv");
        video.CreatedAt.ShouldBe(Now);
        _videos.Saved.ShouldBe(1);

        result.Video.ExpiresAt.ShouldBe(Now.AddMinutes(15));
        _signer.Calls.ShouldHaveSingleItem().ShouldBe((video.StorageKey, "video/x-matroska", 2048L, Now.AddMinutes(15)));
    }

    [Theory]
    [InlineData("aula.mp4")]
    [InlineData("aula.avi")]
    [InlineData("aula.mov")]
    [InlineData("aula.mkv")]
    [InlineData("AULA.MOV")]
    public async Task Accepts_the_supported_extensions(string fileName) =>
        (await Create(fileName: fileName)).IsValid.ShouldBeTrue();

    [Theory]
    [InlineData(null, "fileName")]
    [InlineData("   ", "fileName")]
    [InlineData("aula", "fileName")]
    [InlineData("aula.webm", "fileName")]
    [InlineData("aula.mp4.exe", "fileName")]
    [InlineData("pasta/aula.mp4", "fileName")]
    [InlineData("pasta\\aula.mp4", "fileName")]
    [InlineData("aula\n.mp4", "fileName")]
    public async Task Refuses_invalid_file_names(string? fileName, string field) =>
        await AssertRefused(await Create(fileName: fileName), field);

    [Fact]
    public async Task Refuses_a_file_name_longer_than_the_column() =>
        await AssertRefused(await Create(fileName: new string('a', Video.MaxFileNameLength - 3) + ".mp4"), "fileName");

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("application/octet-stream")]
    [InlineData("video")]
    [InlineData("video/mp4; charset=utf-8")]
    [InlineData("video/mp4\r\nx-amz-acl: public-read")]
    public async Task Refuses_a_non_video_content_type(string? contentType) =>
        await AssertRefused(await Create(contentType: contentType), "contentType");

    [Theory]
    [InlineData(null)]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(500L * 1024 * 1024 + 1)]
    public async Task Refuses_an_invalid_size(long? size) =>
        await AssertRefused(await Create(size: size), "sizeBytes");

    [Fact]
    public async Task The_size_limit_is_inclusive_and_configurable()
    {
        (await Create(size: 500L * 1024 * 1024)).IsValid.ShouldBeTrue();

        var small = await Handler(new UploadPolicy { MaxSizeBytes = 100 })
            .HandleAsync(new CreateVideoCommand(UserId, "aula.mp4", "video/mp4", 101), CancellationToken.None);
        small.Errors.Keys.ShouldBe(["sizeBytes"]);
    }

    [Fact]
    public async Task Reports_every_invalid_field_at_once()
    {
        var result = await Create(fileName: "aula.txt", contentType: "text/plain", size: 0);

        result.Errors.Keys.Order(StringComparer.Ordinal).ShouldBe(["contentType", "fileName", "sizeBytes"]);
    }

    private async Task AssertRefused(CreateVideoResult result, string field)
    {
        result.IsValid.ShouldBeFalse();
        result.Errors.Keys.ShouldContain(field);
        result.Errors[field].ShouldNotBeEmpty();
        _videos.Added.ShouldBeEmpty();
        _videos.Saved.ShouldBe(0);
        _signer.Calls.ShouldBeEmpty();
        await Task.CompletedTask;
    }

    private sealed class FakeRepository : IVideoRepository
    {
        public List<Video> Added { get; } = [];

        public int Saved { get; private set; }

        public void Add(Video video) => Added.Add(video);

        public Task SaveChangesAsync(CancellationToken cancellationToken)
        {
            Saved++;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeSigner : IUploadUrlSigner
    {
        public List<(string Key, string ContentType, long Size, DateTimeOffset ExpiresAt)> Calls { get; } = [];

        public Uri SignUpload(string key, string contentType, long sizeBytes, DateTimeOffset expiresAt)
        {
            Calls.Add((key, contentType, sizeBytes, expiresAt));
            return new Uri($"https://s3.test/{key}?signed");
        }
    }
}
