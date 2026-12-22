using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using FiapX.VideoApi.Application.Videos;
using Microsoft.Extensions.Options;

namespace FiapX.VideoApi.Infrastructure.Storage;

/// <summary>
/// Presigned URLs for the client (ADR-0008), written with the public endpoint:
/// <list type="bullet">
/// <item>PUT (SigV4) with <c>Content-Type</c> and <c>Content-Length</c> among the signed headers, so the object store
/// refuses an upload of another type or size than the one declared in <c>POST /videos</c>.</item>
/// <item>GET of the zip with <c>response-content-disposition</c>, so the browser saves it with a meaningful name.</item>
/// </list>
/// </summary>
internal sealed class S3UploadUrlSigner : IUploadUrlSigner, IDownloadUrlSigner, IDisposable
{
    private readonly AmazonS3Client _client;
    private readonly string _bucket;
    private readonly Protocol _protocol;

    public S3UploadUrlSigner(IOptions<S3Options> options)
    {
        var o = options.Value;
        var endpoint = string.IsNullOrWhiteSpace(o.PublicServiceUrl) ? o.ServiceUrl : o.PublicServiceUrl;
        _client = S3ClientFactory.Create(o, endpoint);
        _bucket = o.Bucket;
        _protocol = endpoint is not null && endpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            ? Protocol.HTTP
            : Protocol.HTTPS;
    }

    public Uri SignUpload(string key, string contentType, long sizeBytes, DateTimeOffset expiresAt)
    {
        var request = new GetPreSignedUrlRequest
        {
            BucketName = _bucket,
            Key = key,
            Verb = HttpVerb.PUT,
            Expires = expiresAt.UtcDateTime,
            ContentType = contentType,
            Protocol = _protocol,
        };
        request.Headers.ContentLength = sizeBytes;
        return new Uri(_client.GetPreSignedURL(request));
    }

    public Uri SignDownload(string key, string downloadFileName, DateTimeOffset expiresAt)
    {
        var request = new GetPreSignedUrlRequest
        {
            BucketName = _bucket,
            Key = key,
            Verb = HttpVerb.GET,
            Expires = expiresAt.UtcDateTime,
            Protocol = _protocol,
        };
        request.ResponseHeaderOverrides.ContentDisposition = ContentDisposition(downloadFileName);
        return new Uri(_client.GetPreSignedURL(request));
    }

    /// <summary>RFC 6266: an ASCII fallback plus the UTF-8 name (accents, spaces) in <c>filename*</c>.</summary>
    internal static string ContentDisposition(string fileName)
    {
        var ascii = new string(fileName.Select(c => c is >= ' ' and <= '~' and not '"' and not '\\' ? c : '_').ToArray());
        return $"attachment; filename=\"{ascii}\"; filename*=UTF-8''{Uri.EscapeDataString(fileName)}";
    }

    public void Dispose() => _client.Dispose();
}

internal static class S3ClientFactory
{
    public static AmazonS3Client Create(S3Options options, string? endpoint)
    {
        var config = new AmazonS3Config { ForcePathStyle = options.ForcePathStyle };
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(options.Region);
        }
        else
        {
            config.ServiceURL = endpoint;
            config.AuthenticationRegion = options.Region;
        }

        return string.IsNullOrWhiteSpace(options.AccessKey)
            ? new AmazonS3Client(config)
            : new AmazonS3Client(new BasicAWSCredentials(options.AccessKey, options.SecretKey), config);
    }
}
