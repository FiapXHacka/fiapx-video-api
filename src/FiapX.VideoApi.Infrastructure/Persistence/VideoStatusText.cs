using FiapX.VideoApi.Domain.Videos;

namespace FiapX.VideoApi.Infrastructure.Persistence;

/// <summary>The status as the API and the schema write it (SCREAMING_SNAKE_CASE).</summary>
public static class VideoStatusText
{
    public static string Of(VideoStatus status) => VideoStatusConverter.ToDatabase(status);
}
