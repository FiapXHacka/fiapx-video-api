using FiapX.VideoApi.Application.Messaging;
using FiapX.VideoApi.Application.Videos;
using FiapX.VideoApi.Domain.Videos;
using Microsoft.Extensions.Time.Testing;

namespace FiapX.VideoApi.UnitTests.Application;

public sealed class CompleteUploadHandlerTests
{
    private static readonly Guid UserId = Guid.Parse("01936f50-0000-7000-8000-000000000042");
    private static readonly Guid VideoId = Guid.Parse("01936f5e-7f00-7aaa-8bbb-ccccdddd0001");
    private static readonly DateTimeOffset Created = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
    private const string Key = "uploads/01936f50-0000-7000-8000-000000000042/01936f5e-7f00-7aaa-8bbb-ccccdddd0001/original.mp4";

    private readonly FakeRepository _videos = new();
    private readonly FakeObjectStore _objects = new();
    private readonly FakeOutbox _outbox = new();
    private readonly FakeTimeProvider _time = new(Created.AddMinutes(3));
    private readonly Video _video = Video.CreatePendingUpload(VideoId, UserId, "Aula 01.mp4", "video/mp4", 4096, Key, Created);

    public CompleteUploadHandlerTests() => _videos.Add(_video);

    private Task<CompleteUploadResult> Complete(Guid? user = null, Guid? video = null) =>
        new CompleteUploadHandler(_videos, _objects, _outbox, new UploadPolicy(), _time)
            .HandleAsync(new CompleteUploadCommand(user ?? UserId, video ?? VideoId), CancellationToken.None);

    [Fact]
    public async Task Marks_the_video_uploaded_and_enqueues_video_uploaded_in_the_same_save()
    {
        _objects.Objects[Key] = 4096;

        var result = await Complete();

        result.Outcome.ShouldBe(CompleteUploadOutcome.Accepted);
        result.Status.ShouldBe(VideoStatus.Uploaded);
        _video.Status.ShouldBe(VideoStatus.Uploaded);
        _video.UploadedAt.ShouldBe(_time.GetUtcNow());
        _videos.Saved.ShouldBe(1);

        var message = _outbox.Messages.ShouldHaveSingleItem();
        message.Type.ShouldBe(EventTypes.VideoUploaded);
        message.Subject.ShouldBe(VideoId.ToString());
        message.Data.ShouldBe(new VideoUploadedData(
            VideoId, UserId, "Aula 01.mp4", "video/mp4", 4096,
            new StorageRef("fiapx-videos-test", Key, 4096), new ProcessingOptions(1)));
    }

    [Fact]
    public async Task Another_users_video_is_not_found_and_untouched()
    {
        _objects.Objects[Key] = 4096;

        (await Complete(user: Guid.CreateVersion7())).Outcome.ShouldBe(CompleteUploadOutcome.NotFound);
        (await Complete(video: Guid.CreateVersion7())).Outcome.ShouldBe(CompleteUploadOutcome.NotFound);

        _video.Status.ShouldBe(VideoStatus.PendingUpload);
        _outbox.Messages.ShouldBeEmpty();
    }

    [Fact]
    public async Task Without_the_object_it_is_a_conflict_and_can_be_retried()
    {
        var missing = await Complete();

        missing.Outcome.ShouldBe(CompleteUploadOutcome.ObjectMissing);
        _video.Status.ShouldBe(VideoStatus.PendingUpload);
        _videos.Saved.ShouldBe(0);

        _objects.Objects[Key] = 4096;
        (await Complete()).Outcome.ShouldBe(CompleteUploadOutcome.Accepted);
    }

    [Theory]
    [InlineData(4095L)]
    [InlineData(4097L)]
    public async Task An_object_of_another_size_is_refused(long size)
    {
        _objects.Objects[Key] = size;

        var result = await Complete();

        result.Outcome.ShouldBe(CompleteUploadOutcome.ObjectMismatch);
        result.Detail.ShouldNotBeNullOrWhiteSpace();
        _video.Status.ShouldBe(VideoStatus.PendingUpload);
        _outbox.Messages.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_repeated_confirmation_is_accepted_without_a_second_event()
    {
        _objects.Objects[Key] = 4096;
        await Complete();

        var again = await Complete();

        again.Outcome.ShouldBe(CompleteUploadOutcome.Accepted);
        again.Status.ShouldBe(VideoStatus.Uploaded);
        _outbox.Messages.Count.ShouldBe(1);
        _videos.Saved.ShouldBe(1);
    }

    [Fact]
    public async Task A_confirmation_after_processing_started_reports_the_current_status()
    {
        _video.MarkUploaded(Created);
        _video.StartProcessing(Created.AddMinutes(1), Created.AddMinutes(1));

        var result = await Complete();

        result.Outcome.ShouldBe(CompleteUploadOutcome.Accepted);
        result.Status.ShouldBe(VideoStatus.Processing);
        _outbox.Messages.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_expired_upload_is_a_conflict()
    {
        _video.Expire(Created.AddHours(1));
        _objects.Objects[Key] = 4096;

        var result = await Complete();

        result.Outcome.ShouldBe(CompleteUploadOutcome.Expired);
        _outbox.Messages.ShouldBeEmpty();
    }

    [Fact]
    public async Task Losing_a_concurrent_confirmation_is_still_accepted()
    {
        _objects.Objects[Key] = 4096;
        _videos.ConflictOnSave = true;

        var result = await Complete();

        result.Outcome.ShouldBe(CompleteUploadOutcome.Accepted);
        result.Status.ShouldBe(VideoStatus.Uploaded);
    }
}
