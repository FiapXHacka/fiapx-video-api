using FiapX.VideoApi.Infrastructure.Storage;
using Microsoft.Extensions.Options;

namespace FiapX.VideoApi.UnitTests.Infrastructure;

public sealed class S3UploadUrlSignerTests
{
    private static readonly DateTimeOffset ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(15);

    private static Uri Sign(S3Options options)
    {
        using var signer = new S3UploadUrlSigner(Options.Create(options));
        return signer.SignUpload("uploads/u/v/original.mp4", "video/mp4", 1024, ExpiresAt);
    }

    [Fact]
    public void Public_url_is_written_in_the_signed_url_instead_of_the_internal_one()
    {
        var url = Sign(new S3Options
        {
            Bucket = "fiapx-videos",
            ServiceUrl = "http://s3:9000",
            PublicServiceUrl = "http://localhost:9000",
            ForcePathStyle = true,
            AccessKey = "key",
            SecretKey = "secret",
        });

        url.Scheme.ShouldBe("http");
        url.Authority.ShouldBe("localhost:9000");
        url.AbsolutePath.ShouldBe("/fiapx-videos/uploads/u/v/original.mp4");
        url.Query.ShouldContain("X-Amz-SignedHeaders=content-length%3Bcontent-type%3Bhost");
    }

    [Fact]
    public void Internal_url_is_used_when_there_is_no_public_one()
    {
        var url = Sign(new S3Options
        {
            Bucket = "fiapx-videos",
            ServiceUrl = "https://storage.internal:9000",
            PublicServiceUrl = " ",
            ForcePathStyle = true,
            AccessKey = "key",
            SecretKey = "secret",
        });

        url.Scheme.ShouldBe("https");
        url.Authority.ShouldBe("storage.internal:9000");
    }

    [Fact]
    public void Without_endpoints_the_url_points_to_the_aws_region_over_https()
    {
        var url = Sign(new S3Options
        {
            Bucket = "fiapx-videos-dev",
            Region = "sa-east-1",
            AccessKey = "key",
            SecretKey = "secret",
        });

        url.Scheme.ShouldBe("https");
        url.Host.ShouldBe("fiapx-videos-dev.s3.sa-east-1.amazonaws.com");
        url.Query.ShouldContain("sa-east-1");
    }

    [Fact]
    public void Without_access_key_the_client_uses_the_default_credential_chain()
    {
        // On EKS the credentials come from IRSA; only the client is built here, no request is signed.
        using var client = S3ClientFactory.Create(new S3Options { Bucket = "b", Region = "us-east-1" }, endpoint: null);

        client.Config.RegionEndpoint.SystemName.ShouldBe("us-east-1");
    }
}
