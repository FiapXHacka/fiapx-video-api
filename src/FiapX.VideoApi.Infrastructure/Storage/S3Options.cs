namespace FiapX.VideoApi.Infrastructure.Storage;

/// <summary>Object storage (ADR-0008): S3 on AWS, RustFS in docker-compose.</summary>
public sealed class S3Options
{
    public const string SectionName = "S3";

    public string Bucket { get; set; } = string.Empty;

    /// <summary>Endpoint the API itself calls (e.g. <c>http://s3:9000</c>); empty on AWS.</summary>
    public string? ServiceUrl { get; set; }

    /// <summary>
    /// Endpoint written in the presigned URLs, which the client opens (e.g. <c>http://localhost:9000</c> in compose,
    /// where <see cref="ServiceUrl"/> only resolves inside the network). Defaults to <see cref="ServiceUrl"/>.
    /// </summary>
    public string? PublicServiceUrl { get; set; }

    public string Region { get; set; } = "us-east-1";

    /// <summary>Required by RustFS/MinIO (<c>http://host/bucket/key</c>).</summary>
    public bool ForcePathStyle { get; set; }

    /// <summary>Static credentials for local use; on AWS leave empty and the default chain (IRSA) is used.</summary>
    public string? AccessKey { get; set; }

    public string? SecretKey { get; set; }
}
