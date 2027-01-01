using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FiapX.VideoApi.Domain.Videos;
using FiapX.VideoApi.Infrastructure.Persistence;
using FiapX.VideoApi.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace FiapX.VideoApi.IntegrationTests;

/// <summary><c>GET /videos</c> and <c>GET /videos/{id}</c> against Postgres and Redis: isolation, paging, cache and invalidation.</summary>
[Collection(PlatformTests.Name)]
public sealed class ListVideosTests(PlatformFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Base = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Adds videos through the app's DbContext (with its cache interceptors); the n-th one is n minutes newer.</summary>
    private static async Task<List<Guid>> SeedAsync(IServiceProvider services, Guid userId, params VideoStatus[] statuses)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<VideoDbContext>();
        var ids = new List<Guid>();
        for (var i = 0; i < statuses.Length; i++)
        {
            var id = Guid.CreateVersion7();
            var created = Base.AddMinutes(i);
            var video = Video.CreatePendingUpload(id, userId, $"video-{i}.mp4", "video/mp4", 100, $"uploads/{userId}/{id}/original.mp4", created);
            Advance(video, statuses[i], created);
            db.Videos.Add(video);
            ids.Add(id);
        }

        await db.SaveChangesAsync(Ct);
        return ids;
    }

    private static void Advance(Video video, VideoStatus status, DateTimeOffset at)
    {
        if (status == VideoStatus.PendingUpload)
        {
            return;
        }

        video.MarkUploaded(at);
        switch (status)
        {
            case VideoStatus.Processing:
                video.StartProcessing(at, at);
                break;
            case VideoStatus.Completed:
                video.Complete(5, $"results/{video.UserId}/{video.Id}/frames.zip", 10, at.AddMinutes(1));
                break;
            case VideoStatus.Failed:
                video.Fail("INVALID_VIDEO", "O arquivo enviado não é um vídeo válido", at.AddMinutes(1));
                break;
        }
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> GetAsync(Guid userId, string path, WebApplicationFactory<Program>? factory = null)
    {
        using var client = (factory ?? fixture.Factory).CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", fixture.Identity.CreateToken(subject: userId.ToString("D")));
        using var response = await client.SendAsync(request, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private static List<string> Statuses(JsonElement page) =>
        [.. page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("status").GetString()!)];

    [Fact]
    public async Task A_user_never_sees_another_users_videos()
    {
        var (alice, bob) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var aliceVideos = await SeedAsync(fixture.Factory.Services, alice, VideoStatus.Completed, VideoStatus.Processing);
        var bobVideos = await SeedAsync(fixture.Factory.Services, bob, VideoStatus.Failed);

        var (_, page) = await GetAsync(alice, "/videos");
        page.GetProperty("total").GetInt32().ShouldBe(2);
        page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).ShouldBe(aliceVideos, ignoreOrder: true);

        (await GetAsync(alice, $"/videos/{bobVideos[0]}")).Status.ShouldBe(HttpStatusCode.NotFound);
        (await GetAsync(bob, $"/videos/{aliceVideos[0]}")).Status.ShouldBe(HttpStatusCode.NotFound);
        var (status, detail) = await GetAsync(bob, $"/videos/{bobVideos[0]}");
        status.ShouldBe(HttpStatusCode.OK);
        detail.GetProperty("status").GetString().ShouldBe("FAILED");
        detail.GetProperty("errorCode").GetString().ShouldBe("INVALID_VIDEO");
        detail.GetProperty("downloadUrl").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task Pages_are_newest_first_and_can_be_filtered_by_status()
    {
        var user = Guid.CreateVersion7();
        var ids = await SeedAsync(fixture.Factory.Services, user,
            VideoStatus.Completed, VideoStatus.Failed, VideoStatus.Processing, VideoStatus.Completed, VideoStatus.PendingUpload);

        var (_, first) = await GetAsync(user, "/videos?page=1&pageSize=2");
        var (_, last) = await GetAsync(user, "/videos?page=3&pageSize=2");
        var (_, completed) = await GetAsync(user, "/videos?status=completed");

        first.GetProperty("total").GetInt32().ShouldBe(5);
        first.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).ShouldBe([ids[4], ids[3]]);
        last.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).ShouldBe([ids[0]]);
        Statuses(completed).ShouldBe(["COMPLETED", "COMPLETED"]);
        completed.GetProperty("items")[0].GetProperty("completedAt").ValueKind.ShouldBe(JsonValueKind.String);
    }

    [Theory]
    [InlineData("/videos?pageSize=51", "pageSize")]
    [InlineData("/videos?page=0", "page")]
    [InlineData("/videos?status=DONE", "status")]
    public async Task Invalid_paging_or_status_is_refused(string path, string field)
    {
        var (status, body) = await GetAsync(Guid.CreateVersion7(), path);

        status.ShouldBe(HttpStatusCode.BadRequest);
        body.GetProperty("errors").TryGetProperty(field, out _).ShouldBeTrue();
    }

    [Fact]
    public async Task The_list_is_cached_and_a_committed_status_change_invalidates_it()
    {
        var user = Guid.CreateVersion7();
        var id = (await SeedAsync(fixture.Factory.Services, user, VideoStatus.Uploaded))[0];
        Statuses((await GetAsync(user, "/videos")).Body).ShouldBe(["UPLOADED"]);

        // A write that bypasses EF (so nothing invalidates) is not seen while the page is cached: proof of the cache.
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<VideoDbContext>().Database
                .ExecuteSqlAsync($"UPDATE videos SET original_file_name = 'renamed.mp4' WHERE id = {id}", Ct);
        }

        (await GetAsync(user, "/videos")).Body.GetProperty("items")[0].GetProperty("fileName").GetString().ShouldBe("video-0.mp4");

        // A status change saved by the app invalidates the user's pages.
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<VideoDbContext>();
            var video = await db.Videos.SingleAsync(v => v.Id == id, Ct);
            video.StartProcessing(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
            await db.SaveChangesAsync(Ct);
        }

        var (_, page) = await GetAsync(user, "/videos");
        Statuses(page).ShouldBe(["PROCESSING"]);
        page.GetProperty("items")[0].GetProperty("fileName").GetString().ShouldBe("renamed.mp4");
    }

    [Fact]
    public async Task Inside_a_transaction_the_cache_is_invalidated_only_on_commit()
    {
        var user = Guid.CreateVersion7();
        var id = (await SeedAsync(fixture.Factory.Services, user, VideoStatus.Uploaded))[0];

        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<VideoDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(Ct);
        var video = await db.Videos.SingleAsync(v => v.Id == id, Ct);
        video.StartProcessing(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync(Ct);

        // Saved but not committed: another request reads (and caches) the committed state.
        Statuses((await GetAsync(user, "/videos")).Body).ShouldBe(["UPLOADED"]);

        await transaction.CommitAsync(Ct);

        Statuses((await GetAsync(user, "/videos")).Body).ShouldBe(["PROCESSING"]);
    }

    [Fact]
    public async Task Creating_a_video_shows_up_in_the_list_at_once()
    {
        var user = Guid.CreateVersion7();
        (await GetAsync(user, "/videos")).Body.GetProperty("total").GetInt32().ShouldBe(0); // cached empty page

        using var client = fixture.Factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/videos", UriKind.Relative))
        {
            Content = JsonContent.Create(new { fileName = "nova.mp4", contentType = "video/mp4", sizeBytes = 10 }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", fixture.Identity.CreateToken(subject: user.ToString("D")));
        using var created = await client.SendAsync(request, Ct);
        created.StatusCode.ShouldBe(HttpStatusCode.Created);

        var (_, page) = await GetAsync(user, "/videos");
        page.GetProperty("total").GetInt32().ShouldBe(1);
        Statuses(page).ShouldBe(["PENDING_UPLOAD"]);
    }

    [Fact]
    public async Task Pages_are_stored_in_redis_with_the_30_second_ttl()
    {
        var user = Guid.CreateVersion7();
        await SeedAsync(fixture.Factory.Services, user, VideoStatus.Completed);
        await GetAsync(user, "/videos");

        await using var redis = await ConnectionMultiplexer.ConnectAsync(fixture.RedisConnectionString);
        var server = redis.GetServer(redis.GetEndPoints()[0]);
        var key = server.Keys(pattern: $"videos:user:{user:D}:g*:page:*").ShouldHaveSingleItem();
        var ttl = await redis.GetDatabase().KeyTimeToLiveAsync(key);
        ttl!.Value.ShouldBeInRange(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task With_redis_down_the_list_still_works()
    {
        await using var factory = fixture.Factory.WithWebHostBuilder(builder =>
            builder.UseSetting("ConnectionStrings:Redis", "127.0.0.1:1,connectTimeout=200"));
        var user = Guid.CreateVersion7();
        await SeedAsync(factory.Services, user, VideoStatus.Processing, VideoStatus.Completed);

        var (status, page) = await GetAsync(user, "/videos", factory);

        status.ShouldBe(HttpStatusCode.OK);
        Statuses(page).ShouldBe(["COMPLETED", "PROCESSING"]);
    }
}
