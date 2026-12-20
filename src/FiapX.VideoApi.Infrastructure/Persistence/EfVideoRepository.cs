using FiapX.VideoApi.Application.Videos;
using FiapX.VideoApi.Domain.Videos;
using Microsoft.EntityFrameworkCore;

namespace FiapX.VideoApi.Infrastructure.Persistence;

internal sealed class EfVideoRepository(VideoDbContext db) : IVideoRepository
{
    public void Add(Video video) => db.Videos.Add(video);

    public Task<Video?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        db.Videos.SingleOrDefaultAsync(v => v.Id == id, cancellationToken);

    public async Task SaveChangesAsync(CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            throw new ConcurrentUpdateException("The video changed since it was read.", ex);
        }
    }
}
