using FiapX.VideoApi.Application.Messaging;
using FiapX.VideoApi.Domain.Videos;

namespace FiapX.VideoApi.Application.Videos;

/// <summary><c>POST /videos/{id}/upload-complete</c>: the client says the PUT to the presigned URL finished.</summary>
public sealed record CompleteUploadCommand(Guid UserId, Guid VideoId);

public enum CompleteUploadOutcome
{
    /// <summary>UPLOADED now (and <c>video.uploaded</c> is in the outbox), or already past it: a repeated call is harmless.</summary>
    Accepted,

    /// <summary>No such video for this user. Someone else's video is reported the same way, so ids cannot be probed.</summary>
    NotFound,

    /// <summary>The object is not in the bucket (yet): the client may retry after the PUT.</summary>
    ObjectMissing,

    /// <summary>The stored object is not what was declared (other size, or over the limit).</summary>
    ObjectMismatch,

    /// <summary>The upload window expired; the client must create the video again.</summary>
    Expired,
}

public sealed record CompleteUploadResult(CompleteUploadOutcome Outcome, VideoStatus? Status = null, string? Detail = null);

/// <summary>What the object store knows about an object.</summary>
public sealed record StoredObject(long SizeBytes);

/// <summary>Reads objects of the videos bucket (ADR-0008).</summary>
public interface IObjectStore
{
    string Bucket { get; }

    /// <summary>HEAD of the object; <c>null</c> when it does not exist.</summary>
    Task<StoredObject?> HeadAsync(string key, CancellationToken cancellationToken);
}

/// <summary>
/// Confirms an upload (ADR-0008, flow 3.3): checks the owner and the real object (HEAD), then moves the video to UPLOADED
/// and enqueues <c>video.uploaded</c> in the same transaction (outbox, ADR-0007). The broker is not called here, so an
/// outage does not block the confirmation: the relay publishes once it is back.
/// </summary>
public sealed class CompleteUploadHandler(IVideoRepository videos, IObjectStore objects, IOutbox outbox, UploadPolicy policy, TimeProvider timeProvider)
{
    public async Task<CompleteUploadResult> HandleAsync(CompleteUploadCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        var video = await videos.FindAsync(command.VideoId, cancellationToken);
        if (video is null || video.UserId != command.UserId)
        {
            return new CompleteUploadResult(CompleteUploadOutcome.NotFound);
        }

        switch (video.Status)
        {
            case VideoStatus.Expired:
                return new CompleteUploadResult(CompleteUploadOutcome.Expired, video.Status,
                    "O prazo para enviar este vídeo expirou. Crie o vídeo de novo.");
            case not VideoStatus.PendingUpload:
                return new CompleteUploadResult(CompleteUploadOutcome.Accepted, video.Status); // already confirmed
        }

        var stored = await objects.HeadAsync(video.StorageKey, cancellationToken);
        if (stored is null)
        {
            return new CompleteUploadResult(CompleteUploadOutcome.ObjectMissing, video.Status,
                "O arquivo ainda não foi recebido. Envie o vídeo para a uploadUrl e confirme de novo.");
        }

        if (stored.SizeBytes != video.SizeBytes || stored.SizeBytes > policy.MaxSizeBytes)
        {
            return new CompleteUploadResult(CompleteUploadOutcome.ObjectMismatch, video.Status,
                $"O arquivo recebido tem {stored.SizeBytes} bytes; o declarado era {video.SizeBytes}.");
        }

        video.MarkUploaded(timeProvider.GetUtcNow());
        outbox.Enqueue(EventTypes.VideoUploaded, video.Id.ToString(), new VideoUploadedData(
            video.Id,
            video.UserId,
            video.OriginalFileName,
            video.ContentType,
            stored.SizeBytes,
            new StorageRef(objects.Bucket, video.StorageKey, stored.SizeBytes),
            new ProcessingOptions(policy.FramesPerSecond)));

        try
        {
            await videos.SaveChangesAsync(cancellationToken);
        }
        catch (ConcurrentUpdateException)
        {
            // A concurrent confirmation of the same video won: it made the same transition and enqueued the event.
            return new CompleteUploadResult(CompleteUploadOutcome.Accepted, VideoStatus.Uploaded);
        }

        return new CompleteUploadResult(CompleteUploadOutcome.Accepted, video.Status);
    }
}
