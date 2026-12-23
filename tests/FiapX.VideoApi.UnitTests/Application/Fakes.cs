using FiapX.VideoApi.Application.Messaging;
using FiapX.VideoApi.Application.Videos;
using FiapX.VideoApi.Domain.Videos;

namespace FiapX.VideoApi.UnitTests.Application;

internal sealed class FakeRepository : IVideoRepository
{
    public List<Video> Added { get; } = [];

    public int Saved { get; private set; }

    /// <summary>Makes the next save fail as if another request had updated the video first.</summary>
    public bool ConflictOnSave { get; set; }

    public void Add(Video video) => Added.Add(video);

    public Task<Video?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        Task.FromResult(Added.SingleOrDefault(v => v.Id == id));

    public Task SaveChangesAsync(CancellationToken cancellationToken)
    {
        if (ConflictOnSave)
        {
            throw new ConcurrentUpdateException();
        }

        Saved++;
        return Task.CompletedTask;
    }
}

internal sealed class FakeObjectStore : IObjectStore
{
    public Dictionary<string, long> Objects { get; } = new(StringComparer.Ordinal);

    public string Bucket => "fiapx-videos-test";

    public Task<StoredObject?> HeadAsync(string key, CancellationToken cancellationToken) =>
        Task.FromResult(Objects.TryGetValue(key, out var size) ? new StoredObject(size) : null);
}

internal sealed class FakeOutbox : IOutbox
{
    public List<(string Type, string Subject, object Data)> Messages { get; } = [];

    public void Enqueue<TData>(string type, string subject, TData data)
        where TData : notnull => Messages.Add((type, subject, data));
}
