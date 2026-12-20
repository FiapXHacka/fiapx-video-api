using FiapX.VideoApi.Application.RateLimiting;
using FiapX.VideoApi.Application.Videos;

namespace FiapX.VideoApi.Api.Videos;

internal sealed record CreateVideoRequest(string? FileName, string? ContentType, long? SizeBytes);

internal sealed record CreateVideoResponse(Guid VideoId, Uri UploadUrl, DateTimeOffset ExpiresAt);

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
        videos.MapPost("/", CreateAsync)
            .AddEndpointFilter(RateLimitCreate)
            .WithName("CreateVideo");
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
