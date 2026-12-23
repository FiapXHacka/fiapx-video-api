using FiapX.VideoApi.Domain.Videos;

namespace FiapX.VideoApi.Application.Videos;

/// <summary><c>GET /videos/{id}/download</c>.</summary>
public sealed record DownloadVideoQuery(Guid UserId, Guid VideoId);

public enum DownloadVideoOutcome
{
    Ready,

    /// <summary>No such video for this user (someone else's video is reported the same way).</summary>
    NotFound,

    /// <summary>Not COMPLETED yet (or failed/expired): there is no zip to download.</summary>
    NotReady,
}

public sealed record DownloadVideoResult(DownloadVideoOutcome Outcome, VideoStatus? Status = null, Uri? Url = null, DateTimeOffset? ExpiresAt = null);

/// <summary>Download rules (ADR-0008).</summary>
public sealed class DownloadPolicy
{
    public const string SectionName = "Downloads";

    /// <summary>Lifetime of the presigned GET URL (ADR-0008: 5 min).</summary>
    public TimeSpan UrlLifetime { get; set; } = TimeSpan.FromMinutes(5);
}

/// <summary>Presigns the direct download from the object store; the zip never goes through the API (ADR-0008).</summary>
public interface IDownloadUrlSigner
{
    /// <summary>A GET URL whose response is saved as <paramref name="downloadFileName"/>.</summary>
    Uri SignDownload(string key, string downloadFileName, DateTimeOffset expiresAt);
}

public sealed class DownloadVideoHandler(IVideoRepository videos, IDownloadUrlSigner signer, DownloadPolicy policy, TimeProvider timeProvider)
{
    public async Task<DownloadVideoResult> HandleAsync(DownloadVideoQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);

        var video = await videos.FindAsync(query.VideoId, cancellationToken);
        if (video is null || video.UserId != query.UserId)
        {
            return new DownloadVideoResult(DownloadVideoOutcome.NotFound);
        }

        if (video.Status != VideoStatus.Completed || video.ResultKey is null)
        {
            return new DownloadVideoResult(DownloadVideoOutcome.NotReady, video.Status);
        }

        var expiresAt = timeProvider.GetUtcNow() + policy.UrlLifetime;
        var url = signer.SignDownload(video.ResultKey, DownloadFileName(video.OriginalFileName), expiresAt);
        return new DownloadVideoResult(DownloadVideoOutcome.Ready, video.Status, url, expiresAt);
    }

    /// <summary><c>frames-{name without extension}.zip</c>, so the user recognizes the file instead of a generic frames.zip.</summary>
    public static string DownloadFileName(string originalFileName)
    {
        var name = Path.GetFileNameWithoutExtension(originalFileName).Trim();
        return name.Length == 0 ? "frames.zip" : $"frames-{name}.zip";
    }
}
