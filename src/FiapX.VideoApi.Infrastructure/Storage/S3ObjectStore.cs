using System.Net;
using Amazon.S3;
using FiapX.VideoApi.Application.Videos;
using Microsoft.Extensions.Options;

namespace FiapX.VideoApi.Infrastructure.Storage;

/// <summary>Reads the videos bucket through <see cref="S3Options.ServiceUrl"/> (the internal endpoint).</summary>
internal sealed class S3ObjectStore(IOptions<S3Options> options) : IObjectStore, IDisposable
{
    private readonly AmazonS3Client _client = S3ClientFactory.Create(options.Value, options.Value.ServiceUrl);

    public string Bucket { get; } = options.Value.Bucket;

    public async Task<StoredObject?> HeadAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            var metadata = await _client.GetObjectMetadataAsync(Bucket, key, cancellationToken);
            return new StoredObject(metadata.ContentLength);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public void Dispose() => _client.Dispose();
}
