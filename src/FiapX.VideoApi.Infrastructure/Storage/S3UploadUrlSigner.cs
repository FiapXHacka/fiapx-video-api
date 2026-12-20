using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using FiapX.VideoApi.Application.Videos;
using Microsoft.Extensions.Options;

namespace FiapX.VideoApi.Infrastructure.Storage;

/// <summary>
/// Presigned PUT (SigV4) with <c>Content-Type</c> and <c>Content-Length</c> among the signed headers, so the object store
/// refuses an upload of another type or size than the one declared in <c>POST /videos</c> (ADR-0008).
/// </summary>
internal sealed class S3UploadUrlSigner : IUploadUrlSigner, IDisposable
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
