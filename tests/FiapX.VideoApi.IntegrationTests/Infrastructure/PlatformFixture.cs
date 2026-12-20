using System.Collections.Concurrent;
using FiapX.VideoApi.Application.Messaging;
using FiapX.VideoApi.Infrastructure.Messaging;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Amazon.S3;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using FiapX.VideoApi.Infrastructure.Storage;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using Testcontainers.Redis;

namespace FiapX.VideoApi.IntegrationTests.Infrastructure;

/// <summary>
/// Real Postgres and RabbitMQ (Testcontainers) plus the API host. The host registers a test consumer so the
/// RabbitMQ consumer starts; it throws when the video id is <see cref="PoisonVideoId"/>. Tokens are validated
/// against <see cref="FakeIdentity"/> through the JwtBearer backchannel.
/// </summary>
public sealed class PlatformFixture : IAsyncLifetime
{
    public static readonly Guid PoisonVideoId = Guid.Parse("00000000-0000-7000-8000-0000000000ff");

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder(TestImages.Postgres)
        .WithDatabase("video_db")
        .Build();

    private readonly RabbitMqContainer _rabbit = new RabbitMqBuilder(TestImages.RabbitMq).Build();

    private readonly RedisContainer _redis = new RedisBuilder(TestImages.Redis).Build();

    // S3-compatible store used by docker-compose (RustFS; MinIO no longer ships community images).
    private readonly IContainer _s3 = new ContainerBuilder(TestImages.RustFs)
        .WithEnvironment("RUSTFS_ACCESS_KEY", S3AccessKey)
        .WithEnvironment("RUSTFS_SECRET_KEY", S3SecretKey)
        .WithEnvironment("RUSTFS_VOLUMES", "/data")
        .WithEnvironment("RUSTFS_ADDRESS", ":9000")
        .WithPortBinding(9000, true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPath("/health").ForPort(9000)))
        .Build();

    public const string S3Bucket = "fiapx-videos-test";
    private const string S3AccessKey = "fiapx-test";
    private const string S3SecretKey = "fiapx-test-secret";

    public WebApplicationFactory<Program> Factory { get; private set; } = null!;

    public FakeIdentity Identity { get; } = new();

    public ConcurrentQueue<IncomingEvent<VideoProcessedData>> HandledProcessed { get; } = new();

    private int _poisonAttempts;

    public int PoisonAttempts => Volatile.Read(ref _poisonAttempts);

    public string PostgresConnectionString => _postgres.GetConnectionString();

    public string RedisConnectionString => _redis.GetConnectionString();

    public S3Options S3Options => new()
    {
        Bucket = S3Bucket,
        ServiceUrl = $"http://{_s3.Hostname}:{_s3.GetMappedPublicPort(9000)}",
        ForcePathStyle = true,
        AccessKey = S3AccessKey,
        SecretKey = S3SecretKey,
    };

    /// <summary>A client of the test bucket, to inspect what the presigned uploads stored.</summary>
    public AmazonS3Client CreateS3Client() => S3ClientFactory.Create(S3Options, S3Options.ServiceUrl);

    public async ValueTask InitializeAsync()
    {
        await Task.WhenAll(_postgres.StartAsync(), _rabbit.StartAsync(), _redis.StartAsync(), _s3.StartAsync());
        using (var s3 = CreateS3Client())
        {
            await s3.PutBucketAsync(S3Bucket);
        }

        Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:Postgres", _postgres.GetConnectionString());
            builder.UseSetting("RabbitMq:Uri", _rabbit.GetConnectionString());
            builder.UseSetting("Auth:Issuer", FakeIdentity.Issuer);
            builder.UseSetting("Auth:MetadataAddress", FakeIdentity.MetadataAddress);
            builder.UseSetting("Auth:RequireHttpsMetadata", "false");
            builder.UseSetting("RabbitMq:HandlerRetryDelay", "00:00:00.050");
            builder.UseSetting("Database:MigrateOnStartup", "true");
            builder.UseSetting("Outbox:PollInterval", "00:00:00.200");
            builder.UseSetting("ConnectionStrings:Redis", _redis.GetConnectionString());
            builder.UseSetting("S3:Bucket", S3Options.Bucket);
            builder.UseSetting("S3:ServiceUrl", S3Options.ServiceUrl);
            builder.UseSetting("S3:ForcePathStyle", "true");
            builder.UseSetting("S3:AccessKey", S3AccessKey);
            builder.UseSetting("S3:SecretKey", S3SecretKey);
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton(this);
                // Configure (not PostConfigure) so the handler is in place before JwtBearer builds its ConfigurationManager.
                services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme,
                    o => o.BackchannelHttpHandler = Identity.CreateBackchannel());
                services.AddIntegrationEventConsumer<VideoProcessedData, RecordingProcessedHandler>(EventTypes.VideoProcessed);
            });
        });

        // Starts the host: migrations run, the relay and the consumer start.
        _ = Factory.Server;

        // The consumer declares the topology in the background: publishing before that returns NO_ROUTE.
        await Eventually.ReturnsAsync(StatusQueueHasConsumerAsync, ready => ready);
    }

    private async Task<bool> StatusQueueHasConsumerAsync()
    {
        await using var connection = await ConnectToBrokerAsync();
        await using var channel = await connection.CreateChannelAsync();
        try
        {
            return (await channel.QueueDeclarePassiveAsync(RabbitMqTopology.StatusQueue)).ConsumerCount > 0;
        }
        catch (OperationInterruptedException)
        {
            return false; // The queue does not exist yet.
        }
    }

    public async Task<IConnection> ConnectToBrokerAsync() =>
        await new ConnectionFactory { Uri = new Uri(_rabbit.GetConnectionString()) }.CreateConnectionAsync();

    public async ValueTask DisposeAsync()
    {
        if (Factory is not null)
        {
            await Factory.DisposeAsync();
        }

        await _rabbit.DisposeAsync();
        await _postgres.DisposeAsync();
        await _redis.DisposeAsync();
        await _s3.DisposeAsync();
        Identity.Dispose();
    }

    internal sealed class RecordingProcessedHandler(PlatformFixture fixture) : IIntegrationEventConsumer<VideoProcessedData>
    {
        public Task HandleAsync(IncomingEvent<VideoProcessedData> message, CancellationToken cancellationToken)
        {
            if (message.Data.VideoId == PoisonVideoId)
            {
                Interlocked.Increment(ref fixture._poisonAttempts);
                throw new InvalidOperationException("poison message for the DLQ test");
            }

            fixture.HandledProcessed.Enqueue(message);
            return Task.CompletedTask;
        }
    }
}

/// <summary>Images pinned by the alignment spec (same broker and database versions as docker-compose).</summary>
internal static class TestImages
{
    public const string Postgres = "postgres:17.12-alpine";
    public const string RabbitMq = "rabbitmq:4.2.9-management";
    public const string Redis = "redis:7.4.12-alpine";
    public const string RustFs = "rustfs/rustfs:1.0.7";
}

[CollectionDefinition(Name)]
public sealed class PlatformTests : ICollectionFixture<PlatformFixture>
{
    public const string Name = "platform";
}

internal static class Eventually
{
    public static async Task<T> ReturnsAsync<T>(Func<Task<T>> probe, Func<T, bool> done, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        while (true)
        {
            var value = await probe();
            if (done(value))
            {
                return value;
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Condition not met in time; last value: {value}");
            }

            await Task.Delay(200);
        }
    }
}
