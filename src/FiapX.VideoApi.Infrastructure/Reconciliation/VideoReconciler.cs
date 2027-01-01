using System.Diagnostics.Metrics;
using FiapX.VideoApi.Application.Messaging;
using FiapX.VideoApi.Application.Videos;
using FiapX.VideoApi.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FiapX.VideoApi.Infrastructure.Reconciliation;

internal sealed record ReconciliationResult(int Expired, int TimedOut, int OutboxDeleted, int InboxDeleted);

/// <summary>
/// One run of the reconciler (flow 3.7): closes overdue videos in batches, then deletes old outbox/inbox rows.
/// Safe with several replicas: each batch locks its rows with <c>FOR UPDATE SKIP LOCKED</c>, so two replicas never close
/// the same video, and a video an event consumer is updating right now is skipped until the next run.
/// </summary>
internal sealed partial class VideoReconciliationProcessor(
    VideoDbContext db,
    IOutbox outbox,
    TimeProvider timeProvider,
    IOptions<ReconciliationPolicy> options,
    ReconciliationMetrics metrics,
    ILogger<VideoReconciliationProcessor> logger)
{
    public async Task<ReconciliationResult> RunAsync(CancellationToken cancellationToken)
    {
        var policy = options.Value;
        int expired = 0, timedOut = 0;
        while (true)
        {
            var (batchExpired, batchTimedOut, full) = await ReconcileBatchAsync(policy, cancellationToken);
            expired += batchExpired;
            timedOut += batchTimedOut;
            if (!full)
            {
                break;
            }
        }

        var (outboxDeleted, inboxDeleted) = await DeleteOldMessagesAsync(policy, cancellationToken);
        if (expired + timedOut + outboxDeleted + inboxDeleted > 0)
        {
            LogRun(expired, timedOut, outboxDeleted, inboxDeleted);
        }

        return new ReconciliationResult(expired, timedOut, outboxDeleted, inboxDeleted);
    }

    private async Task<(int Expired, int TimedOut, bool Full)> ReconcileBatchAsync(
        ReconciliationPolicy policy, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var pendingCutoff = policy.PendingUploadCutoff(now);
        var uploadedCutoff = policy.UploadedCutoff(now);
        var processingCutoff = policy.ProcessingCutoff(now);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var batch = await db.Videos
            .FromSql($"""
                SELECT * FROM videos
                WHERE (status = 'PENDING_UPLOAD' AND created_at <= {pendingCutoff})
                   OR (status = 'UPLOADED' AND COALESCE(uploaded_at, created_at) <= {uploadedCutoff})
                   OR (status = 'PROCESSING' AND COALESCE(processing_started_at, updated_at) <= {processingCutoff})
                ORDER BY updated_at
                LIMIT {policy.BatchSize}
                FOR UPDATE SKIP LOCKED
                """)
            .ToListAsync(cancellationToken);

        int expired = 0, timedOut = 0;
        foreach (var video in batch)
        {
            var outcome = VideoReconciliation.Reconcile(video, policy, now, outbox);
            if (outcome == ReconcileOutcome.Expired)
            {
                expired++;
            }
            else if (outcome == ReconcileOutcome.TimedOut)
            {
                timedOut++;
                LogTimedOut(video.Id, video.UserId);
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        // Counted after the commit: a rolled back batch closed nothing.
        metrics.Closed(expired, timedOut);

        // A full batch where nothing changed would loop forever; the query only returns overdue rows, but stay defensive.
        return (expired, timedOut, batch.Count == policy.BatchSize && expired + timedOut > 0);
    }

    private async Task<(int Outbox, int Inbox)> DeleteOldMessagesAsync(ReconciliationPolicy policy, CancellationToken cancellationToken)
    {
        var cutoff = timeProvider.GetUtcNow() - policy.MessageRetention;

        // Only published rows: a pending event is never dropped, however old (it has an alert, ADR-0007).
        var outboxDeleted = await db.OutboxMessages
            .Where(m => m.PublishedAt != null && m.PublishedAt < cutoff)
            .ExecuteDeleteAsync(cancellationToken);

        // Longer than any redelivery: the broker drops a message long before 7 days, so no duplicate can still arrive.
        var inboxDeleted = await db.InboxMessages
            .Where(m => m.ProcessedAt < cutoff)
            .ExecuteDeleteAsync(cancellationToken);

        metrics.Deleted(outboxDeleted, inboxDeleted);
        return (outboxDeleted, inboxDeleted);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Video {VideoId} of user {UserId} timed out: FAILED (PROCESSING_TIMEOUT)")]
    private partial void LogTimedOut(Guid videoId, Guid userId);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Reconciliation: {Expired} expired, {TimedOut} timed out, {OutboxDeleted} outbox and {InboxDeleted} inbox rows deleted")]
    private partial void LogRun(int expired, int timedOut, int outboxDeleted, int inboxDeleted);
}

/// <summary>Runs <see cref="VideoReconciliationProcessor"/> every <see cref="ReconciliationPolicy.Interval"/> (first run at startup).</summary>
internal sealed partial class VideoReconciler(
    IServiceScopeFactory scopeFactory,
    TimeProvider timeProvider,
    IOptions<ReconciliationPolicy> options,
    ILogger<VideoReconciler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            LogDisabled();
            return;
        }

        using var timer = new PeriodicTimer(options.Value.Interval, timeProvider);
        do
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<VideoReconciliationProcessor>().RunAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Nothing is lost: the overdue videos are still overdue on the next run.
                LogRunFailed(ex, options.Value.Interval);
            }
        }
        while (await WaitForNextRunAsync(timer, stoppingToken));
    }

    private static async Task<bool> WaitForNextRunAsync(PeriodicTimer timer, CancellationToken stoppingToken)
    {
        try
        {
            return await timer.WaitForNextTickAsync(stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Video reconciler disabled (Reconciliation:Enabled=false)")]
    private partial void LogDisabled();

    [LoggerMessage(Level = LogLevel.Error, Message = "Video reconciliation failed, next run in {Interval}")]
    private partial void LogRunFailed(Exception exception, TimeSpan interval);
}

/// <summary>Meter <see cref="MeterName"/>: videos the reconciler closed and old messages it deleted.</summary>
public sealed class ReconciliationMetrics : IDisposable
{
    public const string MeterName = "FiapX.VideoApi.Reconciliation";

    private readonly Meter _meter;
    private readonly Counter<long> _videos;
    private readonly Counter<long> _messagesDeleted;

    public ReconciliationMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        _meter = meterFactory.Create(MeterName);
        _videos = _meter.CreateCounter<long>("fiapx.reconciler.videos",
            description: "Videos closed by the reconciler (status: EXPIRED or FAILED with PROCESSING_TIMEOUT)");
        _messagesDeleted = _meter.CreateCounter<long>("fiapx.reconciler.messages_deleted",
            description: "Outbox and inbox rows deleted after the retention period");
    }

    internal void Closed(int expired, int timedOut)
    {
        Add(_videos, expired, "status", "EXPIRED");
        Add(_videos, timedOut, "status", "FAILED");
    }

    internal void Deleted(int outbox, int inbox)
    {
        Add(_messagesDeleted, outbox, "table", "outbox_messages");
        Add(_messagesDeleted, inbox, "table", "inbox_messages");
    }

    private static void Add(Counter<long> counter, int value, string tag, string tagValue)
    {
        if (value > 0)
        {
            counter.Add(value, new KeyValuePair<string, object?>(tag, tagValue));
        }
    }

    public void Dispose() => _meter.Dispose();
}
