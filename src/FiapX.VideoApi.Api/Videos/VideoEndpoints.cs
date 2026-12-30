using FiapX.VideoApi.Application.RateLimiting;
using FiapX.VideoApi.Application.Videos;
using FiapX.VideoApi.Infrastructure.Persistence;

namespace FiapX.VideoApi.Api.Videos;

internal sealed record CreateVideoRequest(string? FileName, string? ContentType, long? SizeBytes);

internal sealed record CreateVideoResponse(Guid VideoId, Uri UploadUrl, DateTimeOffset ExpiresAt);

internal sealed record UploadCompletedResponse(Guid VideoId, string Status);

internal sealed record VideoSummaryResponse(
    Guid Id, string FileName, string Status, int? FrameCount, string? ErrorCode, string? ErrorMessage,
    DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt);

internal sealed record VideoPageResponse(IReadOnlyList<VideoSummaryResponse> Items, int Page, int PageSize, int Total);

internal sealed record VideoDetailResponse(
    Guid Id, string FileName, string ContentType, long SizeBytes, string Status, int? FrameCount, long? ResultSizeBytes,
    string? ErrorCode, string? ErrorMessage, DateTimeOffset CreatedAt, DateTimeOffset? UploadedAt,
    DateTimeOffset? ProcessingStartedAt, DateTimeOffset? FinishedAt, string? DownloadUrl);

internal sealed record DownloadUrlResponse(Uri Url, DateTimeOffset ExpiresAt);

/// <summary>Limits of the video endpoints (ADR-0010: <c>POST /videos</c> 30/min per user).</summary>
internal sealed class VideoRateLimits
{
    public const string SectionName = "RateLimiting";

    public LimitOptions CreateVideo { get; set; } = new();

    internal sealed class LimitOptions
    {
        public int PermitLimit { get; set; } = 30;

        public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(1);
    }
}

internal static class VideoEndpoints
{
    public static IServiceCollection AddVideoEndpoints(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<VideoRateLimits>()
            .Bind(configuration.GetSection(VideoRateLimits.SectionName))
            .Validate(o => o.CreateVideo.PermitLimit > 0 && o.CreateVideo.Window >= TimeSpan.FromSeconds(1), "Invalid RateLimiting:CreateVideo.")
            .ValidateOnStart();
        return services;
    }

    public static IEndpointRouteBuilder MapVideos(this IEndpointRouteBuilder endpoints)
    {
        var videos = endpoints.MapGroup("/videos");
        videos.MapGet("/", ListAsync).WithName("ListVideos");
        videos.MapGet("/{id:guid}", GetAsync).WithName("GetVideo");
        videos.MapPost("/", CreateAsync)
            .AddEndpointFilter(RateLimitCreate)
            .WithName("CreateVideo");
        videos.MapPost("/{id:guid}/upload-complete", CompleteUploadAsync)
            .WithName("CompleteUpload");
        videos.MapGet("/{id:guid}/download", DownloadAsync)
            .WithName("DownloadVideo");
        videos.MapGet("/{id:guid}/download-url", GetDownloadUrlAsync)
            .WithName("GetDownloadUrl");
        return endpoints;
    }

    /// <summary>
    /// <c>POST /videos</c>: registers the video in PENDING_UPLOAD and returns a presigned PUT URL (ADR-0008). The client
    /// must send the same <c>Content-Type</c> and size it declared, or the object store refuses the upload.
    /// </summary>
    private static async Task<IResult> CreateAsync(
        CreateVideoRequest request,
        HttpContext context,
        CreateVideoHandler handler,
        CancellationToken cancellationToken)
    {
        if (context.User.UserId() is not { } userId)
        {
            return Results.Unauthorized();
        }

        var result = await handler.HandleAsync(
            new CreateVideoCommand(userId, request.FileName, request.ContentType, request.SizeBytes), cancellationToken);
        if (result.Video is not { } video)
        {
            return Results.ValidationProblem(result.Errors);
        }

        return Results.Created($"/videos/{video.VideoId}", new CreateVideoResponse(video.VideoId, video.UploadUrl, video.ExpiresAt));
    }

    /// <summary>
    /// <c>POST /videos/{id}/upload-complete</c>: <c>202</c> once the object is in the bucket with the declared size; the
    /// video is queued for processing through the outbox (ADR-0007), so a broker outage does not fail this call.
    /// </summary>
    private static async Task<IResult> CompleteUploadAsync(
        Guid id,
        HttpContext context,
        CompleteUploadHandler handler,
        CancellationToken cancellationToken)
    {
        if (context.User.UserId() is not { } userId)
        {
            return Results.Unauthorized();
        }

        var result = await handler.HandleAsync(new CompleteUploadCommand(userId, id), cancellationToken);
        return result.Outcome switch
        {
            CompleteUploadOutcome.Accepted => Results.Accepted(
                $"/videos/{id}", new UploadCompletedResponse(id, VideoStatusText.Of(result.Status!.Value))),
            CompleteUploadOutcome.NotFound => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Vídeo não encontrado"),
            CompleteUploadOutcome.ObjectMissing => Results.Problem(
                statusCode: StatusCodes.Status409Conflict, title: "Upload não encontrado", detail: result.Detail),
            CompleteUploadOutcome.ObjectMismatch => Results.Problem(
                statusCode: StatusCodes.Status409Conflict, title: "Upload diferente do declarado", detail: result.Detail),
            _ => Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Upload expirado", detail: result.Detail),
        };
    }

