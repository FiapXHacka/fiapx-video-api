using FiapX.VideoApi.Domain.Videos;

namespace FiapX.VideoApi.UnitTests.Domain;

public sealed class VideoTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 23, 18, 0, 0, TimeSpan.Zero);
    private static readonly Guid VideoId = Guid.Parse("019ab1c0-0000-7000-8000-000000000001");
    private static readonly Guid UserId = Guid.Parse("019ab1c0-0000-7000-8000-000000000002");

    [Fact]
    public void CreatePendingUpload_ValidInput_StartsAsPendingUpload()
    {
        var video = Video.CreatePendingUpload(VideoId, UserId, "pitch.mp4", "video/mp4", 1024, "uploads/u/v/original.mp4", Now);

        video.Id.ShouldBe(VideoId);
        video.UserId.ShouldBe(UserId);
        video.OriginalFileName.ShouldBe("pitch.mp4");
        video.ContentType.ShouldBe("video/mp4");
        video.SizeBytes.ShouldBe(1024);
        video.StorageKey.ShouldBe("uploads/u/v/original.mp4");
        video.Status.ShouldBe(VideoStatus.PendingUpload);
        video.CreatedAt.ShouldBe(Now);
        video.UpdatedAt.ShouldBe(Now);
        video.Version.ShouldBe(0);
        video.FrameCount.ShouldBeNull();
        video.ResultKey.ShouldBeNull();
        video.ErrorCode.ShouldBeNull();
    }

    public static TheoryData<Guid, Guid, string, string, long, string> InvalidInputs()
    {
        var longName = new string('a', Video.MaxFileNameLength + 1);
        return new()
        {
            { Guid.Empty, UserId, "a.mp4", "video/mp4", 1, "k" },
            { VideoId, Guid.Empty, "a.mp4", "video/mp4", 1, "k" },
            { VideoId, UserId, " ", "video/mp4", 1, "k" },
            { VideoId, UserId, "a.mp4", "", 1, "k" },
            { VideoId, UserId, "a.mp4", "video/mp4", 0, "k" },
            { VideoId, UserId, "a.mp4", "video/mp4", -5, "k" },
            { VideoId, UserId, "a.mp4", "video/mp4", 1, "" },
            { VideoId, UserId, longName, "video/mp4", 1, "k" },
        };
    }

    [Theory]
    [MemberData(nameof(InvalidInputs))]
    public void CreatePendingUpload_InvalidInput_Throws(Guid id, Guid userId, string fileName, string contentType, long size, string key)
    {
        Should.Throw<ArgumentException>(() => Video.CreatePendingUpload(id, userId, fileName, contentType, size, key, Now));
    }

    [Fact]
    public void CreatePendingUpload_FileNameAtMaxLength_IsAccepted()
    {
        var name = new string('a', Video.MaxFileNameLength - 4) + ".mp4";

        var video = Video.CreatePendingUpload(VideoId, UserId, name, "video/mp4", 1, "k", Now);

        video.OriginalFileName.Length.ShouldBe(Video.MaxFileNameLength);
    }

    private static readonly DateTimeOffset Later = Now.AddMinutes(5);

    private static Video NewVideo() =>
        Video.CreatePendingUpload(VideoId, UserId, "pitch.mp4", "video/mp4", 1024, "uploads/u/v/original.mp4", Now);

    // Drives a fresh video to the given state through the allowed path.
    private static Video VideoIn(VideoStatus status)
    {
        var video = NewVideo();
        switch (status)
        {
            case VideoStatus.Uploaded:
                video.MarkUploaded(Now);
                break;
            case VideoStatus.Processing:
                video.MarkUploaded(Now);
                video.StartProcessing(Now, Now);
                break;
            case VideoStatus.Completed:
                video.MarkUploaded(Now);
                video.Complete(10, "results/u/v/frames.zip", 2048, Now);
                break;
            case VideoStatus.Failed:
                video.MarkUploaded(Now);
                video.Fail("INVALID_VIDEO", "The file is not a valid video.", Now);
                break;
            case VideoStatus.Expired:
                video.Expire(Now);
                break;
        }

        video.Status.ShouldBe(status);
        return video;
    }

    public enum Transition
    {
        MarkUploaded,
        StartProcessing,
        Complete,
        Fail,
        Expire,
    }

    private static bool Apply(Video video, Transition transition) => transition switch
    {
        Transition.MarkUploaded => video.MarkUploaded(Later),
        Transition.StartProcessing => video.StartProcessing(Later, Later),
        Transition.Complete => video.Complete(42, "results/u/v/frames.zip", 4096, Later),
        Transition.Fail => video.Fail("PROCESSING_TIMEOUT", "Processing took too long.", Later),
        Transition.Expire => video.Expire(Later),
        _ => throw new ArgumentOutOfRangeException(nameof(transition)),
    };

    // The complete transition table of docs/architecture/05-dados.md §5.1.
    private static readonly Dictionary<(VideoStatus From, Transition Transition), VideoStatus> Allowed = new()
    {
        [(VideoStatus.PendingUpload, Transition.MarkUploaded)] = VideoStatus.Uploaded,
        [(VideoStatus.PendingUpload, Transition.Expire)] = VideoStatus.Expired,
        [(VideoStatus.Uploaded, Transition.StartProcessing)] = VideoStatus.Processing,
        [(VideoStatus.Uploaded, Transition.Complete)] = VideoStatus.Completed,
        [(VideoStatus.Uploaded, Transition.Fail)] = VideoStatus.Failed,
        [(VideoStatus.Processing, Transition.StartProcessing)] = VideoStatus.Processing,
        [(VideoStatus.Processing, Transition.Complete)] = VideoStatus.Completed,
        [(VideoStatus.Processing, Transition.Fail)] = VideoStatus.Failed,
    };

    public static TheoryData<VideoStatus, Transition> AllowedTransitions()
    {
        var data = new TheoryData<VideoStatus, Transition>();
        foreach (var (from, transition) in Allowed.Keys)
        {
            data.Add(from, transition);
        }

        return data;
    }

    public static TheoryData<VideoStatus, Transition> IgnoredTransitions()
    {
        var data = new TheoryData<VideoStatus, Transition>();
        foreach (var from in Enum.GetValues<VideoStatus>())
        {
            foreach (var transition in Enum.GetValues<Transition>())
            {
                if (!Allowed.ContainsKey((from, transition)))
                {
                    data.Add(from, transition);
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(AllowedTransitions))]
    public void Transition_AllowedFromState_ChangesStatusAndReturnsTrue(VideoStatus from, Transition transition)
    {
        var video = VideoIn(from);

        Apply(video, transition).ShouldBeTrue();

        video.Status.ShouldBe(Allowed[(from, transition)]);
        video.UpdatedAt.ShouldBe(Later);
    }

    [Theory]
    [MemberData(nameof(IgnoredTransitions))]
    public void Transition_NotAllowedFromState_IsNoOpAndReturnsFalse(VideoStatus from, Transition transition)
    {
        var video = VideoIn(from);
        var before = Snapshot(video);

        Apply(video, transition).ShouldBeFalse();

        Snapshot(video).ShouldBe(before);
    }

    [Theory]
    [MemberData(nameof(AllowedTransitions))]
    public void Transition_Duplicated_SecondCallIsNoOp(VideoStatus from, Transition transition)
    {
        var video = VideoIn(from);
        Apply(video, transition).ShouldBeTrue();
        var afterFirst = Snapshot(video);

        Apply(video, transition).ShouldBeFalse();

        Snapshot(video).ShouldBe(afterFirst);
    }

    [Fact]
    public void MarkUploaded_FromPendingUpload_SetsUploadedAt()
    {
        var video = NewVideo();

        video.MarkUploaded(Later);

        video.UploadedAt.ShouldBe(Later);
        video.FinishedAt.ShouldBeNull();
    }

    [Fact]
    public void StartProcessing_FromUploaded_KeepsTheWorkerStartTime()
    {
        var video = VideoIn(VideoStatus.Uploaded);
        var startedAt = Now.AddMinutes(1);

        video.StartProcessing(startedAt, Later);

        video.ProcessingStartedAt.ShouldBe(startedAt);
        video.UpdatedAt.ShouldBe(Later);
    }

    [Fact]
    public void StartProcessing_RedeliveredWhileProcessing_RenewsTheStartTime()
    {
        var video = VideoIn(VideoStatus.Processing);
        var restartedAt = Now.AddMinutes(30);

        video.StartProcessing(restartedAt, Later).ShouldBeTrue();

        video.Status.ShouldBe(VideoStatus.Processing);
        video.ProcessingStartedAt.ShouldBe(restartedAt);
        video.UpdatedAt.ShouldBe(Later);
    }

    [Fact]
    public void StartProcessing_OlderStartArrivingLate_DoesNotMoveTheStartTimeBack()
    {
        var video = VideoIn(VideoStatus.Processing);
        var before = Snapshot(video);

        video.StartProcessing(Now.AddMinutes(-1), Later).ShouldBeFalse();

        Snapshot(video).ShouldBe(before);
    }

    [Fact]
    public void Complete_AfterProcessingTimeout_CorrectsTheStatusAndClearsTheError()
    {
        var video = VideoIn(VideoStatus.Processing);
        video.Fail(Video.ProcessingTimeoutErrorCode, "Processing took too long.", Now);

        video.Complete(42, "results/u/v/frames.zip", 4096, Later).ShouldBeTrue();

        video.Status.ShouldBe(VideoStatus.Completed);
        video.ResultKey.ShouldBe("results/u/v/frames.zip");
        video.ErrorCode.ShouldBeNull();
        video.ErrorMessage.ShouldBeNull();
        video.FinishedAt.ShouldBe(Later);
        video.UpdatedAt.ShouldBe(Later);
    }

    [Theory]
    [InlineData(Transition.MarkUploaded)]
    [InlineData(Transition.StartProcessing)]
    [InlineData(Transition.Fail)]
    [InlineData(Transition.Expire)]
    public void ProcessingTimeout_OnlyAcceptsTheLateResult(Transition transition)
    {
        var video = VideoIn(VideoStatus.Processing);
        video.Fail(Video.ProcessingTimeoutErrorCode, "Processing took too long.", Now);
        var before = Snapshot(video);

        Apply(video, transition).ShouldBeFalse();

        Snapshot(video).ShouldBe(before);
    }

    [Fact]
    public void Complete_FromProcessing_StoresTheResult()
    {
        var video = VideoIn(VideoStatus.Processing);

        video.Complete(42, "results/u/v/frames.zip", 4096, Later);

        video.FrameCount.ShouldBe(42);
        video.ResultKey.ShouldBe("results/u/v/frames.zip");
        video.ResultSizeBytes.ShouldBe(4096);
        video.FinishedAt.ShouldBe(Later);
        video.ErrorCode.ShouldBeNull();
    }

    [Fact]
    public void Complete_WithoutResultSize_IsAccepted()
    {
        var video = VideoIn(VideoStatus.Processing);

        video.Complete(42, "results/u/v/frames.zip", null, Later).ShouldBeTrue();

        video.Status.ShouldBe(VideoStatus.Completed);
        video.ResultSizeBytes.ShouldBeNull();
    }

    [Fact]
    public void Fail_FromProcessing_StoresTheError()
    {
        var video = VideoIn(VideoStatus.Processing);

        video.Fail("PROCESSING_TIMEOUT", "Processing took too long.", Later);

        video.ErrorCode.ShouldBe("PROCESSING_TIMEOUT");
        video.ErrorMessage.ShouldBe("Processing took too long.");
        video.FinishedAt.ShouldBe(Later);
        video.ResultKey.ShouldBeNull();
    }

    [Fact]
    public void Expire_FromPendingUpload_SetsFinishedAt()
    {
        var video = NewVideo();

        video.Expire(Later);

        video.FinishedAt.ShouldBe(Later);
        video.UploadedAt.ShouldBeNull();
    }

    [Fact]
    public void ProcessingStarted_ArrivingAfterProcessed_IsIgnored()
    {
        var video = VideoIn(VideoStatus.Uploaded);
        video.Complete(42, "results/u/v/frames.zip", 4096, Later);

        video.StartProcessing(Now, Later.AddSeconds(1)).ShouldBeFalse();

        video.Status.ShouldBe(VideoStatus.Completed);
        video.ProcessingStartedAt.ShouldBeNull();
    }

    [Fact]
    public void Failed_ArrivingAfterProcessed_DoesNotOverwriteTheResult()
    {
        var video = VideoIn(VideoStatus.Processing);
        video.Complete(42, "results/u/v/frames.zip", 4096, Later);

        video.Fail("PROCESSING_TIMEOUT", "Processing took too long.", Later.AddSeconds(1)).ShouldBeFalse();

        video.Status.ShouldBe(VideoStatus.Completed);
        video.ErrorCode.ShouldBeNull();
    }

    [Theory]
    [InlineData(0, "results/k", 1L)]
    [InlineData(-1, "results/k", 1L)]
    [InlineData(1, "", 1L)]
    [InlineData(1, " ", 1L)]
    [InlineData(1, "results/k", 0L)]
    [InlineData(1, "results/k", -1L)]
    public void Complete_InvalidResult_Throws(int frameCount, string resultKey, long resultSizeBytes)
    {
        var video = VideoIn(VideoStatus.Processing);

        Should.Throw<ArgumentException>(() => video.Complete(frameCount, resultKey, resultSizeBytes, Later));

        video.Status.ShouldBe(VideoStatus.Processing);
    }

    [Theory]
    [InlineData("", "message")]
    [InlineData(" ", "message")]
    [InlineData("INVALID_VIDEO", "")]
    [InlineData("INVALID_VIDEO", " ")]
    public void Fail_InvalidError_Throws(string errorCode, string errorMessage)
    {
        var video = VideoIn(VideoStatus.Processing);

        Should.Throw<ArgumentException>(() => video.Fail(errorCode, errorMessage, Later));

        video.Status.ShouldBe(VideoStatus.Processing);
    }

    [Fact]
    public void Transitions_DoNotTouchVersion_TheDbContextBumpsIt()
    {
        var video = VideoIn(VideoStatus.Processing);

        video.Complete(42, "results/u/v/frames.zip", 4096, Later);

        video.Version.ShouldBe(0);
    }

    private static object Snapshot(Video v) => (
        v.Status,
        v.UploadedAt,
        v.ProcessingStartedAt,
        v.FinishedAt,
        v.UpdatedAt,
        (v.FrameCount, v.ResultKey, v.ResultSizeBytes, v.ErrorCode, v.ErrorMessage));
}
