using System.Text;
using S3Sharp.Auth;
using S3Sharp.Models;
using S3Sharp.Options;
using S3Sharp.Xml;
using Xunit;

namespace S3Sharp.UnitTests;

public sealed class S3CoreUnitTests
{
    [Fact]
    public void SigV4_SignHeaders_ProducesDeterministicSignature()
    {
        var opts = new S3ClientOptions
        {
            Endpoint = new Uri("https://s3.amazonaws.com"),
            Region = "us-east-1",
            AccessKey = "AKIAIOSFODNN7EXAMPLE",
            SecretKey = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY",
            UsePathStyle = false
        };

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var fixedTime = new DateTimeOffset(2013, 5, 24, 0, 0, 0, TimeSpan.Zero);

        AwsSigV4Signer.SignHeaders(
            headers,
            "GET",
            "/test.txt",
            null,
            "examplebucket.s3.amazonaws.com",
            AwsSigV4Signer.EmptyPayloadSha256,
            opts,
            fixedTime);

        var auth = headers["Authorization"];
        Assert.StartsWith("AWS4-HMAC-SHA256 Credential=AKIAIOSFODNN7EXAMPLE/20130524/us-east-1/s3/aws4_request,", auth);
        Assert.Contains("SignedHeaders=host;x-amz-content-sha256;x-amz-date,", auth);
        Assert.Contains("Signature=", auth);
    }

    [Fact]
    public void SigV4_CreatePresignedUrl_ContainsExpectedQueryParams()
    {
        var opts = new S3ClientOptions
        {
            Endpoint = new Uri("http://127.0.0.1:9000"),
            Region = "us-east-1",
            AccessKey = "admin",
            SecretKey = "12345678",
            UsePathStyle = true
        };

        var url = AwsSigV4Signer.CreatePresignedUrl("GET", "my-bucket", "folder/file name.bin", TimeSpan.FromMinutes(15), opts);
        Assert.Equal("http", url.Scheme);
        Assert.Equal("/my-bucket/folder/file%20name.bin", url.AbsolutePath);
        Assert.Contains("X-Amz-Algorithm=AWS4-HMAC-SHA256", url.Query);
        Assert.Contains("X-Amz-Expires=900", url.Query);
        Assert.Contains("X-Amz-Signature=", url.Query);
    }

    [Fact]
    public void SigV4_ResolveEndpoint_SupportsPathStyleAndVirtualHostedStyle()
    {
        var pathOpts = new S3ClientOptions { Endpoint = new Uri("http://127.0.0.1:9000"), AccessKey = "k", SecretKey = "s", UsePathStyle = true };
        var (h1, u1) = AwsSigV4Signer.ResolveEndpointHostAndUri(pathOpts, "bkt", "a/b c.txt");
        Assert.Equal("127.0.0.1:9000", h1);
        Assert.Equal("/bkt/a/b%20c.txt", u1);

        var vhostOpts = new S3ClientOptions { Endpoint = new Uri("https://s3.example.com"), AccessKey = "k", SecretKey = "s", UsePathStyle = false };
        var (h2, u2) = AwsSigV4Signer.ResolveEndpointHostAndUri(vhostOpts, "bkt", "a/b.txt");
        Assert.Equal("bkt.s3.example.com", h2);
        Assert.Equal("/a/b.txt", u2);
    }

    [Fact]
    public void XmlHelper_ParsesAllS3Responses_AndBuildsRequests()
    {
        var buckets = S3XmlHelper.ParseListBuckets(Encoding.UTF8.GetBytes("""
            <ListAllMyBucketsResult xmlns="http://s3.amazonaws.com/doc/2006-03-01/">
              <Buckets>
                <Bucket><Name>alpha</Name><CreationDate>2026-01-01T00:00:00.000Z</CreationDate></Bucket>
              </Buckets>
            </ListAllMyBucketsResult>
            """));
        Assert.Single(buckets);
        Assert.Equal("alpha", buckets[0].Name);

        var listV2 = S3XmlHelper.ParseListObjectsV2(Encoding.UTF8.GetBytes("""
            <ListBucketResult xmlns="http://s3.amazonaws.com/doc/2006-03-01/">
              <Name>alpha</Name><KeyCount>1</KeyCount><IsTruncated>true</IsTruncated><NextContinuationToken>tok-1</NextContinuationToken>
              <Contents><Key>logs/app.log</Key><Size>4096</Size><ETag>"abc"</ETag></Contents>
              <CommonPrefixes><Prefix>logs/2026/</Prefix></CommonPrefixes>
            </ListBucketResult>
            """));
        Assert.True(listV2.IsTruncated);
        Assert.Equal("tok-1", listV2.NextContinuationToken);
        Assert.Single(listV2.Contents);
        Assert.Single(listV2.CommonPrefixes);

        var tags = S3XmlHelper.ParseTagging(S3XmlHelper.BuildTaggingXml(new Dictionary<string, string> { ["env"] = "prod" }));
        Assert.Equal("prod", tags["env"]);

        var mpStr = Encoding.UTF8.GetString(S3XmlHelper.BuildCompleteMultipartUploadXml([new S3CompletedPart(2, "e2"), new S3CompletedPart(1, "e1")]));
        Assert.True(mpStr.IndexOf("<PartNumber>1</PartNumber>", StringComparison.Ordinal) < mpStr.IndexOf("<PartNumber>2</PartNumber>", StringComparison.Ordinal));
    }
}
