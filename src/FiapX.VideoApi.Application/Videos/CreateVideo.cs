using System.Net.Http.Headers;
using FiapX.VideoApi.Domain.Videos;

namespace FiapX.VideoApi.Application.Videos;

/// <summary><c>POST /videos</c>: the request of a user who wants to upload a video.</summary>
public sealed record CreateVideoCommand(Guid UserId, string? FileName, string? ContentType, long? SizeBytes);

/// <summary>The video was registered in PENDING_UPLOAD; the client PUTs the bytes to <see cref="UploadUrl"/>.</summary>
public sealed record CreatedVideo(Guid VideoId, Uri UploadUrl, DateTimeOffset ExpiresAt);

/// <summary>Either <see cref="Video"/> or the validation <see cref="Errors"/> (field name → messages).</summary>
public sealed record CreateVideoResult(CreatedVideo? Video, IReadOnlyDictionary<string, string[]> Errors)
{
    public bool IsValid => Video is not null;
}

/// <summary>Upload rules (ADR-0008 and ADR-0018).</summary>
public sealed class UploadPolicy
{
    public const string SectionName = "Uploads";

    /// <summary>500 MB (ADR-0018). The worker enforces it again on the real object.</summary>
    public long MaxSizeBytes { get; set; } = 500L * 1024 * 1024;

    /// <summary>Lifetime of the presigned PUT URL (ADR-0008: 15 min).</summary>
    public TimeSpan UrlLifetime { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Frames per second requested in <c>video.uploaded</c> (the prototype's 1 frame/s).</summary>
    public double FramesPerSecond { get; set; } = 1;
}

public interface IVideoRepository
{
    void Add(Video video);

    Task<Video?> FindAsync(Guid id, CancellationToken cancellationToken);

    /// <exception cref="ConcurrentUpdateException">Another request changed the same video first.</exception>
    Task SaveChangesAsync(CancellationToken cancellationToken);
}

/// <summary>The optimistic concurrency check failed: the video changed since it was read.</summary>
public sealed class ConcurrentUpdateException : Exception
{
    public ConcurrentUpdateException()
    {
    }

    public ConcurrentUpdateException(string message)
        : base(message)
    {
    }

    public ConcurrentUpdateException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Presigns the direct upload to the object store; the bytes never go through the API (ADR-0008).</summary>
public interface IUploadUrlSigner
{
    /// <summary>A PUT URL bound to <paramref name="contentType"/> and <paramref name="sizeBytes"/>: other values are refused.</summary>
    Uri SignUpload(string key, string contentType, long sizeBytes, DateTimeOffset expiresAt);
}

public sealed class CreateVideoHandler(IVideoRepository videos, IUploadUrlSigner signer, UploadPolicy policy, TimeProvider timeProvider)
{
    /// <summary>Accepted extensions (ADR-0018). The worker checks the content with ffprobe, not the name.</summary>
    public static readonly IReadOnlySet<string> AllowedExtensions = new HashSet<string>(StringComparer.Ordinal) { "mp4", "avi", "mov", "mkv" };

    public async Task<CreateVideoResult> HandleAsync(CreateVideoCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        var errors = Validate(command, out var fileName, out var extension, out var contentType);
        if (errors.Count > 0)
        {
            return new CreateVideoResult(null, errors);
        }

        var now = timeProvider.GetUtcNow();
        var id = Guid.CreateVersion7(now);
        var key = StorageKey(command.UserId, id, extension);
        var expiresAt = now + policy.UrlLifetime;
        var size = command.SizeBytes!.Value;

        // Signing is local (no call to S3), so it happens before the insert: a failure leaves no orphan row.
        var uploadUrl = signer.SignUpload(key, contentType, size, expiresAt);
        videos.Add(Video.CreatePendingUpload(id, command.UserId, fileName, contentType, size, key, now));
        await videos.SaveChangesAsync(cancellationToken);

        return new CreateVideoResult(new CreatedVideo(id, uploadUrl, expiresAt), new Dictionary<string, string[]>());
    }

    /// <summary><c>uploads/{userId}/{videoId}/original.{ext}</c> (ADR-0008): ids only, nothing typed by the user.</summary>
    public static string StorageKey(Guid userId, Guid videoId, string extension) =>
        $"uploads/{userId:D}/{videoId:D}/original.{extension}";

    private Dictionary<string, string[]> Validate(CreateVideoCommand command, out string fileName, out string extension, out string contentType)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        fileName = command.FileName?.Trim() ?? string.Empty;
        contentType = command.ContentType?.Trim().ToLowerInvariant() ?? string.Empty;
        extension = string.Empty;

        if (fileName.Length == 0)
        {
            errors["fileName"] = ["Informe o nome do arquivo."];
        }
        else if (fileName.Length > Video.MaxFileNameLength || fileName.Any(c => char.IsControl(c) || c is '/' or '\\'))
        {
            errors["fileName"] = [$"O nome do arquivo deve ter até {Video.MaxFileNameLength} caracteres, sem barras."];
        }
        else
        {
            extension = Path.GetExtension(fileName).TrimStart('.').ToLowerInvariant();
            if (!AllowedExtensions.Contains(extension))
            {
                errors["fileName"] = ["Formato não suportado. Envie um vídeo .mp4, .avi, .mov ou .mkv."];
            }
        }

        if (!MediaTypeHeaderValue.TryParse(contentType, out var mediaType)
            || mediaType.Parameters.Count > 0
            || !contentType.StartsWith("video/", StringComparison.Ordinal))
        {
            errors["contentType"] = ["Informe um content type de vídeo, por exemplo video/mp4."];
        }

        if (command.SizeBytes is not { } size || size <= 0)
        {
            errors["sizeBytes"] = ["Informe o tamanho do arquivo em bytes."];
        }
        else if (size > policy.MaxSizeBytes)
        {
            errors["sizeBytes"] = [$"O vídeo pode ter no máximo {policy.MaxSizeBytes / (1024 * 1024)} MB."];
        }

        return errors;
    }
}
