using FiapX.VideoApi.Domain.Videos;

namespace FiapX.VideoApi.Application.Videos;

/// <summary><c>GET /videos</c>: one page of the caller's videos, newest first, optionally of one status.</summary>
public sealed record VideoListQuery(Guid UserId, int Page, int PageSize, VideoStatus? Status);

public sealed record VideoSummary(
    Guid Id,
    string FileName,
    VideoStatus Status,
    int? FrameCount,
    string? ErrorCode,
    string? ErrorMessage,
    DateTimeOffset CreatedAt,
    DateTimeOffset? FinishedAt);

public sealed record VideoPage(IReadOnlyList<VideoSummary> Items, int Page, int PageSize, int Total);

public sealed record VideoDetail(
    Guid Id,
    string FileName,
    string ContentType,
    long SizeBytes,
    VideoStatus Status,
    int? FrameCount,
    long? ResultSizeBytes,
    string? ErrorCode,
    string? ErrorMessage,
    DateTimeOffset CreatedAt,
    DateTimeOffset? UploadedAt,
    DateTimeOffset? ProcessingStartedAt,
    DateTimeOffset? FinishedAt);

/// <summary>Read side of video_db. Every query is scoped to the user (ADR-0011: never another user's video).</summary>
public interface IVideoReader
{
    Task<VideoPage> ListAsync(VideoListQuery query, CancellationToken cancellationToken);

    /// <summary><c>null</c> when the video does not exist or belongs to someone else.</summary>
    Task<VideoDetail?> GetAsync(Guid userId, Guid videoId, CancellationToken cancellationToken);
}

/// <summary>
/// Cache-aside of the list pages (ADR-0010). Disposable: when the store is down, <see cref="GetAsync"/> misses and the
/// other calls do nothing, so the list keeps working from the database.
/// </summary>
public interface IVideoListCache
{
    Task<VideoPage?> GetAsync(VideoListQuery query, CancellationToken cancellationToken);

    Task SetAsync(VideoListQuery query, VideoPage page, CancellationToken cancellationToken);

    /// <summary>Drops every cached page of the user; called after a change to one of their videos is committed.</summary>
    Task InvalidateAsync(Guid userId, CancellationToken cancellationToken);
}

public sealed class ListVideosHandler(IVideoReader reader, IVideoListCache cache)
{
    public const int DefaultPageSize = 20;
    public const int MaxPageSize = 50;

    /// <summary>Field → messages; empty when the paging is valid.</summary>
    public static Dictionary<string, string[]> Validate(int page, int pageSize)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (page < 1)
        {
            errors["page"] = ["A página começa em 1."];
        }

        if (pageSize is < 1 or > MaxPageSize)
        {
            errors["pageSize"] = [$"O tamanho da página vai de 1 a {MaxPageSize}."];
        }

        return errors;
    }

    public async Task<VideoPage> HandleAsync(VideoListQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (Validate(query.Page, query.PageSize).Count > 0)
        {
            throw new ArgumentException("Invalid paging; call Validate first.", nameof(query));
        }

        if (await cache.GetAsync(query, cancellationToken) is { } cached)
        {
            return cached;
        }

        var page = await reader.ListAsync(query, cancellationToken);
        await cache.SetAsync(query, page, cancellationToken);
        return page;
    }
}
