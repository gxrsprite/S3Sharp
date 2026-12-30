using System.Net;
using System.Net.Http.Headers;
using S3Sharp.Options;
using Xunit;

namespace S3Sharp.RustFSRdma.Tests;

public sealed class LargeTransfers
{
    private const long Length = (4L << 30) + 4093;
    private const int Block = 64 << 20;

    private sealed class DeviceWindow : IWindow
    {
        public string Agent => "test";
        public string Metadata => "dGVzdA==";
        public nint Address => 4096;
        public long Capacity => Length;
        public int Device => 0;
        public bool Cuda => true;
        public bool Retained;
        public int Released;
        public bool Active;
        public string AcquireToken(long offset, int size, bool get)
        {
            Assert.True(get);
            Assert.False(Active);
            Active = true;
            return $"{offset}:{size}";
        }
        public void ReleaseToken() { Assert.True(Active); Active = false; Released++; }
        public void Store(byte[] source, int count) => throw new NotSupportedException();
        public void Load(byte[] destination, int count) => throw new NotSupportedException();
        public void Quarantine() => Retained = true;
        public void Dispose() { }
    }

    private sealed class Remote(RdmaBackend backend, bool fail) : HttpMessageHandler
    {
        public long Position;
        public readonly DeviceWindow Window = new();
        public RdmaObjectClient Create()
        {
            var origin = new Uri("https://store.test");
            return new(new S3ClientOptions { Endpoint = origin, AccessKey = "test", SecretKey = "test" },
                new RdmaOptions { Mode = RdmaMode.Require, Backend = backend, WindowBytes = Block, TrustedEndpoint = origin },
                null, this);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var r = new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new ByteArrayContent([]) };
            r.Headers.ETag = new EntityTagHeaderValue("\"stable\"");
            if (request.Method == HttpMethod.Head) r.Content.Headers.ContentLength = Length;
            else
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                var size = Math.Min(Block, Length - Position);
                Assert.Equal($"bytes={Position}-{Position + size - 1}", request.Headers.Range!.ToString());
                if (backend == RdmaBackend.CuObject)
                {
                    Assert.True(Window.Active);
                    Assert.Equal($"{Position}:{size}", request.Headers.GetValues("x-amz-rdma-token").Single());
                    Assert.Contains("x-amz-rdma-token", request.Headers.GetValues("Authorization").Single());
                    Assert.DoesNotContain(request.Headers, h => h.Key.StartsWith("x-rustfs-nixl-"));
                }
                else
                {
                    Assert.False(request.Headers.Contains("x-amz-rdma-token"));
                    Assert.Equal($"vram:0:{4096 + Position}:{size}", request.Headers.GetValues("x-rustfs-nixl-buffer").Single());
                }
                r.StatusCode = HttpStatusCode.PartialContent;
                r.Content.Headers.ContentRange = new ContentRangeHeaderValue(Position, Position + size - 1, Length);
                r.Headers.Add("x-amz-rdma-reply", "206");
                if (!fail || Position < (4L << 30)) r.Headers.Add("x-amz-rdma-bytes-transferred", size.ToString());
                Position += size;
            }
            return Task.FromResult(r);
        }
    }

    [Theory]
    [InlineData(RdmaBackend.Nixl)]
    [InlineData(RdmaBackend.CuObject)]
    public async Task DeviceOffsetsRemain64Bit(RdmaBackend backend)
    {
        var server = new Remote(backend, false);
        await using var client = server.Create();
        var result = await client.GetCudaAsync("bucket", "key", 0, null, (_, _) => server.Window, default);
        Assert.Equal(Length, server.Position);
        Assert.Equal(Length, result.Bytes);
        Assert.Equal(backend == RdmaBackend.Nixl ? TransferPath.NixlCuda : TransferPath.CuObjectCuda, result.Path);
        Assert.Equal(backend == RdmaBackend.CuObject ? 65 : 0, server.Window.Released);
        Assert.False(server.Window.Retained);
    }

    [Fact]
    public async Task UnconfirmedTailRetainsCuObjectRegistration()
    {
        var server = new Remote(RdmaBackend.CuObject, true);
        await using var client = server.Create();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.GetCudaAsync("bucket", "key", 0, null, (_, _) => server.Window, default));
        Assert.True(server.Window.Retained);
        Assert.True(server.Window.Active);
        Assert.Equal(64, server.Window.Released);
    }
}
