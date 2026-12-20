using System.Text.Json.Nodes;
using FiapX.VideoApi.Application.Messaging;
using FiapX.VideoApi.Application.Videos;
using FiapX.VideoApi.Domain.Videos;
using FiapX.VideoApi.Infrastructure.Messaging;
using FiapX.VideoApi.UnitTests.Application;
using Microsoft.Extensions.Time.Testing;

namespace FiapX.VideoApi.UnitTests.Contracts;

/// <summary>The video.uploaded that CompleteUploadHandler enqueues, serialized as the outbox stores it, against the contract.</summary>
public sealed class VideoUploadedContractTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);

    private static async Task<string> PublishedPayloadAsync()
    {
        var userId = Guid.CreateVersion7();
        var videoId = Guid.CreateVersion7();
        var key = CreateVideoHandler.StorageKey(userId, videoId, "mp4");
        var videos = new FakeRepository();
        var objects = new FakeObjectStore();
        var outbox = new FakeOutbox();
        videos.Add(Video.CreatePendingUpload(videoId, userId, "Aula 01.mp4", "video/mp4", 4096, key, Now));
        objects.Objects[key] = 4096;

        await new CompleteUploadHandler(videos, objects, outbox, new UploadPolicy(), new FakeTimeProvider(Now))
            .HandleAsync(new CompleteUploadCommand(userId, videoId), CancellationToken.None);

        var (type, subject, data) = outbox.Messages.ShouldHaveSingleItem();
        return OutboxMessageFactory.Create(type, subject, (VideoUploadedData)data, "fiapx/video-api", Now,
            "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01").Payload;
    }

    [Fact]
    public async Task The_published_video_uploaded_matches_the_contract()
    {
        var results = AsyncApiContract.Validate("VideoUploaded", await PublishedPayloadAsync());

        results.IsValid.ShouldBeTrue(AsyncApiContract.Describe(results));
    }

    // Guards the guard: a validator that accepts anything would make the test above meaningless.
    [Theory]
    [InlineData("storage")]
    [InlineData("options")]
    [InlineData("sizeBytes")]
    public async Task A_payload_without_a_required_field_is_refused(string field)
    {
        var payload = JsonNode.Parse(await PublishedPayloadAsync())!;
        payload["data"]!.AsObject().Remove(field);

        AsyncApiContract.Validate("VideoUploaded", payload.ToJsonString()).IsValid.ShouldBeFalse();
    }

    [Fact]
    public async Task A_payload_with_another_dataschema_is_refused()
    {
        var payload = JsonNode.Parse(await PublishedPayloadAsync())!;
        payload["dataschema"] = "fiapx/video.uploaded/v2";

        AsyncApiContract.Validate("VideoUploaded", payload.ToJsonString()).IsValid.ShouldBeFalse();
    }

    [Fact]
    public void Numeric_keywords_keep_their_type()
    {
        // video.processed requires frameCount >= 1: only true if "minimum: 1" was read as a number.
        const string processed = """
            {"specversion":"1.0","id":"0193a1b2-0000-7000-8000-00000000abcd","source":"fiapx/video-processor",
             "type":"video.processed","time":"2026-12-20T10:00:00Z","subject":"01936f5e-7f00-7aaa-8bbb-ccccdddd0001",
             "dataschema":"fiapx/video.processed/v1","datacontenttype":"application/json",
             "data":{"videoId":"01936f5e-7f00-7aaa-8bbb-ccccdddd0001","userId":"01936f50-0000-7000-8000-000000000042",
                     "frameCount":0,"result":{"bucket":"b","key":"k"}}}
            """;

        AsyncApiContract.Validate("VideoProcessed", processed).IsValid.ShouldBeFalse();
    }
}
