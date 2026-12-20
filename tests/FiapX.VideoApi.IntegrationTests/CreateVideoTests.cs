using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Amazon.S3.Model;
using FiapX.VideoApi.Domain.Videos;
using FiapX.VideoApi.Infrastructure.Persistence;
using FiapX.VideoApi.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FiapX.VideoApi.IntegrationTests;

/// <summary><c>POST /videos</c> against Postgres, Redis and an S3-compatible store (RustFS), with real uploads.</summary>
[Collection(PlatformTests.Name)]
public sealed class CreateVideoTests(PlatformFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string NewUser() => Guid.CreateVersion7().ToString("D");

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string token, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/videos", UriKind.Relative))
        {
            Content = JsonContent.Create(body),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await client.SendAsync(request, Ct);
    }

    private async Task<HttpResponseMessage> PostAsync(string user, object body)
    {
        using var client = fixture.Factory.CreateClient();
        return await PostAsync(client, fixture.Identity.CreateToken(subject: user), body);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement;

    private static async Task<HttpResponseMessage> UploadAsync(Uri url, byte[] bytes, string contentType)
    {
        using var http = new HttpClient();
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        return await http.PutAsync(url, content, Ct);
    }

    [Fact]
    public async Task Creates_the_video_and_the_presigned_url_accepts_the_declared_upload()
    {
        var user = NewUser();
        var bytes = new byte[4096];
        Random.Shared.NextBytes(bytes);

        using var response = await PostAsync(user, new { fileName = "Aula 01.MP4", contentType = "video/mp4", sizeBytes = bytes.Length });

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var body = await JsonAsync(response);
        var videoId = body.GetProperty("videoId").GetGuid();
        var uploadUrl = new Uri(body.GetProperty("uploadUrl").GetString()!);
        var expiresAt = body.GetProperty("expiresAt").GetDateTimeOffset();
        response.Headers.Location!.ToString().ShouldBe($"/videos/{videoId}");
        expiresAt.ShouldBeInRange(DateTimeOffset.UtcNow.AddMinutes(14), DateTimeOffset.UtcNow.AddMinutes(16));

        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var video = await scope.ServiceProvider.GetRequiredService<VideoDbContext>().Videos.SingleAsync(v => v.Id == videoId, Ct);
            video.Status.ShouldBe(VideoStatus.PendingUpload);
            video.UserId.ShouldBe(Guid.Parse(user));
            video.OriginalFileName.ShouldBe("Aula 01.MP4");
            video.SizeBytes.ShouldBe(bytes.Length);
            video.StorageKey.ShouldBe($"uploads/{user}/{videoId}/original.mp4");
        }

        using var put = await UploadAsync(uploadUrl, bytes, "video/mp4");
        put.StatusCode.ShouldBe(HttpStatusCode.OK, await put.Content.ReadAsStringAsync(Ct));

        using var s3 = fixture.CreateS3Client();
        var stored = await s3.GetObjectMetadataAsync(PlatformFixture.S3Bucket, $"uploads/{user}/{videoId}/original.mp4", Ct);
        stored.ContentLength.ShouldBe(bytes.Length);
        stored.Headers.ContentType.ShouldBe("video/mp4");
    }

    public static TheoryData<string, int, string> RefusedUploads() => new()
    {
        { "video/quicktime", 1024, "another content type" },
        { "video/mp4", 2048, "another size" },
    };

    [Theory]
    [MemberData(nameof(RefusedUploads))]
    public async Task The_presigned_url_refuses_an_upload_different_from_the_declared_one(string contentType, int size, string because)
    {
        using var response = await PostAsync(NewUser(), new { fileName = "aula.mp4", contentType = "video/mp4", sizeBytes = 1024 });
        var uploadUrl = new Uri((await JsonAsync(response)).GetProperty("uploadUrl").GetString()!);

        using var put = await UploadAsync(uploadUrl, new byte[size], contentType);

        put.StatusCode.ShouldBe(HttpStatusCode.Forbidden, because);
    }

    public static TheoryData<object, string> InvalidRequests() => new()
    {
        { new { fileName = "aula.exe", contentType = "video/mp4", sizeBytes = 10 }, "fileName" },
        { new { fileName = "", contentType = "video/mp4", sizeBytes = 10 }, "fileName" },
        { new { fileName = "../../etc/aula.mp4", contentType = "video/mp4", sizeBytes = 10 }, "fileName" },
        { new { fileName = "aula.mp4", contentType = "application/pdf", sizeBytes = 10 }, "contentType" },
        { new { fileName = "aula.mp4", contentType = "video/mp4", sizeBytes = 0 }, "sizeBytes" },
        { new { fileName = "aula.mp4", contentType = "video/mp4", sizeBytes = 500L * 1024 * 1024 + 1 }, "sizeBytes" },
        { new { fileName = "aula.mp4", contentType = "video/mp4" }, "sizeBytes" },
    };

    [Theory]
    [MemberData(nameof(InvalidRequests))]
    public async Task Invalid_requests_are_refused_with_the_field_in_error(object request, string field)
    {
        using var response = await PostAsync(NewUser(), request);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await JsonAsync(response)).GetProperty("errors").TryGetProperty(field, out _).ShouldBeTrue();
    }

    [Fact]
    public async Task The_limit_is_500_megabytes_inclusive()
    {
        using var response = await PostAsync(NewUser(), new { fileName = "aula.mkv", contentType = "video/x-matroska", sizeBytes = 500L * 1024 * 1024 });

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    [Fact]
    public async Task Requires_a_token()
    {
        using var client = fixture.Factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/videos", new { fileName = "aula.mp4", contentType = "video/mp4", sizeBytes = 10 }, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task The_31st_creation_in_the_window_is_refused_per_user()
    {
        var user = NewUser();
        var request = new { fileName = "aula.mp4", contentType = "video/mp4", sizeBytes = 10 };
        using var client = fixture.Factory.CreateClient();
        var token = fixture.Identity.CreateToken(subject: user);

        // A fixed window may roll over in the middle; then the 31st call starts a new one and is allowed.
        // Keep calling until a refusal: it must come after exactly 30 allowed calls of the same window.
        HttpResponseMessage? refused = null;
        for (var calls = 0; calls < 61 && refused is null; calls++)
        {
            var response = await PostAsync(client, token, request);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                refused = response;
            }
            else
            {
                response.StatusCode.ShouldBe(HttpStatusCode.Created);
                response.Dispose();
            }
        }

        refused.ShouldNotBeNull();
        using (refused)
        {
            refused.Headers.RetryAfter!.Delta!.Value.ShouldBeInRange(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(60));
            (await JsonAsync(refused)).GetProperty("status").GetInt32().ShouldBe(429);
        }

        // Another user is not affected.
        using var other = await PostAsync(NewUser(), request);
        other.StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    [Fact]
    public async Task Fails_open_when_redis_is_down()
    {
        // Nothing listens on port 1: every call to Redis fails, and the limit must not block the uploads.
        await using var factory = fixture.Factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:Redis", "127.0.0.1:1,connectTimeout=200");
            builder.UseSetting("RateLimiting:CreateVideo:PermitLimit", "1");
        });
        using var client = factory.CreateClient();
        var token = fixture.Identity.CreateToken(subject: NewUser());

        for (var i = 0; i < 3; i++)
        {
            using var response = await PostAsync(client, token, new { fileName = "aula.mov", contentType = "video/quicktime", sizeBytes = 10 });
            response.StatusCode.ShouldBe(HttpStatusCode.Created);
        }
    }
}
