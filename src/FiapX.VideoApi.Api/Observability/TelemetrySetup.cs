using FiapX.VideoApi.Infrastructure.Caching;
using FiapX.VideoApi.Infrastructure.Messaging;
using FiapX.VideoApi.Infrastructure.RateLimiting;
using FiapX.VideoApi.Infrastructure.Reconciliation;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace FiapX.VideoApi.Api.Observability;

/// <summary>OpenTelemetry traces, metrics and logs exported via OTLP (ADR-0015).</summary>
internal static class TelemetrySetup
{
    public static IServiceCollection AddVideoApiTelemetry(this IServiceCollection services, IConfiguration configuration)
    {
        var serviceName = configuration["OTEL_SERVICE_NAME"] ?? "video-api";

        var otel = services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(serviceName))
            .WithTracing(tracing => tracing
                .AddAspNetCoreInstrumentation(o => o.Filter = context => !context.Request.Path.StartsWithSegments("/health", StringComparison.Ordinal))
                .AddHttpClientInstrumentation()
                .AddSource("Npgsql")
                .AddSource(MessagingTelemetry.SourceName))
            .WithMetrics(metrics => metrics
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation()
                .AddMeter("Npgsql")
                .AddMeter(RateLimitMetrics.MeterName)
                .AddMeter(CacheMetrics.MeterName)
                .AddMeter(ReconciliationMetrics.MeterName))
            .WithLogging();

        // Without an endpoint (unit/integration tests, plain `dotnet run`) nothing is exported.
        if (!string.IsNullOrWhiteSpace(configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            otel.UseOtlpExporter();
        }

        return services;
    }
}
