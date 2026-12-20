namespace FiapX.VideoApi.Domain.Videos;

/// <summary>
/// Lifecycle of a video (docs/architecture/05-dados.md). Persisted as SCREAMING_SNAKE_CASE text.
/// The allowed transitions live in <see cref="Video"/>.
/// </summary>
public enum VideoStatus
{
    PendingUpload,
    Uploaded,
    Processing,
    Completed,
    Failed,
    Expired,
}
