using System.Net;
using S3Sharp.Options;
using Xunit;

namespace S3Sharp.RustFSRdma.Tests;

public sealed class MultipartUploads
{
    private const int Block = 5 << 20;
    private static readonly Uri Origin = new("https://store.test");

    private sealed class Host : IWindow
    {
        public string Agent => throw new NotSupportedException();
        public string Metadata => throw new NotSupportedException();
        public nint Address => 4096;
        public int Device => 0;
        public bool Cuda => false;
        public long Capacity => Block;
        public int Stored, Released;
        public bool Active, Retained;
        public void Store(byte[] source, int count) { Assert.False(Active); Stored = count; }
        public void Load(byte[] destination, int count) => throw new NotSupportedException();
        public string AcquireToken(long offset, int size, bool get)
        {
            Assert.False(get);
            Assert.False(Active);
            Assert.Equal(0, offset);
            Assert.Equal(Stored, size);
            Active = true;
            return $"put-{size}";
        }
        public void ReleaseToken() { Assert.True(Active); Active = false; Released++; }
        public void Quarantine() => Retained = true;
        public void Dispose() { }
    }

    private sealed class Server(long length, bool cu, bool missing = false) : HttpMessageHandler
    {
        public readonly Host Window = new();
        public long Received;
        public int Parts;
        public bool Aborted, Completed;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var r = new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = req, Content = new ByteArrayContent([]) };
            r.Headers.ETag = new("\"tag\"");
            if (req.Method == HttpMethod.Post)
            {
                Completed = !req.RequestUri!.Query.StartsWith("?uploads");
                r.Content = new StringContent(Completed
                    ? "<CompleteMultipartUploadResult><ETag>tag</ETag></CompleteMultipartUploadResult>"
                    : "<InitiateMultipartUploadResult><UploadId>A</UploadId></InitiateMultipartUploadResult>");
            }
            else if (req.Method == HttpMethod.Head) r.Content.Headers.ContentLength = length;
            else if (req.Method == HttpMethod.Delete) Aborted = true;
            else
            {
                Assert.Equal(HttpMethod.Put, req.Method);
                Assert.Contains($"partNumber={++Parts}", req.RequestUri!.Query);
                int size = (int)Math.Min(Block, length - Received);
                Assert.Equal(cu, req.Headers.Contains("x-amz-rdma-token"));
                Assert.DoesNotContain(req.Headers, h => h.Key.StartsWith("x-rustfs-nixl-"));
                Assert.Equal(cu ? 0 : size, req.Content!.Headers.ContentLength);
                if (cu)
                {
                    Assert.True(Window.Active);
                    Assert.Equal($"put-{size}", req.Headers.GetValues("x-amz-rdma-token").Single());
                    Assert.Contains("x-amz-rdma-token", req.Headers.GetValues("Authorization").Single());
                    if (!missing) r.Headers.Add("x-amz-rdma-reply", "200");
                    r.Headers.Add("x-amz-rdma-bytes-transferred", size.ToString());
                }
                Received += size;
            }
            return Task.FromResult(r);
        }

        public RdmaObjectClient Client(HttpClient? http = null) => new(
            new S3ClientOptions { Endpoint = Origin, AccessKey = "test", SecretKey = "fixture",
                HttpClient = http },
            new RdmaOptions { Mode = cu ? RdmaMode.Auto : RdmaMode.Off, Backend = RdmaBackend.CuObject,
                TrustedEndpoint = Origin, WindowBytes = Block, ThresholdBytes = 1 },
            () => cu ? Window : throw new InvalidOperationException(), this);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UploadFullWindowAndTail(bool cu)
    {
        const int length = Block + 4093;
        using var server = new Server(length, cu);
        using var http = cu ? null : new HttpClient(server, false);
        await using var client = server.Client(http);
        using var source = new MemoryStream(new byte[length]);
        var result = await client.PutFromAsync("bucket", "key", source, length);
        Assert.Equal(cu ? TransferPath.CuObjectHost : TransferPath.Http, result.Path);
        Assert.Equal(length, server.Received);
        Assert.Equal(2, server.Parts);
        Assert.Equal(cu ? 2 : 0, server.Window.Released);
        Assert.True(server.Completed);
        Assert.False(server.Aborted);
    }

    [Fact]
    public async Task MissingCuObjectReceiptQuarantinesTokenWithoutHttpReplay()
    {
        using var server = new Server(19, true, true);
        await using var client = server.Client();
        using var source = new MemoryStream(new byte[19]);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.PutFromAsync("bucket", "key", source, 19));
        Assert.True(server.Window.Retained);
        Assert.True(server.Window.Active);
        Assert.Equal(1, server.Parts);
        Assert.True(server.Aborted);
        Assert.False(server.Completed);
    }
}
