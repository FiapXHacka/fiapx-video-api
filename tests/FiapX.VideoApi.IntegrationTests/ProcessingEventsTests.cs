using System.Text;
using FiapX.VideoApi.Application.Messaging;
using FiapX.VideoApi.Application.Videos;
using FiapX.VideoApi.Domain.Videos;
using FiapX.VideoApi.Infrastructure.Messaging;
using FiapX.VideoApi.Infrastructure.Persistence;
using FiapX.VideoApi.Infrastructure.Videos;
using FiapX.VideoApi.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Testcontainers.PostgreSql;

namespace FiapX.VideoApi.IntegrationTests;

/// <summary>
/// The worker's events through the real dispatcher (inbox claim, transaction, row lock) and the real consumers, on
/// Postgres. Acceptance of issue #5: a duplicate or late event never changes the state.
/// </summary>
public sealed class ProcessingEventsTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Start = new(2026, 12, 29, 10, 0, 0, TimeSpan.Zero);

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder(TestImages.Postgres).WithDatabase("video_db").Build();
    private readonly FakeTimeProvider _clock = new(Start);
    private ServiceProvider _services = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _postgres.StartAsync(Ct);
        var options = new DbContextOptionsBuilder<VideoDbContext>()
            .UseNpgsql(_postgres.GetConnectionString())
            .UseSnakeCaseNamingConvention()
            .Options;
        await using (var db = new VideoDbContext(options, TimeProvider.System))
        {
            await db.Database.MigrateAsync(Ct);
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddScoped(_ => new VideoDbContext(options, _clock));
        services.AddSingleton<MessageDispatcher>();
        services.AddIntegrationEventConsumer<VideoProcessingStartedData, VideoProcessingEvents>(EventTypes.VideoProcessingStarted);
        services.AddIntegrationEventConsumer<VideoProcessedData, VideoProcessingEvents>(EventTypes.VideoProcessed);
        services.AddIntegrationEventConsumer<VideoProcessingFailedData, VideoProcessingEvents>(EventTypes.VideoProcessingFailed);
        _services = services.BuildServiceProvider();
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _postgres.DisposeAsync();
    }

    [Fact]
    public async Task Started_then_processed_completes_the_video_with_the_result()
    {
        var video = await UploadedVideoAsync();

        (await DispatchAsync(Started(video, Start.AddMinutes(1)))).ShouldBe(DispatchOutcome.Handled);
        (await LoadAsync(video.Id)).Status.ShouldBe(VideoStatus.Processing);

        (await DispatchAsync(Processed(video))).ShouldBe(DispatchOutcome.Handled);

        var completed = await LoadAsync(video.Id);
        completed.Status.ShouldBe(VideoStatus.Completed);
        completed.FrameCount.ShouldBe(42);
        completed.ResultKey.ShouldBe(ResultKey(video));
        completed.ResultSizeBytes.ShouldBe(2048);
        completed.FinishedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task A_duplicate_event_is_handled_once()
    {
        var video = await UploadedVideoAsync();
        var processed = Processed(video);
        (await DispatchAsync(processed)).ShouldBe(DispatchOutcome.Handled);
        var first = await LoadAsync(video.Id);

        _clock.Advance(TimeSpan.FromMinutes(5));
        (await DispatchAsync(processed)).ShouldBe(DispatchOutcome.Duplicate);

        var after = await LoadAsync(video.Id);
        after.UpdatedAt.ShouldBe(first.UpdatedAt);
        after.FinishedAt.ShouldBe(first.FinishedAt);
    }

    [Fact]
    public async Task Late_events_do_not_move_a_finished_video_back()
    {
        var video = await UploadedVideoAsync();
        (await DispatchAsync(Processed(video))).ShouldBe(DispatchOutcome.Handled);
        var completed = await LoadAsync(video.Id);

        // Out of order: the started of this attempt, then a failure from an older attempt.
        (await DispatchAsync(Started(video, Start.AddMinutes(1)))).ShouldBe(DispatchOutcome.Handled);
        (await DispatchAsync(Failed(video, "MAX_ATTEMPTS_EXCEEDED"))).ShouldBe(DispatchOutcome.Handled);

        var after = await LoadAsync(video.Id);
        after.Status.ShouldBe(VideoStatus.Completed);
        after.ErrorCode.ShouldBeNull();
        after.UpdatedAt.ShouldBe(completed.UpdatedAt);
    }

    [Fact]
    public async Task A_failure_is_final_but_a_result_after_our_own_timeout_still_completes()
    {
        var failed = await UploadedVideoAsync();
        (await DispatchAsync(Failed(failed, "INVALID_VIDEO"))).ShouldBe(DispatchOutcome.Handled);
        (await DispatchAsync(Processed(failed))).ShouldBe(DispatchOutcome.Handled);
        var stillFailed = await LoadAsync(failed.Id);
        stillFailed.Status.ShouldBe(VideoStatus.Failed);
        stillFailed.ErrorCode.ShouldBe("INVALID_VIDEO");

        // The reconciler timed it out, its own processing-failed comes back from the queue, and then the worker finishes.
        var timedOut = await UploadedVideoAsync();
        (await DispatchAsync(Failed(timedOut, Video.ProcessingTimeoutErrorCode))).ShouldBe(DispatchOutcome.Handled);
        (await DispatchAsync(Failed(timedOut, Video.ProcessingTimeoutErrorCode))).ShouldBe(DispatchOutcome.Handled);
        (await DispatchAsync(Processed(timedOut))).ShouldBe(DispatchOutcome.Handled);
        (await LoadAsync(timedOut.Id)).Status.ShouldBe(VideoStatus.Completed);
    }

    [Fact]
    public async Task A_restarted_attempt_renews_the_processing_start()
    {
        var video = await UploadedVideoAsync();
        await DispatchAsync(Started(video, Start.AddMinutes(1)));
        await DispatchAsync(Started(video, Start.AddMinutes(30)));
        await DispatchAsync(Started(video, Start.AddMinutes(10))); // an older copy arriving late

        (await LoadAsync(video.Id)).ProcessingStartedAt.ShouldBe(Start.AddMinutes(30));
    }

    [Fact]
    public async Task Events_for_an_unknown_video_or_another_user_change_nothing()
    {
        var video = await UploadedVideoAsync();
        var stranger = Video.CreatePendingUpload(Guid.CreateVersion7(), Guid.CreateVersion7(), "x.mp4", "video/mp4", 1, "k", Start);

        (await DispatchAsync(Processed(stranger))).ShouldBe(DispatchOutcome.Handled);
        (await DispatchAsync(Envelope(EventTypes.VideoProcessed, video.Id,
            new VideoProcessedData(video.Id, Guid.CreateVersion7(), 42, 3, new StorageRef("b", ResultKey(video), 2048), 100))))
            .ShouldBe(DispatchOutcome.Handled);

        (await LoadAsync(video.Id)).Status.ShouldBe(VideoStatus.Uploaded);
    }

    [Fact]
    public async Task A_result_outside_the_video_folder_is_refused_and_left_for_a_retry()
    {
        var video = await UploadedVideoAsync();
        var message = Envelope(EventTypes.VideoProcessed, video.Id,
            new VideoProcessedData(video.Id, video.UserId, 42, 3, new StorageRef("b", $"results/{video.UserId}/{Guid.CreateVersion7()}/frames.zip", 2048), 100));

        await Should.ThrowAsync<InvalidProcessingResultException>(() => DispatchAsync(message));

        // The transaction rolled back: no inbox row, so the consumer retries and then rejects it to the DLQ.
        (await LoadAsync(video.Id)).Status.ShouldBe(VideoStatus.Uploaded);
        await using var scope = _services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<VideoDbContext>().InboxMessages.CountAsync(Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task Concurrent_copies_and_events_of_one_video_end_in_the_same_state()
    {
        var video = await UploadedVideoAsync();
        var started = Started(video, Start.AddMinutes(1));
        var processed = Processed(video);

        var outcomes = await Task.WhenAll(
            Enumerable.Range(0, 3).SelectMany(_ => new[] { DispatchAsync(started), DispatchAsync(processed) }));

        outcomes.Count(o => o == DispatchOutcome.Handled).ShouldBe(2);
        (await LoadAsync(video.Id)).Status.ShouldBe(VideoStatus.Completed);
    }

    private async Task<Video> UploadedVideoAsync()
    {
        var userId = Guid.CreateVersion7();
        var videoId = Guid.CreateVersion7();
        var video = Video.CreatePendingUpload(videoId, userId, "aula.mp4", "video/mp4", 1024,
            CreateVideoHandler.StorageKey(userId, videoId, "mp4"), Start);
        video.MarkUploaded(Start);
        await using var scope = _services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<VideoDbContext>();
        db.Videos.Add(video);
        await db.SaveChangesAsync(Ct);
        return video;
    }

    private async Task<Video> LoadAsync(Guid id)
    {
        await using var scope = _services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<VideoDbContext>().Videos.AsNoTracking().SingleAsync(v => v.Id == id, Ct);
    }

    private Task<DispatchOutcome> DispatchAsync(byte[] body) =>
        _services.GetRequiredService<MessageDispatcher>().DispatchAsync(body, Ct);

    private static string ResultKey(Video video) => $"results/{video.UserId}/{video.Id}/frames.zip";

    private static byte[] Started(Video video, DateTimeOffset startedAt) =>
        Envelope(EventTypes.VideoProcessingStarted, video.Id, new VideoProcessingStartedData(video.Id, video.UserId, 1, startedAt));

    private static byte[] Processed(Video video) =>
        Envelope(EventTypes.VideoProcessed, video.Id,
            new VideoProcessedData(video.Id, video.UserId, 42, 3, new StorageRef("fiapx-videos", ResultKey(video), 2048), 1500));

    private static byte[] Failed(Video video, string errorCode) =>
        Envelope(EventTypes.VideoProcessingFailed, video.Id,
            new VideoProcessingFailedData(video.Id, video.UserId, errorCode, "não foi possível processar o vídeo", 1));

    private static byte[] Envelope<TData>(string type, Guid subject, TData data)
        where TData : notnull =>
        Encoding.UTF8.GetBytes(OutboxMessageFactory.Create(type, subject.ToString(), data, "fiapx/video-processor", Start, null).Payload);
}
