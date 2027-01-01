using FiapX.VideoApi.Application.Messaging;
using FiapX.VideoApi.Domain.Videos;
using FiapX.VideoApi.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace FiapX.VideoApi.Infrastructure.Videos;

/// <summary>
/// Applies the video-processor events to the video, which video-api owns (docs/architecture/04-mensageria.md). Each
/// consumer runs in the dispatcher's transaction, after the inbox claim, so a duplicate never gets here. The row is
/// locked for the transaction, and the domain only accepts transitions that move forward, so an event that arrives
/// late (started after processed, failed after completed, our own timeout coming back) changes nothing.
/// </summary>
internal sealed partial class VideoProcessingEvents(VideoDbContext db, TimeProvider timeProvider, ILogger<VideoProcessingEvents> logger)
    : IIntegrationEventConsumer<VideoProcessingStartedData>,
      IIntegrationEventConsumer<VideoProcessedData>,
      IIntegrationEventConsumer<VideoProcessingFailedData>
{
    public async Task HandleAsync(IncomingEvent<VideoProcessingStartedData> message, CancellationToken cancellationToken)
    {
        var data = message.Data;
        if (await FindAsync(message, data.VideoId, data.UserId, cancellationToken) is not { } video)
        {
            return;
        }

        Applied(message, video, video.StartProcessing(data.StartedAt, timeProvider.GetUtcNow()));
    }

    public async Task HandleAsync(IncomingEvent<VideoProcessedData> message, CancellationToken cancellationToken)
    {
        var data = message.Data;
        if (await FindAsync(message, data.VideoId, data.UserId, cancellationToken) is not { } video)
        {
            return;
        }

        // The download presigns this key: it must be the zip of this video (ADR-0008 layout), never another object.
        var expectedPrefix = $"results/{video.UserId}/{video.Id}/";
        if (data.FrameCount <= 0 || !data.Result.Key.StartsWith(expectedPrefix, StringComparison.Ordinal)
            || data.Result.SizeBytes is <= 0)
        {
            throw new InvalidProcessingResultException(
                $"Result of video {video.Id} is invalid: {data.FrameCount} frames, key '{data.Result.Key}', {data.Result.SizeBytes} bytes.");
        }

        Applied(message, video, video.Complete(data.FrameCount, data.Result.Key, data.Result.SizeBytes, timeProvider.GetUtcNow()));
    }

    public async Task HandleAsync(IncomingEvent<VideoProcessingFailedData> message, CancellationToken cancellationToken)
    {
        var data = message.Data;
        if (await FindAsync(message, data.VideoId, data.UserId, cancellationToken) is not { } video)
        {
            return;
        }

        Applied(message, video, video.Fail(data.ErrorCode, data.ErrorMessage, timeProvider.GetUtcNow()));
    }

    private async Task<Video?> FindAsync<T>(IncomingEvent<T> message, Guid videoId, Guid userId, CancellationToken cancellationToken)
    {
        // FOR UPDATE: two events of the same video (or the reconciler) wait for each other instead of racing.
        var video = await db.Videos
            .FromSql($"SELECT * FROM videos WHERE id = {videoId} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);
        if (video is null)
        {
            // Nothing to update and nothing a retry would fix (another environment's event, or a deleted video): ack.
            LogUnknownVideo(message.Id, message.Type, videoId);
            return null;
        }

        if (video.UserId != userId)
        {
            LogOwnerMismatch(message.Id, message.Type, videoId);
            return null;
        }

        return video;
    }

    private void Applied<T>(IncomingEvent<T> message, Video video, bool changed)
    {
        if (changed)
        {
            LogApplied(message.Type, video.Id, video.Status);
        }
        else
        {
            LogStale(message.Id, message.Type, video.Id, video.Status);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Type} applied: video {VideoId} is now {Status}")]
    private partial void LogApplied(string type, Guid videoId, VideoStatus status);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Type} {MessageId} ignored: video {VideoId} is already {Status}")]
    private partial void LogStale(Guid messageId, string type, Guid videoId, VideoStatus status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Type} {MessageId} ignored: video {VideoId} does not exist")]
    private partial void LogUnknownVideo(Guid messageId, string type, Guid videoId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Type} {MessageId} ignored: video {VideoId} belongs to another user")]
    private partial void LogOwnerMismatch(Guid messageId, string type, Guid videoId);
}

/// <summary>A video.processed whose result cannot be served: the message is retried and then dead-lettered.</summary>
public sealed class InvalidProcessingResultException : Exception
{
    public InvalidProcessingResultException()
    {
    }

    public InvalidProcessingResultException(string message)
        : base(message)
    {
    }

    public InvalidProcessingResultException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
