using System.Collections.Concurrent;
using FiapX.VideoApi.Infrastructure.Messaging;
using FiapX.VideoApi.Infrastructure.Persistence;
using FiapX.VideoApi.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Testcontainers.PostgreSql;

namespace FiapX.VideoApi.IntegrationTests;

/// <summary>Outbox guarantees that need a controlled publisher, on a database no background relay is polling.</summary>
public sealed class OutboxProcessorTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder(TestImages.Postgres).WithDatabase("video_db").Build();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _postgres.StartAsync(Ct);
        await using var db = CreateDb();
        await db.Database.MigrateAsync(Ct);
        var now = DateTimeOffset.UtcNow;
        db.OutboxMessages.AddRange(Enumerable.Range(0, 4)
            .Select(i => new OutboxMessage(Guid.CreateVersion7(), "video.uploaded", "{}", now.AddSeconds(i))));
        await db.SaveChangesAsync(Ct);
    }

    public ValueTask DisposeAsync() => _postgres.DisposeAsync();

    /// <summary>Two replicas: the first holds its rows locked (blocked in the broker) while the second runs.</summary>
    [Fact]
    public async Task Concurrent_relays_never_publish_the_same_message()
    {
        var sent = new ConcurrentQueue<Guid>();
        var firstIsPublishing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var dbA = CreateDb();
        await using var dbB = CreateDb();

        var first = CreateProcessor(dbA, batchSize: 2, async (message, _) =>
        {
            firstIsPublishing.TrySetResult();
            await releaseFirst.Task;
            sent.Enqueue(message.Id);
        }).PublishPendingAsync(Ct);
        await firstIsPublishing.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        OutboxBatchResult second;
        try
        {
            second = await CreateProcessor(dbB, batchSize: 50, (message, _) =>
            {
                sent.Enqueue(message.Id);
                return Task.CompletedTask;
            }).PublishPendingAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        }
        finally
        {
            releaseFirst.SetResult();
        }

        (await first).Published.ShouldBe(2);
        second.Published.ShouldBe(2, "the rows locked by the first relay are skipped, not waited for");
        sent.Count.ShouldBe(4);
        sent.Distinct().Count().ShouldBe(4);
    }

    [Fact]
    public async Task Shutdown_in_the_middle_of_a_batch_keeps_the_confirmed_messages_marked()
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var calls = 0;
        await using var db = CreateDb();

        var result = await CreateProcessor(db, batchSize: 50, async (_, token) =>
        {
            if (++calls == 2)
            {
                await stopping.CancelAsync();
                token.ThrowIfCancellationRequested();
            }
        }).PublishPendingAsync(stopping.Token);

        result.Published.ShouldBe(1);
        result.Failed.ShouldBeFalse();
        await using var verify = CreateDb();
        var messages = await verify.OutboxMessages.AsNoTracking().ToListAsync(Ct);
        messages.Count(m => m.PublishedAt is not null).ShouldBe(1);
        messages.Where(m => m.PublishedAt is null).ShouldAllBe(m => m.Attempts == 0);
    }

    private VideoDbContext CreateDb() => new(new DbContextOptionsBuilder<VideoDbContext>()
        .UseNpgsql(_postgres.GetConnectionString())
        .UseSnakeCaseNamingConvention()
        .Options, TimeProvider.System);

    private static OutboxProcessor CreateProcessor(VideoDbContext db, int batchSize, Func<OutgoingMessage, CancellationToken, Task> publish) =>
        new(db, new DelegatePublisher(publish), TimeProvider.System,
            Options.Create(new OutboxOptions { BatchSize = batchSize }), NullLogger<OutboxProcessor>.Instance);

    private sealed class DelegatePublisher(Func<OutgoingMessage, CancellationToken, Task> publish) : IMessagePublisher
    {
        public Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken) => publish(message, cancellationToken);
    }
}
