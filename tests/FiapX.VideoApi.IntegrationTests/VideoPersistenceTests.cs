using FiapX.VideoApi.Domain.Videos;
using FiapX.VideoApi.Infrastructure.Persistence;
using FiapX.VideoApi.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Testcontainers.PostgreSql;

namespace FiapX.VideoApi.IntegrationTests;

/// <summary>The Video state machine against the real schema: check constraints, status mapping and optimistic concurrency.</summary>
public sealed class VideoPersistenceTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder(TestImages.Postgres).WithDatabase("video_db").Build();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _postgres.StartAsync(Ct);
        await using var db = CreateDb();
        await db.Database.MigrateAsync(Ct);
    }

    public ValueTask DisposeAsync() => _postgres.DisposeAsync();

    public static TheoryData<string> Paths() =>
    [
        "uploaded",
        "processing",
        "completed-after-processing",
        "completed-without-started",
        "completed-after-timeout",
        "failed-after-processing",
        "failed-without-started",
        "expired",
    ];

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task Every_reachable_state_satisfies_the_schema_and_round_trips(string path)
    {
        var id = await InsertPendingVideoAsync();
        var now = DateTimeOffset.UtcNow;
        Func<Video, bool>[] steps = path switch
        {
            "uploaded" => [v => v.MarkUploaded(now)],
            "processing" => [v => v.MarkUploaded(now), v => v.StartProcessing(now, now)],
            "completed-after-processing" => [v => v.MarkUploaded(now), v => v.StartProcessing(now, now), Complete(now)],
            "completed-without-started" => [v => v.MarkUploaded(now), Complete(now)],
            "completed-after-timeout" => [v => v.MarkUploaded(now), v => v.StartProcessing(now, now), Fail(now), Complete(now)],
            "failed-after-processing" => [v => v.MarkUploaded(now), v => v.StartProcessing(now, now), Fail(now)],
            "failed-without-started" => [v => v.MarkUploaded(now), Fail(now)],
            "expired" => [v => v.Expire(now)],
            _ => throw new ArgumentOutOfRangeException(nameof(path)),
        };

        // One save per step, as each event is handled in its own transaction.
        foreach (var step in steps)
        {
            await using var db = CreateDb();
            var video = await db.Videos.SingleAsync(v => v.Id == id, Ct);
            step(video).ShouldBeTrue();
            await db.SaveChangesAsync(Ct);
        }

        await using var verify = CreateDb();
        var saved = await verify.Videos.AsNoTracking().SingleAsync(v => v.Id == id, Ct);
        saved.Version.ShouldBe(steps.Length);
        var status = await verify.Database
            .SqlQuery<string>($"SELECT status AS \"Value\" FROM videos WHERE id = {id}")
            .SingleAsync(Ct);
        status.ShouldBe(path switch
        {
            "uploaded" => "UPLOADED",
            "processing" => "PROCESSING",
            "expired" => "EXPIRED",
            _ when path.StartsWith("completed", StringComparison.Ordinal) => "COMPLETED",
            _ => "FAILED",
        });
    }

    [Fact]
    public async Task Concurrent_events_on_the_same_video_cannot_overwrite_each_other()
    {
        var id = await InsertPendingVideoAsync();
        var now = DateTimeOffset.UtcNow;
        await using (var db = CreateDb())
        {
            (await db.Videos.SingleAsync(v => v.Id == id, Ct)).MarkUploaded(now);
            await db.SaveChangesAsync(Ct);
        }

        // Two consumers load the same UPLOADED row: one handles video.processed, the other the reconciler timeout.
        await using var processed = CreateDb();
        await using var timeout = CreateDb();
        var a = await processed.Videos.SingleAsync(v => v.Id == id, Ct);
        var b = await timeout.Videos.SingleAsync(v => v.Id == id, Ct);
        Complete(now)(a).ShouldBeTrue();
        Fail(now)(b).ShouldBeTrue();

        await processed.SaveChangesAsync(Ct);
        await Should.ThrowAsync<DbUpdateConcurrencyException>(() => timeout.SaveChangesAsync(Ct));

        // The losing consumer retries on fresh data: the transition is now a no-op.
        await using var retry = CreateDb();
        var fresh = await retry.Videos.SingleAsync(v => v.Id == id, Ct);
        fresh.Status.ShouldBe(VideoStatus.Completed);
        Fail(now)(fresh).ShouldBeFalse();
        (await retry.SaveChangesAsync(Ct)).ShouldBe(0);
        fresh.Version.ShouldBe(2);
    }

    [Fact]
    public async Task Duplicated_event_does_not_write_or_bump_the_version()
    {
        var id = await InsertPendingVideoAsync();
        var now = DateTimeOffset.UtcNow;
        await using (var db = CreateDb())
        {
            (await db.Videos.SingleAsync(v => v.Id == id, Ct)).MarkUploaded(now).ShouldBeTrue();
            await db.SaveChangesAsync(Ct);
        }

        await using var duplicate = CreateDb();
        var video = await duplicate.Videos.SingleAsync(v => v.Id == id, Ct);
        video.MarkUploaded(now.AddSeconds(1)).ShouldBeFalse();

        (await duplicate.SaveChangesAsync(Ct)).ShouldBe(0);
        video.Version.ShouldBe(1);
        video.UploadedAt!.Value.ShouldBe(now, TimeSpan.FromMilliseconds(1));
    }

    private static Func<Video, bool> Complete(DateTimeOffset now) =>
        v => v.Complete(42, $"results/{v.UserId}/{v.Id}/frames.zip", 4096, now);

    private static Func<Video, bool> Fail(DateTimeOffset now) =>
        v => v.Fail("PROCESSING_TIMEOUT", "Processing took too long.", now);

    private async Task<Guid> InsertPendingVideoAsync()
    {
        var id = Guid.CreateVersion7();
        var userId = Guid.CreateVersion7();
        await using var db = CreateDb();
        db.Videos.Add(Video.CreatePendingUpload(id, userId, "pitch.mp4", "video/mp4", 1024, $"uploads/{userId}/{id}/original.mp4", DateTimeOffset.UtcNow));
        await db.SaveChangesAsync(Ct);
        return id;
    }

    private VideoDbContext CreateDb() => new(new DbContextOptionsBuilder<VideoDbContext>()
        .UseNpgsql(_postgres.GetConnectionString())
        .UseSnakeCaseNamingConvention()
        .Options, TimeProvider.System);
}
