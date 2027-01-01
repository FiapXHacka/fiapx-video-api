using FiapX.VideoApi.Application.Videos;
using Microsoft.EntityFrameworkCore;

namespace FiapX.VideoApi.Infrastructure.Persistence;

/// <summary>No-tracking projections; the list uses ix_videos_user_created (user_id, created_at DESC).</summary>
internal sealed class EfVideoReader(VideoDbContext db) : IVideoReader
{
    public async Task<VideoPage> ListAsync(VideoListQuery query, CancellationToken cancellationToken)
    {
        var videos = db.Videos.AsNoTracking().Where(v => v.UserId == query.UserId);
        if (query.Status is { } status)
        {
            videos = videos.Where(v => v.Status == status);
        }

        var total = await videos.CountAsync(cancellationToken);
        var items = await videos
            .OrderByDescending(v => v.CreatedAt)
            .ThenByDescending(v => v.Id)
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .Select(v => new VideoSummary(
                v.Id, v.OriginalFileName, v.Status, v.FrameCount, v.ErrorCode, v.ErrorMessage, v.CreatedAt, v.FinishedAt))
            .ToListAsync(cancellationToken);
        return new VideoPage(items, query.Page, query.PageSize, total);
    }

    public Task<VideoDetail?> GetAsync(Guid userId, Guid videoId, CancellationToken cancellationToken) =>
        db.Videos.AsNoTracking()
            .Where(v => v.Id == videoId && v.UserId == userId)
            .Select(v => new VideoDetail(
                v.Id, v.OriginalFileName, v.ContentType, v.SizeBytes, v.Status, v.FrameCount, v.ResultSizeBytes,
                v.ErrorCode, v.ErrorMessage, v.CreatedAt, v.UploadedAt, v.ProcessingStartedAt, v.FinishedAt))
            .SingleOrDefaultAsync(cancellationToken);
}
