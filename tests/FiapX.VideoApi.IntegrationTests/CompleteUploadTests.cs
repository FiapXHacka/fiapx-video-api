using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FiapX.VideoApi.Application.Messaging;
using FiapX.VideoApi.Domain.Videos;
using FiapX.VideoApi.Infrastructure.Persistence;
using FiapX.VideoApi.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;

namespace FiapX.VideoApi.IntegrationTests;

/// <summary><c>POST /videos/{id}/upload-complete</c>: real upload to RustFS, real HEAD, outbox and relay to RabbitMQ.</summary>
[Collection(PlatformTests.Name)]
public sealed class CompleteUploadTests(PlatformFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Created(string User, Guid VideoId, Uri UploadUrl);

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string token, HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await client.SendAsync(request, Ct);
    }

    private string Token(string user) => fixture.Identity.CreateToken(subject: user);

    private async Task<Created> CreateAsync(HttpClient client, int size = 2048)
    {
        var user = Guid.CreateVersion7().ToString("D");
        using var response = await SendAsync(client, Token(user), HttpMethod.Post, "/videos",
            new { fileName = "Aula 01.mp4", contentType = "video/mp4", sizeBytes = size });
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement;
        return new Created(user, body.GetProperty("videoId").GetGuid(), new Uri(body.GetProperty("uploadUrl").GetString()!));
    }

    private static async Task UploadAsync(Created video, int size = 2048)
    {
        using var http = new HttpClient();
        using var content = new ByteArrayContent(new byte[size]);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse("video/mp4");
        using var put = await http.PutAsync(video.UploadUrl, content, Ct);
        put.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private Task<HttpResponseMessage> ConfirmAsync(HttpClient client, Created video, string? asUser = null) =>
        SendAsync(client, Token(asUser ?? video.User), HttpMethod.Post, $"/videos/{video.VideoId}/upload-complete");

    private static async Task<(VideoStatus Status, int Events)> StoredAsync(IServiceProvider services, Guid videoId)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<VideoDbContext>();
        var status = await db.Videos.Where(v => v.Id == videoId).Select(v => v.Status).SingleAsync(Ct);
        var subject = videoId.ToString();
        var events = await db.Database.SqlQuery<int>(
                $"SELECT count(*)::int AS \"Value\" FROM outbox_messages WHERE type = {EventTypes.VideoUploaded} AND payload->>'subject' = {subject}")
            .SingleAsync(Ct);
        return (status, events);
    }

    [Fact]
    public async Task Confirms_the_upload_and_publishes_video_uploaded()
    {
        await using var connection = await fixture.ConnectToBrokerAsync();
        await using var channel = await connection.CreateChannelAsync(cancellationToken: Ct);
        var probe = await channel.QueueDeclareAsync(queue: "", durable: false, exclusive: true, autoDelete: true, cancellationToken: Ct);
        await channel.QueueBindAsync(probe.QueueName, "fiapx.events", EventTypes.VideoUploaded, cancellationToken: Ct);
        using var client = fixture.Factory.CreateClient();
        var video = await CreateAsync(client);
        await UploadAsync(video);

        using var response = await ConfirmAsync(client, video);

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(Ct));
        response.Headers.Location!.ToString().ShouldBe($"/videos/{video.VideoId}");
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement;
        body.GetProperty("status").GetString().ShouldBe("UPLOADED");
        (await StoredAsync(fixture.Factory.Services, video.VideoId)).ShouldBe((VideoStatus.Uploaded, 1));

        // The relay publishes it with confirms; other tests also confirm uploads, so look for this video.
        var data = await Eventually.ReturnsAsync(
            async () =>
            {
                var delivery = await channel.BasicGetAsync(probe.QueueName, autoAck: true, Ct);
                if (delivery is null)
                {
                    return (JsonElement?)null;
                }

                var root = JsonDocument.Parse(Encoding.UTF8.GetString(delivery.Body.Span)).RootElement;
                return root.GetProperty("subject").GetString() == video.VideoId.ToString() ? root.GetProperty("data") : null;
            },
            d => d is not null);
        data!.Value.GetProperty("userId").GetString().ShouldBe(video.User);
        data.Value.GetProperty("sizeBytes").GetInt64().ShouldBe(2048);
        data.Value.GetProperty("storage").GetProperty("bucket").GetString().ShouldBe(PlatformFixture.S3Bucket);
        data.Value.GetProperty("storage").GetProperty("key").GetString().ShouldBe($"uploads/{video.User}/{video.VideoId}/original.mp4");
        data.Value.GetProperty("options").GetProperty("fps").GetDouble().ShouldBe(1);
    }

    [Fact]
    public async Task Without_the_object_it_is_a_conflict_and_nothing_is_queued()
    {
        using var client = fixture.Factory.CreateClient();
        var video = await CreateAsync(client);

        using var response = await ConfirmAsync(client, video);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await StoredAsync(fixture.Factory.Services, video.VideoId)).ShouldBe((VideoStatus.PendingUpload, 0));
    }

    [Fact]
    public async Task Another_users_video_is_not_found()
    {
        using var client = fixture.Factory.CreateClient();
        var video = await CreateAsync(client);
        await UploadAsync(video);

        using var response = await ConfirmAsync(client, video, asUser: Guid.CreateVersion7().ToString("D"));

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await StoredAsync(fixture.Factory.Services, video.VideoId)).ShouldBe((VideoStatus.PendingUpload, 0));
    }

    [Fact]
    public async Task Concurrent_and_repeated_confirmations_queue_the_video_once()
    {
        using var client = fixture.Factory.CreateClient();
        var video = await CreateAsync(client);
        await UploadAsync(video);

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => ConfirmAsync(client, video)));
        using var again = await ConfirmAsync(client, video);

        foreach (var response in responses.Append(again))
        {
            response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
            response.Dispose();
        }

        (await StoredAsync(fixture.Factory.Services, video.VideoId)).ShouldBe((VideoStatus.Uploaded, 1));
    }

    [Fact]
    public async Task A_broker_outage_does_not_block_the_confirmation()
    {
        // Nothing listens on port 1: the relay cannot publish, but the event waits in the outbox.
        await using var factory = fixture.Factory.WithWebHostBuilder(builder =>
            builder.UseSetting("RabbitMq:Uri", "amqp://guest:guest@127.0.0.1:1/"));
        using var client = factory.CreateClient();
        var video = await CreateAsync(client);
        await UploadAsync(video);

        using var response = await ConfirmAsync(client, video);

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await StoredAsync(factory.Services, video.VideoId)).ShouldBe((VideoStatus.Uploaded, 1));
    }
}
