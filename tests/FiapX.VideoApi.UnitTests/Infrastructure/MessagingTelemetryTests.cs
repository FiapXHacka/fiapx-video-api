using System.Diagnostics;
using System.Text.Json;
using FiapX.VideoApi.Infrastructure.Messaging;

namespace FiapX.VideoApi.UnitTests.Infrastructure;

// Activity listeners are process-wide, so these tests do not run in parallel with each other.
[Collection(nameof(MessagingTelemetryTests))]
public sealed class MessagingTelemetryTests
{
    private const string TraceParent = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01";

    private static CloudEvent<JsonElement> Envelope(string? traceParent) => new()
    {
        Id = Guid.Parse("01936f5e-7f00-7aaa-8bbb-ccccdddd0001"),
        Source = "fiapx/video-processor",
        Type = "video.processed",
        Time = DateTimeOffset.UnixEpoch,
        Subject = "01936f5e-7f00-7aaa-8bbb-ccccdddd0002",
        TraceParent = traceParent,
        Data = JsonDocument.Parse("{}").RootElement,
    };

    [Fact]
    public void Without_a_listener_no_activity_is_created()
    {
        using var activity = MessagingTelemetry.StartConsume(Envelope(TraceParent));

        activity.ShouldBeNull();
    }

    [Fact]
    public void Continues_the_producer_trace_and_tags_the_message()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == MessagingTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);

        using var activity = MessagingTelemetry.StartConsume(Envelope(TraceParent));

        activity.ShouldNotBeNull();
        activity.Kind.ShouldBe(ActivityKind.Consumer);
        activity.DisplayName.ShouldBe("video.processed process");
        activity.TraceId.ToString().ShouldBe("4bf92f3577b34da6a3ce929d0e0e4736");
        activity.ParentSpanId.ToString().ShouldBe("00f067aa0ba902b7");
        activity.GetTagItem("messaging.system").ShouldBe("rabbitmq");
        activity.GetTagItem("messaging.message.id").ShouldBe("01936f5e-7f00-7aaa-8bbb-ccccdddd0001");
        activity.GetTagItem("messaging.destination.name").ShouldBe("video.processed");
        activity.GetTagItem("cloudevents.event_subject").ShouldBe("01936f5e-7f00-7aaa-8bbb-ccccdddd0002");
    }

    [Fact]
    public void Starts_a_new_trace_when_the_event_has_no_traceparent()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == MessagingTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);

        using var activity = MessagingTelemetry.StartConsume(Envelope(traceParent: null));

        activity.ShouldNotBeNull();
        activity.ParentSpanId.ShouldBe(default);
    }
}
