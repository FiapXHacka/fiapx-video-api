using System.ComponentModel.DataAnnotations;
using FiapX.VideoApi.Application.Messaging;
using FiapX.VideoApi.Domain.Videos;

namespace FiapX.VideoApi.Application.Videos;

/// <summary>
/// Timeouts of the reconciler (section <c>Reconciliation</c>), from the time budget of ADR-0007: each one must be longer
/// than the step before it, so the reconciler never gives up on a video that is still on time.
/// </summary>
public sealed class ReconciliationPolicy
{
    public const string SectionName = "Reconciliation";

    /// <summary>When false the job is registered but never runs (tests drive the processor by hand).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Time between two runs.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>PENDING_UPLOAD older than this (since creation) → EXPIRED. Longer than <c>Uploads:UrlLifetime</c>.</summary>
    public TimeSpan PendingUploadTimeout { get; set; } = TimeSpan.FromHours(1);

    /// <summary>UPLOADED (in the queue) longer than this → FAILED. A long queue during a peak is not a failure.</summary>
    public TimeSpan UploadedTimeout { get; set; } = TimeSpan.FromHours(6);

    /// <summary>
    /// PROCESSING longer than this since the last <c>video.processing-started</c> → FAILED. Longer than the broker's
    /// <c>x-consumer-timeout</c> (40 min), so the worker always gets its chance first.
    /// </summary>
    public TimeSpan ProcessingTimeout { get; set; } = TimeSpan.FromMinutes(45);

    /// <summary>Videos changed per transaction; a run keeps going until it finds no more overdue videos.</summary>
    [Range(1, 1000)]
    public int BatchSize { get; set; } = 100;

    /// <summary>Published outbox rows and inbox rows older than this are deleted.</summary>
    public TimeSpan MessageRetention { get; set; } = TimeSpan.FromDays(7);

    public DateTimeOffset PendingUploadCutoff(DateTimeOffset now) => now - PendingUploadTimeout;

    public DateTimeOffset UploadedCutoff(DateTimeOffset now) => now - UploadedTimeout;

    public DateTimeOffset ProcessingCutoff(DateTimeOffset now) => now - ProcessingTimeout;
}

public enum ReconcileOutcome
{
    /// <summary>Still on time, or no longer open (another writer got there first).</summary>
    None,

    /// <summary>PENDING_UPLOAD → EXPIRED: the upload was never confirmed.</summary>
    Expired,

    /// <summary>UPLOADED | PROCESSING → FAILED (PROCESSING_TIMEOUT), with <c>video.processing-failed</c> in the outbox.</summary>
    TimedOut,
}

/// <summary>
/// Safety net of flow 3.7 (ADR-0007): no accepted video stays open forever. A late <c>video.processed</c> still turns a
/// timed-out video into COMPLETED (<see cref="Video.Complete"/>).
/// </summary>
public static class VideoReconciliation
{
    /// <summary>Shown to the user (and sent by e-mail by the notification-service).</summary>
    public const string TimeoutMessage = "O processamento do vídeo demorou mais que o esperado. Envie o vídeo novamente.";

    /// <summary>Applies the timeout that is due, if any. The caller saves the unit of work (the video and the outbox row).</summary>
    public static ReconcileOutcome Reconcile(Video video, ReconciliationPolicy policy, DateTimeOffset now, IOutbox outbox)
    {
        ArgumentNullException.ThrowIfNull(video);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(outbox);

        switch (video.Status)
        {
            case VideoStatus.PendingUpload when video.CreatedAt <= policy.PendingUploadCutoff(now):
                return video.Expire(now) ? ReconcileOutcome.Expired : ReconcileOutcome.None;

            case VideoStatus.Uploaded when (video.UploadedAt ?? video.CreatedAt) <= policy.UploadedCutoff(now):
            case VideoStatus.Processing when (video.ProcessingStartedAt ?? video.UpdatedAt) <= policy.ProcessingCutoff(now):
                if (!video.Fail(Video.ProcessingTimeoutErrorCode, TimeoutMessage, now))
                {
                    return ReconcileOutcome.None;
                }

                outbox.Enqueue(EventTypes.VideoProcessingFailed, video.Id.ToString(), new VideoProcessingFailedData(
                    video.Id, video.UserId, Video.ProcessingTimeoutErrorCode, TimeoutMessage, Attempt: null));
                return ReconcileOutcome.TimedOut;

            default:
                return ReconcileOutcome.None;
        }
    }
}
