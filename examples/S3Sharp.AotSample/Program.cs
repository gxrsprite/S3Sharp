using S3Sharp.Client;
using S3Sharp.Models;
using S3Sharp.Options;
using S3Sharp.TouchSocket;
using S3Sharp.Xml;

var httpOptions = new S3ClientOptions
{
    Endpoint = new Uri("http://127.0.0.1:9000"),
    Region = "us-east-1",
    AccessKey = "admin",
    SecretKey = "12345678",
    UsePathStyle = true
};

using var httpClient = new S3Client(httpOptions);
using var tsClient = new S3Client(new S3ClientOptions
{
    Endpoint = new Uri("http://127.0.0.1:9000"),
    Region = "us-east-1",
    AccessKey = "admin",
    SecretKey = "12345678"
}.UseTouchSocket());

var url1 = httpClient.GetPresignedUrl("GET", "aot-bucket", "data/test.bin", TimeSpan.FromMinutes(5));
var url2 = tsClient.GetPresignedUrl("GET", "aot-bucket", "data/test.bin", TimeSpan.FromMinutes(5));
var xml = S3XmlHelper.BuildCompleteMultipartUploadXml([new S3CompletedPart(1, "etag1"), new S3CompletedPart(2, "etag2")]);
var tags = S3XmlHelper.ParseTagging(S3XmlHelper.BuildTaggingXml(new Dictionary<string, string> { ["mode"] = "aot" }));

if (tags["mode"] != "aot" || xml.Length == 0 || !url1.Query.Contains("X-Amz-Signature=") || !url2.Query.Contains("X-Amz-Signature="))
{
    throw new InvalidOperationException("NativeAOT self-check failed.");
}

Console.WriteLine($"S3Sharp + S3Sharp.TouchSocket NativeAOT OK: host={url1.Authority}, xmlBytes={xml.Length}, tag={tags["mode"]}");
