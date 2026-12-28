using System.Text.Json.Nodes;
using FiapX.VideoApi.Application.Messaging;
using FiapX.VideoApi.Application.Videos;
using FiapX.VideoApi.Domain.Videos;
using FiapX.VideoApi.Infrastructure.Messaging;
using FiapX.VideoApi.UnitTests.Application;

namespace FiapX.VideoApi.UnitTests.Contracts;

/// <summary>The video.processing-failed the reconciler enqueues (consumed by notification-service), against the contract.</summary>
public sealed class VideoProcessingFailedContractTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 27, 10, 0, 0, TimeSpan.Zero);

    private static string PublishedPayload()
    {
        var video = Video.CreatePendingUpload(
            Guid.CreateVersion7(), Guid.CreateVersion7(), "aula.mp4", "video/mp4", 1024, "uploads/u/v/original.mp4", Now.AddDays(-1));
        video.MarkUploaded(Now.AddDays(-1));
        var outbox = new FakeOutbox();

        VideoReconciliation.Reconcile(video, new ReconciliationPolicy(), Now, outbox).ShouldBe(ReconcileOutcome.TimedOut);

        var (type, subject, data) = outbox.Messages.ShouldHaveSingleItem();
        return OutboxMessageFactory.Create(type, subject, (VideoProcessingFailedData)data, "fiapx/video-api", Now, null).Payload;
    }

    [Fact]
    public void The_timeout_event_matches_the_contract()
    {
        var results = AsyncApiContract.Validate("VideoProcessingFailed", PublishedPayload());

        results.IsValid.ShouldBeTrue(AsyncApiContract.Describe(results));
    }

    [Fact]
    public void The_attempt_is_left_out_instead_of_sent_as_null()
    {
        // attempt is an optional integer: "attempt": null would break the schema.
        JsonNode.Parse(PublishedPayload())!["data"]!.AsObject().ContainsKey("attempt").ShouldBeFalse();
    }

    [Fact]
    public void An_unknown_error_code_is_refused()
    {
        var payload = JsonNode.Parse(PublishedPayload())!;
        payload["data"]!["errorCode"] = "TIMEOUT";

        AsyncApiContract.Validate("VideoProcessingFailed", payload.ToJsonString()).IsValid.ShouldBeFalse();
    }
}
