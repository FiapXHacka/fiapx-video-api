using FiapX.VideoApi.Application.Messaging;
using FiapX.VideoApi.Application.Videos;
using FiapX.VideoApi.Domain.Videos;

namespace FiapX.VideoApi.UnitTests.Application;

public sealed class VideoReconciliationTests
{
    private static readonly DateTimeOffset Created = new(2026, 12, 27, 10, 0, 0, TimeSpan.Zero);
    private static readonly ReconciliationPolicy Policy = new();

    private static Video PendingUpload() => Video.CreatePendingUpload(
        Guid.CreateVersion7(), Guid.CreateVersion7(), "aula.mp4", "video/mp4", 1024, "uploads/u/v/original.mp4", Created);

    private static Video Uploaded(DateTimeOffset at)
    {
        var video = PendingUpload();
        video.MarkUploaded(at);
        return video;
    }

    private static Video Processing(DateTimeOffset startedAt)
    {
        var video = Uploaded(Created.AddMinutes(1));
        video.StartProcessing(startedAt, startedAt);
        return video;
    }

    [Fact]
    public void A_pending_upload_older_than_one_hour_expires_without_an_event()
    {
        var video = PendingUpload();
        var outbox = new FakeOutbox();

        VideoReconciliation.Reconcile(video, Policy, Created.AddHours(1), outbox).ShouldBe(ReconcileOutcome.Expired);

        video.Status.ShouldBe(VideoStatus.Expired);
        outbox.Messages.ShouldBeEmpty();
    }

    [Fact]
    public void A_pending_upload_within_the_hour_is_left_alone()
    {
        var video = PendingUpload();

        VideoReconciliation.Reconcile(video, Policy, Created.AddMinutes(59), new FakeOutbox()).ShouldBe(ReconcileOutcome.None);

        video.Status.ShouldBe(VideoStatus.PendingUpload);
    }

    [Fact]
    public void A_video_in_the_queue_for_six_hours_fails_with_processing_timeout_and_enqueues_the_event()
    {
        var uploadedAt = Created.AddMinutes(5);
        var video = Uploaded(uploadedAt);
        var outbox = new FakeOutbox();
        var now = uploadedAt.AddHours(6);

        VideoReconciliation.Reconcile(video, Policy, now, outbox).ShouldBe(ReconcileOutcome.TimedOut);

        video.Status.ShouldBe(VideoStatus.Failed);
        video.ErrorCode.ShouldBe(Video.ProcessingTimeoutErrorCode);
        video.ErrorMessage.ShouldBe(VideoReconciliation.TimeoutMessage);
        video.FinishedAt.ShouldBe(now);
        var (type, subject, data) = outbox.Messages.ShouldHaveSingleItem();
        type.ShouldBe(EventTypes.VideoProcessingFailed);
        subject.ShouldBe(video.Id.ToString());
        data.ShouldBe(new VideoProcessingFailedData(
            video.Id, video.UserId, "PROCESSING_TIMEOUT", VideoReconciliation.TimeoutMessage, null));
    }

    [Fact]
    public void A_video_in_the_queue_during_a_peak_is_not_a_failure()
    {
        var uploadedAt = Created.AddMinutes(5);
        var video = Uploaded(uploadedAt);

        // Counted from the upload, not from the creation: 6 h after creating it, the video was queued 5 min later.
        VideoReconciliation.Reconcile(video, Policy, Created.AddHours(6), new FakeOutbox()).ShouldBe(ReconcileOutcome.None);

        video.Status.ShouldBe(VideoStatus.Uploaded);
    }

    [Fact]
    public void Processing_times_out_45_minutes_after_the_last_start()
    {
        var startedAt = Created.AddMinutes(10);
        var video = Processing(startedAt);
        var outbox = new FakeOutbox();

        VideoReconciliation.Reconcile(video, Policy, startedAt.AddMinutes(44), outbox).ShouldBe(ReconcileOutcome.None);
        VideoReconciliation.Reconcile(video, Policy, startedAt.AddMinutes(45), outbox).ShouldBe(ReconcileOutcome.TimedOut);

        video.Status.ShouldBe(VideoStatus.Failed);
        outbox.Messages.ShouldHaveSingleItem();
    }

    [Fact]
    public void A_redelivery_renews_the_processing_deadline()
    {
        var firstStart = Created.AddMinutes(10);
        var video = Processing(firstStart);
        var restart = firstStart.AddMinutes(30);
        video.StartProcessing(restart, restart);

        // 50 min after the first start, but only 20 after the redelivery: still on time.
        VideoReconciliation.Reconcile(video, Policy, firstStart.AddMinutes(50), new FakeOutbox()).ShouldBe(ReconcileOutcome.None);

        video.Status.ShouldBe(VideoStatus.Processing);
    }

    [Fact]
    public void A_late_result_still_completes_a_timed_out_video()
    {
        var video = Processing(Created.AddMinutes(10));
        VideoReconciliation.Reconcile(video, Policy, Created.AddHours(2), new FakeOutbox());

        video.Complete(120, "results/u/v/frames.zip", 2048, Created.AddHours(3)).ShouldBeTrue();

        video.Status.ShouldBe(VideoStatus.Completed);
        video.ErrorCode.ShouldBeNull();
    }

    [Theory]
    [InlineData(VideoStatus.Completed)]
    [InlineData(VideoStatus.Failed)]
    [InlineData(VideoStatus.Expired)]
    public void Closed_videos_are_never_touched(VideoStatus status)
    {
        var video = Uploaded(Created.AddMinutes(1));
        switch (status)
        {
            case VideoStatus.Completed:
                video.Complete(1, "results/u/v/frames.zip", 10, Created.AddMinutes(2));
                break;
            case VideoStatus.Failed:
                video.Fail("INVALID_VIDEO", "arquivo inválido", Created.AddMinutes(2));
                break;
            default:
                video = PendingUpload();
                video.Expire(Created.AddHours(1));
                break;
        }

        var outbox = new FakeOutbox();

        VideoReconciliation.Reconcile(video, Policy, Created.AddDays(30), outbox).ShouldBe(ReconcileOutcome.None);

        video.Status.ShouldBe(status);
        outbox.Messages.ShouldBeEmpty();
    }
}
