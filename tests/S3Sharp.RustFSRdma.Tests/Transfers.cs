using System.Net;
using System.Net.Http.Headers;
using System.Text;
using ILGPU;
using ILGPU.Runtime;
using ILGPU.Runtime.CPU;
using S3Sharp.Options;
using S3Sharp.RustFSRdma.ILGPU;
using S3Sharp.Xml;
using Xunit;

namespace S3Sharp.RustFSRdma.Tests;

public class Transfers
{
    private const int Size = 5 << 20;
    private static readonly S3ClientOptions Settings = new()
    {
        Endpoint = new Uri("https://store.test:19180"), AccessKey = "test", SecretKey = "fixture"
    };

    private sealed class Window : IWindow
    {
        public string Agent => "fixture";
        public string Metadata => "dGVzdA==";
        public nint Address => 12345;
        public int Device => 0;
        public bool Cuda { get; init; }
        public long Capacity => Size * 2;
        public bool Retained, Released;
        public byte[] Data = [];
        public void Store(byte[] source, int count) => Data = source[..count];
        public void Load(byte[] destination, int count) => Data.AsSpan(0, count).CopyTo(destination);
        public void Quarantine() => Retained = true;
        public void Dispose() => Released = !Retained;
    }

    private sealed class Server(int length = 19) : HttpMessageHandler
    {
        public readonly Window Window = new();
        public readonly List<string> Requests = [];
        public string Fault = "";
        public int Parts;
        public readonly byte[] Data = Enumerable.Range(0, length).Select(i => (byte)i).ToArray();
        public RdmaObjectClient Client(RdmaMode mode = RdmaMode.Require) =>
            new(Settings, new() { Mode = mode, TrustedEndpoint = Settings.Endpoint, WindowBytes = Size, ThresholdBytes = 1 },
                () => Window, this);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            string method = req.Method.Method;
            string query = req.RequestUri!.Query;
            Requests.Add(method + query);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = req, Content = new ByteArrayContent([]) };
            response.Headers.ETag = new EntityTagHeaderValue("\"tag\"");
            if (method == "HEAD") response.Content.Headers.ContentLength = Data.Length;
            if (method == "POST")
            {
                response.Content = new StringContent(query.StartsWith("?uploads")
                    ? "<InitiateMultipartUploadResult><UploadId>A+/=</UploadId></InitiateMultipartUploadResult>"
                    : Fault == "commit" ? "<Error><Code>SlowDown</Code></Error>"
                    : "<CompleteMultipartUploadResult><ETag>tag</ETag></CompleteMultipartUploadResult>");
            }
            if (method == "GET" && !req.Headers.Contains("x-rustfs-nixl-buffer"))
                response.Content = new ByteArrayContent(Data);
            else if (method is "GET" or "PUT")
            {
                Assert.Contains("x-rustfs-nixl-buffer", req.Headers.GetValues("Authorization").Single());
                Assert.Equal("UNSIGNED-PAYLOAD", req.Headers.GetValues("x-amz-content-sha256").Single());
                Assert.Equal(0, req.Content?.Headers.ContentLength ?? 0);
                string[] descriptor = req.Headers.GetValues("x-rustfs-nixl-buffer").Single().Split(':');
                int size = int.Parse(descriptor[3]);
                if (method == "GET")
                {
                    Assert.Equal("\"tag\"", req.Headers.IfMatch.Single().Tag);
                    int start = 0;
                    if (req.Headers.Range != null)
                    {
                        var range = req.Headers.Range.Ranges.Single();
                        start = (int)range.From!.Value;
                        response.StatusCode = HttpStatusCode.PartialContent;
                        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, range.To!.Value, length);
                    }
                    if (descriptor[0] == "vram") Assert.Equal(12345 + start, int.Parse(descriptor[2]));
                    Window.Data = Data[start..(start + size)];
                }
                else
                {
                    Assert.Contains("uploadId=A%2B%2F%3D", query);
                    Assert.True(Window.Data.SequenceEqual(Data.Skip(Parts++ * Size).Take(size)));
                }
                if (Fault == "cancel") throw new OperationCanceledException();
                if (Fault != "missing") response.Headers.Add("x-amz-rdma-reply", ((int)response.StatusCode).ToString());
                if (Fault == "duplicate") response.Headers.Add("x-amz-rdma-reply", "200");
                response.Headers.Add("x-amz-rdma-bytes-transferred", Fault == "short" ? "0" : size.ToString());
                if (Fault == "body") response.Content = new ByteArrayContent([1]);
                if (Fault == "changed") response.Headers.ETag = new EntityTagHeaderValue("\"new\"");
            }
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task MultiWindowGetAndSafeUpload()
    {
        var server = new Server(Size + 17);
        await using var client = server.Client();
        using var stream = new MemoryStream();
        var read = await client.GetToAsync("bucket", "folder/图 +%", stream);
        Assert.Equal(TransferPath.NixlHost, read.Path);
        Assert.True(server.Data.SequenceEqual(stream.ToArray()));
        stream.Position = 0;
        var write = await client.PutFromAsync("bucket", "key", stream, stream.Length);
        Assert.Equal(read.Bytes, write.Bytes);
        Assert.Equal(2, server.Parts);
        Assert.Contains("POST?uploadId=A%2B%2F%3D", server.Requests);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("body")]
    [InlineData("short")]
    [InlineData("cancel")]
    public async Task UnconfirmedPartNeverPublishes(string fault)
    {
        var server = new Server { Fault = fault };
        await using var client = server.Client(RdmaMode.Auto);
        var error = await Record.ExceptionAsync(() => client.PutFromAsync("bucket", "key", new MemoryStream(server.Data), 19));
        Assert.NotNull(error);
        Assert.True(server.Window.Retained);
        Assert.StartsWith("DELETE?", server.Requests.Last());
        Assert.DoesNotContain(server.Requests, r => r.StartsWith("POST?uploadId"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetToAsync("bucket", "key", Stream.Null));
    }

    [Fact]
    public async Task DoNotReplayUnknownCommit()
    {
        var server = new Server { Fault = "commit" };
        await using var client = server.Client();
        var error = await Assert.ThrowsAsync<CommitUnknownException>(() =>
            client.PutFromAsync("bucket", "key", new MemoryStream(server.Data), 19));
        Assert.Equal("A+/=", error.UploadId);
        Assert.Single(server.Requests, x => x.StartsWith("POST?uploadId"));
        Assert.DoesNotContain(server.Requests, r => r.StartsWith("DELETE"));
    }

    [Fact]
    public async Task RejectChangedObjectBeforeWriting()
    {
        var server = new Server { Fault = "changed" };
        await using var client = server.Client();
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => client.GetToAsync("bucket", "key", output, 1, 5));
        Assert.Empty(output.ToArray());
    }

    [Fact]
    public async Task DeviceDescriptorsAdvanceWithoutHostCopies()
    {
        var server = new Server(Size + 3);
        var device = new Window { Cuda = true };
        await using var client = server.Client();
        var result = await client.GetCudaAsync("bucket", "key", 0, null, (_, _) => device, default);
        Assert.Equal(TransferPath.NixlCuda, result.Path);
        Assert.True(device.Released);
        Assert.Empty(device.Data);
    }

    [Fact]
    public async Task IlgpuStagingWithCpuBackend()
    {
        using var context = Context.Create(builder => builder.CPU());
        using var accelerator = context.CreateCPUAccelerator(0);
        using var buffer = accelerator.Allocate1D<byte>(32);
        var server = new Server();
        await using var client = server.Client();
        await client.GetToAcceleratorAsync("bucket", "key", buffer, 4);
        Assert.Equal(server.Data, buffer.GetAsArray1D()[4..23]);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.GetToAcceleratorAsync("bucket", "key", buffer, 31, 0, 2));
    }

    [Fact]
    public void RejectUntrustedEndpoint() =>
        Assert.Throws<ArgumentException>(() => new RdmaObjectClient(Settings, new() { Mode = RdmaMode.Require }));

    [Theory]
    [InlineData("<Error><Code>Failed</Code></Error>")]
    [InlineData("<CompleteMultipartUploadResult/>")]
    [InlineData("<Other><ETag>x</ETag></Other>")]
    [InlineData("")]
    public void RejectInvalidCommit(string xml) =>
        Assert.NotNull(Record.Exception(() => S3XmlHelper.ParseCompleteMultipartUpload(Encoding.UTF8.GetBytes(xml))));

    [Fact]
    public async Task WindowsBridgeWithoutProviderStopsBeforePublication()
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(Path.Combine(AppContext.BaseDirectory, "s3sharp_nixl.dll")) ||
            File.Exists(Path.Combine(AppContext.BaseDirectory, "nixl_capi.dll"))) return;
        var probe = RdmaNative.ProbeHostRegistration();
        Assert.False(probe.Available);
        Assert.Equal(nameof(DllNotFoundException), probe.Failure);
        Assert.Contains("nixl_capi.dll", probe.Detail);
        var server = new Server();
        var options = new RdmaOptions { Mode = RdmaMode.Require, ThresholdBytes = 1, TrustedEndpoint = Settings.Endpoint };
        await using var strict = new RdmaObjectClient(Settings, options, null, server);
        var error = await Assert.ThrowsAsync<DllNotFoundException>(() =>
            strict.PutFromAsync("bucket", "key", new MemoryStream(server.Data), server.Data.Length));
        Assert.Contains("nixl_capi.dll", error.Message);
        Assert.Empty(server.Requests);

        var fallback = new Server();
        await using var auto = new RdmaObjectClient(Settings, options with { Mode = RdmaMode.Auto }, null, fallback);
        using var output = new MemoryStream();
        var result = await auto.GetToAsync("bucket", "key", output);
        Assert.Equal(TransferPath.Http, result.Path);
        Assert.Equal(nameof(DllNotFoundException), result.FallbackReason);
        Assert.Equal(fallback.Data, output.ToArray());
    }

    [Fact]
    public async Task AutoFallsBackBeforePublication()
    {
        var server = new Server();
        await using var client = new RdmaObjectClient(Settings, new()
        {
            Mode = RdmaMode.Auto, ThresholdBytes = 0, TrustedEndpoint = Settings.Endpoint
        }, () => throw new DllNotFoundException(), server);
        using var output = new MemoryStream();
        var result = await client.GetToAsync("bucket", "key", output);
        Assert.Equal(TransferPath.Http, result.Path);
        Assert.Equal(nameof(DllNotFoundException), result.FallbackReason);
        Assert.Equal(server.Data, output.ToArray());
    }

    [Fact]
    public async Task RequireNeverFallsBackOrStartsUpload()
    {
        var server = new Server();
        await using var client = new RdmaObjectClient(Settings, new()
        {
            Mode = RdmaMode.Require, TrustedEndpoint = Settings.Endpoint
        }, () => throw new DllNotFoundException(), server);
        await Assert.ThrowsAsync<DllNotFoundException>(() =>
            client.PutFromAsync("bucket", "key", new MemoryStream(server.Data), server.Data.Length));
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task RejectOverflowAndReadAfterDispose()
    {
        var server = new Server();
        var client = server.Client();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            client.GetToAsync("bucket", "key", Stream.Null, 1, long.MaxValue));
        await client.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.GetToAsync("bucket", "key", Stream.Null));
        Assert.Equal(new[] { "HEAD" }, server.Requests);
    }

    [Fact]
    public async Task ExternalCudaAddressIsBoundedBeforeRegistration()
    {
        int attempts = 0;
        var memory = new CudaDeviceBuffer(4096, 64, 0,
            () => throw new InvalidOperationException(), () => { attempts++; return new MemoryStream(); });
        Assert.Equal((nint)4104, memory.Slice(8, 56));
        Assert.Throws<ArgumentOutOfRangeException>(() => memory.Slice(8, long.MaxValue));
        Assert.Throws<ArgumentOutOfRangeException>(() => memory.Slice(-1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CudaDeviceBuffer(-1, 2, 0, null!, null!));
        await using var client = new Server().Client();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            client.GetToCudaPointerAsync("bucket", "key", memory, destinationOffset: 50));
        Assert.Equal(0, attempts);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.GetToCudaPointerAsync("bucket", "key", memory));
        Assert.Equal(1, attempts);
        Assert.False(memory.IsInUse);
    }

    [Fact]
    public void SafeHandleIsRetainedDuringContextBindingFailure()
    {
        using var handle = new Microsoft.Win32.SafeHandles.SafeFileHandle(1, ownsHandle: false);
        bool held = false;
        var buffer = CudaDeviceBuffer.FromSafeHandle(4096, 64, 0, () =>
        {
            handle.Dispose();
            held = !handle.IsClosed;
            throw new InvalidOperationException();
        }, handle);
        Assert.Throws<InvalidOperationException>(() => buffer.Register(0, 1, ""));
        Assert.True(held);
        Assert.True(handle.IsClosed);
        Assert.False(buffer.IsInUse);
    }
}
