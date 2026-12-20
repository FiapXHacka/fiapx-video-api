using FiapX.VideoApi.Application.Videos;
using FiapX.VideoApi.Domain.Videos;

namespace FiapX.VideoApi.Infrastructure.Persistence;

internal sealed class EfVideoRepository(VideoDbContext db) : IVideoRepository
{
    public void Add(Video video) => db.Videos.Add(video);

    public Task SaveChangesAsync(CancellationToken cancellationToken) => db.SaveChangesAsync(cancellationToken);
}