    /// <summary>
    /// <c>GET /videos?page=1&amp;pageSize=20&amp;status=PROCESSING</c>: the caller's videos, newest first (RF-04), served from
    /// the Redis cache when possible (ADR-0010).
    /// </summary>
    private static async Task<IResult> ListAsync(
        HttpContext context,
        ListVideosHandler handler,
        CancellationToken cancellationToken,
        int page = 1,
        int pageSize = ListVideosHandler.DefaultPageSize,
        string? status = null)
    {
        if (context.User.UserId() is not { } userId)
        {
            return Results.Unauthorized();
        }

        var errors = ListVideosHandler.Validate(page, pageSize);
        Domain.Videos.VideoStatus? filter = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            if (VideoStatusText.TryParse(status.Trim().ToUpperInvariant(), out var parsed))
            {
                filter = parsed;
            }
            else
            {
                errors["status"] = ["Status inválido. Use PENDING_UPLOAD, UPLOADED, PROCESSING, COMPLETED, FAILED ou EXPIRED."];
            }
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var result = await handler.HandleAsync(new VideoListQuery(userId, page, pageSize, filter), cancellationToken);
        return Results.Ok(new VideoPageResponse(
            [.. result.Items.Select(v => new VideoSummaryResponse(
                v.Id, v.FileName, VideoStatusText.Of(v.Status), v.FrameCount, v.ErrorCode, v.ErrorMessage, v.CreatedAt,
                v.Status == Domain.Videos.VideoStatus.Completed ? v.FinishedAt : null))],
            result.Page,
            result.PageSize,
            result.Total));
    }

    /// <summary><c>GET /videos/{id}</c>: detail of one of the caller's videos; someone else's is a <c>404</c>.</summary>
    private static async Task<IResult> GetAsync(Guid id, HttpContext context, IVideoReader reader, CancellationToken cancellationToken)
    {
        if (context.User.UserId() is not { } userId)
        {
            return Results.Unauthorized();
        }

        if (await reader.GetAsync(userId, id, cancellationToken) is not { } v)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Vídeo não encontrado");
        }

        return Results.Ok(new VideoDetailResponse(
            v.Id, v.FileName, v.ContentType, v.SizeBytes, VideoStatusText.Of(v.Status), v.FrameCount, v.ResultSizeBytes,
            v.ErrorCode, v.ErrorMessage, v.CreatedAt, v.UploadedAt, v.ProcessingStartedAt, v.FinishedAt,
            v.Status == Domain.Videos.VideoStatus.Completed ? $"/videos/{v.Id}/download" : null));
    }

    /// <summary>
    /// <c>GET /videos/{id}/download</c>: <c>302</c> to a presigned GET of the zip (5 min); the bytes go straight from the
    /// object store to the client (ADR-0008). Not COMPLETED → <c>409</c> with the current status.
    /// </summary>
    private static Task<IResult> DownloadAsync(
        Guid id,
        HttpContext context,
        DownloadVideoHandler handler,
        CancellationToken cancellationToken) =>
        SignDownloadAsync(id, context, handler, result => Results.Redirect(result.Url!.ToString()), cancellationToken);

    /// <summary>
    /// <c>GET /videos/{id}/download-url</c>: the same presigned URL in a JSON body, for browsers on another origin. Following
    /// the <c>302</c> with fetch makes them send <c>Origin: null</c>, which the CORS rule of the bucket refuses.
    /// </summary>
    private static Task<IResult> GetDownloadUrlAsync(
        Guid id,
        HttpContext context,
        DownloadVideoHandler handler,
        CancellationToken cancellationToken) =>
        SignDownloadAsync(
            id, context, handler, result => Results.Ok(new DownloadUrlResponse(result.Url!, result.ExpiresAt!.Value)), cancellationToken);

    private static async Task<IResult> SignDownloadAsync(
        Guid id,
        HttpContext context,
        DownloadVideoHandler handler,
        Func<DownloadVideoResult, IResult> ready,
        CancellationToken cancellationToken)
    {
        if (context.User.UserId() is not { } userId)
        {
            return Results.Unauthorized();
        }

        var result = await handler.HandleAsync(new DownloadVideoQuery(userId, id), cancellationToken);
        switch (result.Outcome)
        {
            case DownloadVideoOutcome.Ready:
                context.Response.Headers.CacheControl = "no-store"; // the URL expires; never reuse a cached response
                return ready(result);
            case DownloadVideoOutcome.NotReady:
                var status = VideoStatusText.Of(result.Status!.Value);
                return Results.Problem(
                    statusCode: StatusCodes.Status409Conflict,
                    title: "Vídeo ainda não disponível para download",
                    detail: $"O vídeo está em {status}; o download fica disponível quando o processamento terminar (COMPLETED).",
                    extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["status"] = status });
            default:
                return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Vídeo não encontrado");
        }
    }

    private static async ValueTask<object?> RateLimitCreate(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        if (http.User.UserId() is not { } userId)
        {
            return await next(context);
        }

        var limits = http.RequestServices.GetRequiredService<Microsoft.Extensions.Options.IOptions<VideoRateLimits>>().Value.CreateVideo;
        var limiter = http.RequestServices.GetRequiredService<IRateLimiter>();
        var decision = await limiter.AcquireAsync(
            new FixedWindowPolicy("create-video", limits.PermitLimit, limits.Window), userId.ToString("D"), http.RequestAborted);
        if (decision.Allowed)
        {
            return await next(context);
        }

        http.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(decision.RetryAfter.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Results.Problem(
            statusCode: StatusCodes.Status429TooManyRequests,
            title: "Muitas requisições",
            detail: $"Limite de {limits.PermitLimit} novos vídeos por {limits.Window.TotalMinutes:0.##} min. Tente de novo em instantes.");
    }

    /// <summary>The user id is the <c>sub</c> claim issued by identity-service.</summary>
    internal static Guid? UserId(this System.Security.Claims.ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirst("sub")?.Value, out var id) && id != Guid.Empty ? id : null;
}
