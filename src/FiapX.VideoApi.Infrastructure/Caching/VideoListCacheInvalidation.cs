using System.Data.Common;
using System.Runtime.CompilerServices;
using FiapX.VideoApi.Application.Videos;
using FiapX.VideoApi.Domain.Videos;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace FiapX.VideoApi.Infrastructure.Caching;

/// <summary>
/// Invalidates the list cache of every user whose video was added or changed, <b>after the commit</b> (ADR-0010):
/// right after SaveChanges when there is no explicit transaction, or when the transaction commits (the event
/// consumers run inside one, with the inbox). Every writer of video_db gets it, without knowing about the cache.
/// </summary>
internal sealed class VideoListCacheInvalidation(IVideoListCache cache)
{
    private readonly ConditionalWeakTable<DbContext, HashSet<Guid>> _pending = [];

    internal void Collect(DbContext? context)
    {
        if (context is null)
        {
            return;
        }

        var users = context.ChangeTracker.Entries<Video>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .Select(e => e.Entity.UserId)
            .ToList();
        if (users.Count == 0)
        {
            return;
        }

        var pending = _pending.GetOrCreateValue(context);
        lock (pending)
        {
            pending.UnionWith(users);
        }
    }

    internal async Task FlushAsync(DbContext? context, CancellationToken cancellationToken)
    {
        if (context is null || !_pending.TryGetValue(context, out var pending))
        {
            return;
        }

        Guid[] users;
        lock (pending)
        {
            users = [.. pending];
            pending.Clear();
        }

        foreach (var user in users)
        {
            await cache.InvalidateAsync(user, cancellationToken);
        }
    }

    internal void Discard(DbContext? context)
    {
        if (context is not null && _pending.TryGetValue(context, out var pending))
        {
            lock (pending)
            {
                pending.Clear();
            }
        }
    }

    internal static bool InTransaction(DbContext? context) => context?.Database.CurrentTransaction is not null;
}

internal sealed class VideoListCacheSaveInterceptor(VideoListCacheInvalidation invalidation) : SaveChangesInterceptor
{
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        invalidation.Collect(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        invalidation.Collect(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        if (!VideoListCacheInvalidation.InTransaction(eventData.Context))
        {
            invalidation.FlushAsync(eventData.Context, CancellationToken.None).GetAwaiter().GetResult();
        }

        return result;
    }

    public override async ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        if (!VideoListCacheInvalidation.InTransaction(eventData.Context))
        {
            // The change is committed: not observing the request's cancellation here keeps the cache consistent.
            await invalidation.FlushAsync(eventData.Context, CancellationToken.None);
        }

        return result;
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData)
    {
        if (!VideoListCacheInvalidation.InTransaction(eventData.Context))
        {
            invalidation.Discard(eventData.Context);
        }
    }

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        SaveChangesFailed(eventData);
        return Task.CompletedTask;
    }
}

internal sealed class VideoListCacheTransactionInterceptor(VideoListCacheInvalidation invalidation) : DbTransactionInterceptor
{
    public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData) =>
        invalidation.FlushAsync(eventData.Context, CancellationToken.None).GetAwaiter().GetResult();

    public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default) =>
        invalidation.FlushAsync(eventData.Context, CancellationToken.None);

    public override void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData) =>
        invalidation.Discard(eventData.Context);

    public override Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        invalidation.Discard(eventData.Context);
        return Task.CompletedTask;
    }
}
