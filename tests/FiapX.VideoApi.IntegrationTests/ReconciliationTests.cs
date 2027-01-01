using System.Text.Json;
using FiapX.VideoApi.Application.Messaging;
using FiapX.VideoApi.Application.Videos;
using FiapX.VideoApi.Domain.Videos;
using FiapX.VideoApi.Infrastructure.Messaging;
using FiapX.VideoApi.Infrastructure.Persistence;
using FiapX.VideoApi.Infrastructure.Reconciliation;
using FiapX.VideoApi.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Testcontainers.PostgreSql;

namespace FiapX.VideoApi.IntegrationTests;

/// <summary>
/// The reconciler against a real Postgres with a controlled clock (TimeProvider). Each test has its own database, so
/// no other test's videos can become "overdue" when the clock jumps ahead.
/// </summary>
public sealed class ReconciliationTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Start = new(2026, 12, 27, 10, 0, 0, TimeSpan.Zero);

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder(TestImages.Postgres).WithDatabase("video_db").Build();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _postgres.StartAsync(Ct);

    public ValueTask DisposeAsync() => _postgres.DisposeAsync();

    [Fact]
    public async Task Overdue_videos_are_closed_and_videos_on_time_are_left_alone()
    {
        var clock = new FakeTimeProvider(Start);
        var options = await CreateDatabaseAsync();
        Guid pendingOld, pendingNew, queuedOld, queuedNew, processingOld, restarted;
        await using (var db = CreateDb(options, clock))
        {
            pendingOld = Add(db, Start.AddHours(-2)).Id;
            pendingNew = Add(db, Start.AddMinutes(-30)).Id;
            queuedOld = Add(db, Start.AddHours(-7), uploadedAt: Start.AddHours(-7)).Id;
            queuedNew = Add(db, Start.AddHours(-7), uploadedAt: Start.AddHours(-1)).Id; // created long ago, queued recently
            processingOld = Add(db, Start.AddHours(-2), uploadedAt: Start.AddHours(-2), startedAt: Start.AddMinutes(-50)).Id;
            restarted = Add(db, Start.AddHours(-2), uploadedAt: Start.AddHours(-2), startedAt: Start.AddMinutes(-10)).Id;
            await db.SaveChangesAsync(Ct);
        }

        var result = await RunAsync(options, clock);

        result.ShouldBe(new ReconciliationResult(Expired: 1, TimedOut: 2, OutboxDeleted: 0, InboxDeleted: 0));
        await using var verify = CreateDb(options, clock);
        var videos = await verify.Videos.AsNoTracking().ToDictionaryAsync(v => v.Id, Ct);
        videos[pendingOld].Status.ShouldBe(VideoStatus.Expired);
        videos[pendingNew].Status.ShouldBe(VideoStatus.PendingUpload);
        videos[queuedOld].Status.ShouldBe(VideoStatus.Failed);
        videos[queuedOld].ErrorCode.ShouldBe(Video.ProcessingTimeoutErrorCode);
        videos[queuedNew].Status.ShouldBe(VideoStatus.Uploaded);
        videos[processingOld].Status.ShouldBe(VideoStatus.Failed);
        videos[restarted].Status.ShouldBe(VideoStatus.Processing);

        // The event went to the outbox in the same transaction as the status, one per timed-out video.
        var events = await verify.OutboxMessages.AsNoTracking().ToListAsync(Ct);
        events.ShouldAllBe(m => m.Type == EventTypes.VideoProcessingFailed && m.PublishedAt == null);
        events.Select(m => SubjectOf(m.Payload)).Order().ShouldBe(new[] { queuedOld, processingOld }.Order());
    }

    [Fact]
    public async Task Several_replicas_close_each_video_exactly_once()
    {
        var clock = new FakeTimeProvider(Start);
        var options = await CreateDatabaseAsync();
        await using (var db = CreateDb(options, clock))
        {
            for (var i = 0; i < 60; i++)
            {
                Add(db, Start.AddHours(-8), uploadedAt: Start.AddHours(-7));
            }

            await db.SaveChangesAsync(Ct);
        }

        // Small batches so the replicas really overlap; SKIP LOCKED makes each one take rows the other does not hold.
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => RunAsync(options, clock, batchSize: 5)));

        results.Sum(r => r.TimedOut).ShouldBe(60);
        await using var verify = CreateDb(options, clock);
        (await verify.Videos.CountAsync(v => v.Status == VideoStatus.Failed, Ct)).ShouldBe(60);
        var subjects = (await verify.OutboxMessages.AsNoTracking().ToListAsync(Ct)).Select(m => SubjectOf(m.Payload)).ToList();
        subjects.Count.ShouldBe(60);
        subjects.Distinct().Count().ShouldBe(60, "no video gets two processing-failed events");
    }

    [Fact]
    public async Task Published_outbox_and_inbox_rows_older_than_seven_days_are_deleted()
    {
        var clock = new FakeTimeProvider(Start);
        var options = await CreateDatabaseAsync();
        await using (var db = CreateDb(options, clock))
        {
            var oldPublished = new OutboxMessage(Guid.CreateVersion7(), "video.uploaded", "{}", Start.AddDays(-9));
            oldPublished.MarkPublished(Start.AddDays(-8));
            var recentPublished = new OutboxMessage(Guid.CreateVersion7(), "video.uploaded", "{}", Start.AddDays(-2));
            recentPublished.MarkPublished(Start.AddDays(-2));
            var oldPending = new OutboxMessage(Guid.CreateVersion7(), "video.uploaded", "{}", Start.AddDays(-30));
            db.OutboxMessages.AddRange(oldPublished, recentPublished, oldPending);
            db.InboxMessages.AddRange(
                new InboxMessage(Guid.CreateVersion7(), "video-api.status", Start.AddDays(-8)),
                new InboxMessage(Guid.CreateVersion7(), "video-api.status", Start.AddDays(-1)));
            await db.SaveChangesAsync(Ct);
        }

        var result = await RunAsync(options, clock);

        result.OutboxDeleted.ShouldBe(1);
        result.InboxDeleted.ShouldBe(1);
        await using var verify = CreateDb(options, clock);
        var outbox = await verify.OutboxMessages.AsNoTracking().ToListAsync(Ct);
        outbox.Count.ShouldBe(2);
        outbox.ShouldContain(m => m.PublishedAt == null, "a pending event is never dropped, however old");
        (await verify.InboxMessages.CountAsync(Ct)).ShouldBe(1);
    }

    [Fact]
    public async Task The_job_runs_every_five_minutes_on_the_clock()
    {
        var clock = new FakeTimeProvider(Start);
        var options = await CreateDatabaseAsync();
        Guid videoId;
        await using (var db = CreateDb(options, clock))
        {
            videoId = Add(db, Start).Id;
            await db.SaveChangesAsync(Ct);
        }

        await using var services = CreateServices(options, clock, new ReconciliationPolicy());
        var job = services.GetServices<IHostedService>().OfType<VideoReconciler>().Single();
        await job.StartAsync(Ct);
        try
        {
            // 55 min: the first runs find nothing overdue.
            for (var i = 0; i < 11; i++)
            {
                clock.Advance(TimeSpan.FromMinutes(5));
            }

            await Task.Delay(500, Ct);
            (await StatusAsync(options, clock, videoId)).ShouldBe(VideoStatus.PendingUpload);

            // 1 h: the next tick expires it.
            clock.Advance(TimeSpan.FromMinutes(5));
            await Eventually.ReturnsAsync(() => StatusAsync(options, clock, videoId), s => s == VideoStatus.Expired, TimeSpan.FromSeconds(10));
        }
        finally
        {
            await job.StopAsync(CancellationToken.None);
        }
    }

    private static Video Add(VideoDbContext db, DateTimeOffset createdAt, DateTimeOffset? uploadedAt = null, DateTimeOffset? startedAt = null)
    {
        var userId = Guid.CreateVersion7();
        var videoId = Guid.CreateVersion7();
        var video = Video.CreatePendingUpload(videoId, userId, "aula.mp4", "video/mp4", 1024,
            CreateVideoHandler.StorageKey(userId, videoId, "mp4"), createdAt);
        if (uploadedAt is { } uploaded)
        {
            video.MarkUploaded(uploaded);
        }

        if (startedAt is { } started)
        {
            video.StartProcessing(started, started);
        }

        db.Videos.Add(video);
        return video;
    }

    private static Guid SubjectOf(string payload) =>
        Guid.Parse(JsonDocument.Parse(payload).RootElement.GetProperty("subject").GetString()!);

    private static async Task<VideoStatus> StatusAsync(DbContextOptions<VideoDbContext> options, TimeProvider clock, Guid id)
    {
        await using var db = CreateDb(options, clock);
        return await db.Videos.AsNoTracking().Where(v => v.Id == id).Select(v => v.Status).SingleAsync(Ct);
    }

    private static async Task<ReconciliationResult> RunAsync(DbContextOptions<VideoDbContext> options, TimeProvider clock, int batchSize = 100)
    {
        await using var services = CreateServices(options, clock, new ReconciliationPolicy { BatchSize = batchSize });
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<VideoReconciliationProcessor>().RunAsync(Ct);
    }

    private static ServiceProvider CreateServices(DbContextOptions<VideoDbContext> options, TimeProvider clock, ReconciliationPolicy policy)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMetrics();
        services.AddSingleton(clock);
        services.AddSingleton(Options.Create(policy));
        services.AddSingleton(Options.Create(new RabbitMqOptions { ClientName = "video-api" }));
        services.AddScoped(_ => CreateDb(options, clock));
        services.AddScoped<IOutbox, EfOutbox>();
        services.AddSingleton<ReconciliationMetrics>();
        services.AddScoped<VideoReconciliationProcessor>();
        services.AddSingleton<IHostedService>(sp => new VideoReconciler(
            sp.GetRequiredService<IServiceScopeFactory>(), clock, sp.GetRequiredService<IOptions<ReconciliationPolicy>>(),
            NullLogger<VideoReconciler>.Instance));
        return services.BuildServiceProvider();
    }

    private async Task<DbContextOptions<VideoDbContext>> CreateDatabaseAsync()
    {
        var database = $"reconcile_{Guid.NewGuid():N}";
        await using (var admin = new NpgsqlConnection(_postgres.GetConnectionString()))
        {
            await admin.OpenAsync(Ct);
            await using var create = new NpgsqlCommand($"CREATE DATABASE {database}", admin);
            await create.ExecuteNonQueryAsync(Ct);
        }

        var options = new DbContextOptionsBuilder<VideoDbContext>()
            .UseNpgsql(new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString()) { Database = database }.ConnectionString)
            .UseSnakeCaseNamingConvention()
            .Options;
        await using var db = new VideoDbContext(options, TimeProvider.System);
        await db.Database.MigrateAsync(Ct);
        return options;
    }

    private static VideoDbContext CreateDb(DbContextOptions<VideoDbContext> options, TimeProvider clock) => new(options, clock);
}
