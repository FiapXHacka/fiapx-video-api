using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Amazon.S3.Model;
using FiapX.VideoApi.Domain.Videos;
using FiapX.VideoApi.Infrastructure.Persistence;
using FiapX.VideoApi.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace FiapX.VideoApi.IntegrationTests;

/// <summary><c>GET /videos/{id}/download</c> and <c>/download-url</c>: the presigned URL is opened on RustFS and the real zip comes back.</summary>
[Collection(PlatformTests.Name)]
public sealed class DownloadVideoTests(PlatformFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A video of a new user in the given state; COMPLETED ones get a zip in the bucket.</summary>
    private async Task<(string User, Guid VideoId, byte[] Zip)> SeedAsync(VideoStatus status)
    {
        var userId = Guid.CreateVersion7();
        var videoId = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;
        var video = Video.CreatePendingUpload(videoId, userId, "Aula de Ação.mp4", "video/mp4", 4096, $"uploads/{userId}/{videoId}/original.mp4", now);
        var zip = new byte[3000];
        Random.Shared.NextBytes(zip);
        var resultKey = $"results/{userId}/{videoId}/frames.zip";
        if (status is VideoStatus.Uploaded or VideoStatus.Completed)
        {
            video.MarkUploaded(now);
        }

        if (status == VideoStatus.Completed)
        {
            video.Complete(3, resultKey, zip.Length, now);
            using var s3 = fixture.CreateS3Client();
            using var body = new MemoryStream(zip);
            await s3.PutObjectAsync(new PutObjectRequest
            {
                BucketName = PlatformFixture.S3Bucket, Key = resultKey, InputStream = body, ContentType = "application/zip",
            }, Ct);
        }

        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<VideoDbContext>();
        db.Videos.Add(video);
        await db.SaveChangesAsync(Ct);
        return (userId.ToString("D"), videoId, zip);
    }

    private async Task<HttpResponseMessage> DownloadAsync(string user, Guid videoId, string route = "download")
    {
        using var client = fixture.Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"/videos/{videoId}/{route}", UriKind.Relative));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", fixture.Identity.CreateToken(subject: user));
        return await client.SendAsync(request, Ct);
    }

    [Fact]
    public async Task A_completed_video_redirects_to_its_zip_in_the_object_store()
    {
        var (user, videoId, zip) = await SeedAsync(VideoStatus.Completed);

        using var response = await DownloadAsync(user, videoId);

        response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        var location = response.Headers.Location!;
        // About 5 min: the SDK rounds the lifetime up from the signing instant (seen 299 to 301 s).
        var expires = System.Web.HttpUtility.ParseQueryString(location.Query)["X-Amz-Expires"];
        int.Parse(expires!, System.Globalization.CultureInfo.InvariantCulture).ShouldBeInRange(295, 305, location.Query);

        // The client follows the redirect without the API's token: the signature is the authorization.
        using var http = new HttpClient();
        using var file = await http.GetAsync(location, Ct);
        file.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await file.Content.ReadAsByteArrayAsync(Ct)).ShouldBe(zip);
        var disposition = file.Content.Headers.ContentDisposition!;
        disposition.DispositionType.ShouldBe("attachment");
        disposition.FileNameStar.ShouldBe("frames-Aula de Ação.zip");
    }

    [Fact]
    public async Task The_download_url_of_a_completed_video_comes_in_the_body()
    {
        var (user, videoId, zip) = await SeedAsync(VideoStatus.Completed);

        using var response = await DownloadAsync(user, videoId, "download-url");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement;
        body.GetProperty("expiresAt").GetDateTimeOffset().ShouldBe(DateTimeOffset.UtcNow.AddMinutes(5), TimeSpan.FromSeconds(30));

        using var http = new HttpClient();
        (await http.GetByteArrayAsync(new Uri(body.GetProperty("url").GetString()!), Ct)).ShouldBe(zip);
    }

    [Theory]
    [InlineData("download", VideoStatus.PendingUpload, "PENDING_UPLOAD")]
    [InlineData("download", VideoStatus.Uploaded, "UPLOADED")]
    [InlineData("download-url", VideoStatus.Uploaded, "UPLOADED")]
    public async Task Before_completion_it_is_a_conflict_with_the_current_status(string route, VideoStatus status, string expected)
    {
        var (user, videoId, _) = await SeedAsync(status);

        using var response = await DownloadAsync(user, videoId, route);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement;
        body.GetProperty("status").GetString().ShouldBe(expected);
    }

    [Theory]
    [InlineData("download")]
    [InlineData("download-url")]
    public async Task Another_users_video_is_not_found(string route)
    {
        var (_, videoId, _) = await SeedAsync(VideoStatus.Completed);

        using var response = await DownloadAsync(Guid.CreateVersion7().ToString("D"), videoId, route);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task The_download_url_requires_a_token()
    {
        using var client = fixture.Factory.CreateClient();

        using var response = await client.GetAsync(new Uri($"/videos/{Guid.CreateVersion7()}/download-url", UriKind.Relative), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }
}
