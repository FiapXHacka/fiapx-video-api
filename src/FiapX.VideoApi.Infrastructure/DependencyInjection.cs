using FiapX.VideoApi.Application.Messaging;
using FiapX.VideoApi.Application.RateLimiting;
using FiapX.VideoApi.Application.Videos;
using FiapX.VideoApi.Infrastructure.Caching;
using FiapX.VideoApi.Infrastructure.Messaging;
using FiapX.VideoApi.Infrastructure.Persistence;
using FiapX.VideoApi.Infrastructure.RateLimiting;
using FiapX.VideoApi.Infrastructure.Reconciliation;
using FiapX.VideoApi.Infrastructure.Storage;
using FiapX.VideoApi.Infrastructure.Videos;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace FiapX.VideoApi.Infrastructure;

public static class DependencyInjection
{
    public const string ReadyTag = "ready";

    public static IServiceCollection AddVideoApiInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var connectionString = configuration.GetConnectionString("Postgres");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
        }

        services.AddDbContext<VideoDbContext>((sp, options) => options
            .UseNpgsql(connectionString)
            .UseSnakeCaseNamingConvention()
            .AddInterceptors(
                sp.GetRequiredService<VideoListCacheSaveInterceptor>(),
                sp.GetRequiredService<VideoListCacheTransactionInterceptor>()));

        services.AddOptions<RabbitMqOptions>()
            .Bind(configuration.GetSection(RabbitMqOptions.SectionName))
            .Validate(o => System.Uri.TryCreate(o.Uri, UriKind.Absolute, out _), "RabbitMq:Uri must be an absolute amqp:// URI.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.ClientName) && !string.IsNullOrWhiteSpace(o.Exchange) && !string.IsNullOrWhiteSpace(o.DeadLetterExchange), "RabbitMq:ClientName, Exchange and DeadLetterExchange are required.")
            .Validate(o => o.PrefetchCount > 0 && o.ConsumerConcurrency > 0 && o.MaxHandlerAttempts > 0 && o.HandlerRetryDelay >= TimeSpan.Zero, "RabbitMq:PrefetchCount, ConsumerConcurrency and MaxHandlerAttempts must be positive.")
            .ValidateOnStart();
        services.AddOptions<OutboxOptions>()
            .Bind(configuration.GetSection(OutboxOptions.SectionName))
            .Validate(o => o.BatchSize > 0 && o.PollInterval > TimeSpan.Zero && o.MaxBackoff >= o.PollInterval, "Invalid Outbox options.")
            .ValidateOnStart();

        services.AddSingleton<IRabbitMqConnection, RabbitMqConnection>();
        services.AddSingleton<IMessagePublisher, RabbitMqPublisher>();
        services.AddScoped<IOutbox, EfOutbox>();
        services.AddScoped<OutboxProcessor>();
        services.AddSingleton<MessageDispatcher>();
        services.AddHostedService<OutboxRelay>();
        services.AddHostedService<RabbitMqConsumer>();

        // video-api owns the status: the worker's events move the video forward (issue #5).
        services.AddIntegrationEventConsumer<VideoProcessingStartedData, VideoProcessingEvents>(EventTypes.VideoProcessingStarted);
        services.AddIntegrationEventConsumer<VideoProcessedData, VideoProcessingEvents>(EventTypes.VideoProcessed);
        services.AddIntegrationEventConsumer<VideoProcessingFailedData, VideoProcessingEvents>(EventTypes.VideoProcessingFailed);

        AddVideos(services, configuration);
        AddVideoListCache(services, configuration);
        AddRateLimiting(services, configuration);
        AddReconciliation(services, configuration);

        services.AddHealthChecks()
            .AddDbContextCheck<VideoDbContext>("postgres", tags: [ReadyTag])
            // Degraded answers 200: a broker outage must not take every pod out of the load balancer, because the
            // service keeps working without it (system design 2.7). The timeout keeps the probe fast meanwhile.
            .AddCheck<RabbitMqHealthCheck>("rabbitmq", HealthStatus.Degraded, [ReadyTag], TimeSpan.FromSeconds(2));

        return services;
    }

    private static void AddVideos(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<S3Options>()
            .Bind(configuration.GetSection(S3Options.SectionName))
            .Validate(o => !string.IsNullOrWhiteSpace(o.Bucket), "S3:Bucket is required.")
            .Validate(o => string.IsNullOrWhiteSpace(o.AccessKey) == string.IsNullOrWhiteSpace(o.SecretKey), "S3:AccessKey and S3:SecretKey go together.")
            .ValidateOnStart();
        services.AddOptions<UploadPolicy>()
            .Bind(configuration.GetSection(UploadPolicy.SectionName))
            .Validate(o => o.MaxSizeBytes > 0 && o.UrlLifetime > TimeSpan.Zero && o.UrlLifetime <= TimeSpan.FromDays(7) && o.FramesPerSecond > 0, "Invalid Uploads options.")
            .ValidateOnStart();

        services.AddOptions<DownloadPolicy>()
            .Bind(configuration.GetSection(DownloadPolicy.SectionName))
            .Validate(o => o.UrlLifetime > TimeSpan.Zero && o.UrlLifetime <= TimeSpan.FromDays(7), "Invalid Downloads options.")
            .ValidateOnStart();

        services.AddSingleton<S3UploadUrlSigner>();
        services.AddSingleton<IUploadUrlSigner>(sp => sp.GetRequiredService<S3UploadUrlSigner>());
        services.AddSingleton<IDownloadUrlSigner>(sp => sp.GetRequiredService<S3UploadUrlSigner>());
        services.AddScoped<IVideoRepository, EfVideoRepository>();
        services.AddScoped(sp => new CreateVideoHandler(
            sp.GetRequiredService<IVideoRepository>(),
            sp.GetRequiredService<IUploadUrlSigner>(),
            sp.GetRequiredService<IOptions<UploadPolicy>>().Value,
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IObjectStore, S3ObjectStore>();
        services.AddScoped(sp => new DownloadVideoHandler(
            sp.GetRequiredService<IVideoRepository>(),
            sp.GetRequiredService<IDownloadUrlSigner>(),
            sp.GetRequiredService<IOptions<DownloadPolicy>>().Value,
            sp.GetRequiredService<TimeProvider>()));
        services.AddScoped(sp => new CompleteUploadHandler(
            sp.GetRequiredService<IVideoRepository>(),
            sp.GetRequiredService<IObjectStore>(),
            sp.GetRequiredService<IOutbox>(),
            sp.GetRequiredService<IOptions<UploadPolicy>>().Value,
            sp.GetRequiredService<TimeProvider>()));
    }

    private static void AddVideoListCache(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<CacheOptions>()
            .Bind(configuration.GetSection(CacheOptions.SectionName))
            .Validate(o => o.VideoListTtl > TimeSpan.Zero && o.VideoListTtl < TimeSpan.FromHours(1), "Cache:VideoListTtl must be between 0 and 1 h.")
            .ValidateOnStart();
        services.AddSingleton<CacheMetrics>();
        services.AddSingleton<IVideoListCache>(sp => new RedisVideoListCache(
            sp.GetService<IConnectionMultiplexer>(),
            sp.GetRequiredService<IOptions<CacheOptions>>().Value,
            sp.GetRequiredService<CacheMetrics>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<RedisVideoListCache>>()));
        services.AddSingleton<VideoListCacheInvalidation>();
        services.AddSingleton<VideoListCacheSaveInterceptor>();
        services.AddSingleton<VideoListCacheTransactionInterceptor>();
        services.AddScoped<IVideoReader, EfVideoReader>();
        services.AddScoped<ListVideosHandler>();
    }

    private static void AddReconciliation(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<ReconciliationPolicy>()
            .Bind(configuration.GetSection(ReconciliationPolicy.SectionName))
            .ValidateDataAnnotations()
            .Validate(o => o.Interval > TimeSpan.Zero && o.MessageRetention >= TimeSpan.FromDays(1), "Reconciliation:Interval must be positive and MessageRetention at least 1 day.")
            // Each timeout must outlast the step before it (ADR-0007 time budget), or the reconciler fails videos on time.
            .Validate<IOptions<UploadPolicy>>((o, uploads) => o.PendingUploadTimeout > uploads.Value.UrlLifetime, "Reconciliation:PendingUploadTimeout must be longer than Uploads:UrlLifetime.")
            .Validate(o => o.ProcessingTimeout > TimeSpan.FromMinutes(40), "Reconciliation:ProcessingTimeout must be longer than the 40 min x-consumer-timeout of the worker queue.")
            .Validate(o => o.UploadedTimeout >= o.ProcessingTimeout, "Reconciliation:UploadedTimeout must not be shorter than ProcessingTimeout.")
            .ValidateOnStart();
        services.AddSingleton<ReconciliationMetrics>();
        services.AddScoped<VideoReconciliationProcessor>();
        services.AddHostedService<VideoReconciler>();
    }

    private static void AddRateLimiting(IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<RateLimitMetrics>();
        services.AddSingleton<IRateLimiter>(sp => new RedisFixedWindowRateLimiter(
            sp.GetService<IConnectionMultiplexer>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<RateLimitMetrics>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<RedisFixedWindowRateLimiter>>()));

        var redis = configuration.GetConnectionString("Redis");
        if (string.IsNullOrWhiteSpace(redis))
        {
            return; // no Redis: every limit fails open (and is counted as such)
        }

        var options = ConfigurationOptions.Parse(redis);
        options.AbortOnConnectFail = false; // start (and keep serving) while Redis is down; it reconnects in the background
        options.ConnectTimeout = 2000;
        options.SyncTimeout = 500; // a slow Redis must not slow down POST /videos: fail open quickly
        options.AsyncTimeout = 500;
        services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(options));
    }

    /// <summary>Applies pending EF Core migrations (enabled with Database:MigrateOnStartup, e.g. in docker-compose).</summary>
    public static async Task MigrateVideoDatabaseAsync(this IHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<VideoDbContext>();
        await db.MigrateWithLockAsync();
    }
}
