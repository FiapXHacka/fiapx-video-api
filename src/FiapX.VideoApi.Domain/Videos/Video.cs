namespace FiapX.VideoApi.Domain.Videos;

/// <summary>
/// Video aggregate and its state machine (docs/architecture/05-dados.md §5.1):
/// PENDING_UPLOAD → UPLOADED → PROCESSING → COMPLETED | FAILED, with PENDING_UPLOAD → EXPIRED and
/// UPLOADED → COMPLETED | FAILED when <c>video.processing-started</c> is lost or late.
/// Transitions are monotonic: a transition that is not allowed from the current state is a no-op
/// that returns <c>false</c>, never an exception, so duplicated and out-of-order events are harmless.
/// COMPLETED, FAILED and EXPIRED are terminal, with one exception: FAILED → COMPLETED when the error is
/// <see cref="ProcessingTimeoutErrorCode"/> (the reconciler gave up, but the result arrived later).
/// </summary>
public sealed class Video
{
    /// <summary>Error code of a video that ran out of time; the only failure a late result can still correct.</summary>
    public const string ProcessingTimeoutErrorCode = "PROCESSING_TIMEOUT";

    public const int MaxFileNameLength = 255;

    private Video()
    {
        OriginalFileName = string.Empty;
        ContentType = string.Empty;
        StorageKey = string.Empty;
    }

    public Guid Id { get; private set; }
    public Guid UserId { get; private set; }
    public string OriginalFileName { get; private set; }
    public string ContentType { get; private set; }
    public long SizeBytes { get; private set; }
    public string StorageKey { get; private set; }
    public VideoStatus Status { get; private set; }
    public int? FrameCount { get; private set; }
    public string? ResultKey { get; private set; }
    public long? ResultSizeBytes { get; private set; }
    public string? ErrorCode { get; private set; }
    public string? ErrorMessage { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? UploadedAt { get; private set; }
    public DateTimeOffset? ProcessingStartedAt { get; private set; }
    public DateTimeOffset? FinishedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Optimistic concurrency token, incremented on every update.</summary>
    public int Version { get; private set; }

    public static Video CreatePendingUpload(
        Guid id,
        Guid userId,
        string originalFileName,
        string contentType,
        long sizeBytes,
        string storageKey,
        DateTimeOffset now)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("Id is required.", nameof(id));
        }

        if (userId == Guid.Empty)
        {
            throw new ArgumentException("User id is required.", nameof(userId));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(originalFileName);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentType);
        ArgumentException.ThrowIfNullOrWhiteSpace(storageKey);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sizeBytes);
        if (originalFileName.Length > MaxFileNameLength)
        {
            throw new ArgumentException($"File name must have at most {MaxFileNameLength} characters.", nameof(originalFileName));
        }

        return new Video
        {
            Id = id,
            UserId = userId,
            OriginalFileName = originalFileName,
            ContentType = contentType,
            SizeBytes = sizeBytes,
            StorageKey = storageKey,
            Status = VideoStatus.PendingUpload,
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    /// <summary>PENDING_UPLOAD → UPLOADED, after the client confirms the upload.</summary>
    public bool MarkUploaded(DateTimeOffset now)
    {
        if (Status != VideoStatus.PendingUpload)
        {
            return false;
        }

        Status = VideoStatus.Uploaded;
        UploadedAt = now;
        UpdatedAt = now;
        return true;
    }

    /// <summary>
    /// UPLOADED → PROCESSING, on <c>video.processing-started</c>. While PROCESSING, a newer start (the job was redelivered)
    /// renews <see cref="ProcessingStartedAt"/>, which the reconciler timeout counts from; an older or equal one is ignored.
    /// </summary>
    public bool StartProcessing(DateTimeOffset startedAt, DateTimeOffset now)
    {
        var isRestart = Status == VideoStatus.Processing && startedAt > ProcessingStartedAt;
        if (Status != VideoStatus.Uploaded && !isRestart)
        {
            return false;
        }

        Status = VideoStatus.Processing;
        ProcessingStartedAt = startedAt;
        UpdatedAt = now;
        return true;
    }

    /// <summary>UPLOADED | PROCESSING | FAILED (timeout only) → COMPLETED, on <c>video.processed</c>. Clears the error.</summary>
    /// <param name="resultSizeBytes">Size of the zip; optional in the contract (<c>result.sizeBytes</c>).</param>
    public bool Complete(int frameCount, string resultKey, long? resultSizeBytes, DateTimeOffset now)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frameCount);
        ArgumentException.ThrowIfNullOrWhiteSpace(resultKey);
        if (resultSizeBytes is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(resultSizeBytes), resultSizeBytes, "Result size must be positive.");
        }

        if (!IsAwaitingResult && !HasTimedOut)
        {
            return false;
        }

        Status = VideoStatus.Completed;
        FrameCount = frameCount;
        ResultKey = resultKey;
        ResultSizeBytes = resultSizeBytes;
        ErrorCode = null;
        ErrorMessage = null;
        FinishedAt = now;
        UpdatedAt = now;
        return true;
    }

    /// <summary>UPLOADED | PROCESSING → FAILED, on <c>video.processing-failed</c> or the reconciler timeout.</summary>
    public bool Fail(string errorCode, string errorMessage, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(errorCode);
        ArgumentException.ThrowIfNullOrWhiteSpace(errorMessage);

        if (!IsAwaitingResult)
        {
            return false;
        }

        Status = VideoStatus.Failed;
        ErrorCode = errorCode;
        ErrorMessage = errorMessage;
        FinishedAt = now;
        UpdatedAt = now;
        return true;
    }

    /// <summary>PENDING_UPLOAD → EXPIRED, when the reconciler finds an upload that was never confirmed.</summary>
    public bool Expire(DateTimeOffset now)
    {
        if (Status != VideoStatus.PendingUpload)
        {
            return false;
        }

        Status = VideoStatus.Expired;
        FinishedAt = now;
        UpdatedAt = now;
        return true;
    }

    private bool IsAwaitingResult => Status is VideoStatus.Uploaded or VideoStatus.Processing;

    private bool HasTimedOut => Status == VideoStatus.Failed && ErrorCode == ProcessingTimeoutErrorCode;
}
