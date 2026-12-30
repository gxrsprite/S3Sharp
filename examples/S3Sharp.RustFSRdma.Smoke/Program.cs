using ILGPU;
using ILGPU.Runtime;
using ILGPU.Runtime.CPU;
using ILGPU.Runtime.Cuda;
using S3Sharp.RustFSRdma.ILGPU;
using System.Security.Cryptography;
using S3Sharp.Client;
using S3Sharp.Options;
using S3Sharp.RustFSRdma;

static string Required(string name) => Environment.GetEnvironmentVariable(name) ?? throw new ArgumentException(name);
var endpoint = new Uri(Required("S3_LAB_ENDPOINT"));
if (endpoint.Port != 19180 || endpoint.Host != "10.0.4.203")
    throw new InvalidOperationException("This smoke program only accepts SL08 IRS lab port 19180.");
var settings = new S3ClientOptions
{
    Endpoint = endpoint, AccessKey = Required("S3_LAB_ACCESS"), SecretKey = Required("S3_LAB_SECRET"),
    MaxRetries = 0, RequestTimeout = TimeSpan.FromSeconds(25)
};
bool large = args.Contains("--large");
bool httpOnly = args.Contains("--http");
bool cuObject = args.Contains("--cuobject");
if (httpOnly && (cuObject || args.Contains("--require") || args.Contains("--verify-roce") || args.Contains("--cuda-direct")))
    throw new ArgumentException("HTTP-only and strict RDMA options conflict.");
var hostPath = httpOnly ? TransferPath.Http : cuObject ? TransferPath.CuObjectHost : TransferPath.NixlHost;
var options = new RdmaOptions
{
    Backend = cuObject ? RdmaBackend.CuObject : RdmaBackend.Nixl,
    Mode = httpOnly ? RdmaMode.Off : large || cuObject || args.Contains("--require") || args.Contains("--verify-roce") || args.Contains("--cuda-direct") ? RdmaMode.Require : RdmaMode.Auto,
    ThresholdBytes = 1, TrustedEndpoint = endpoint, AllowPlaintext = true, UcxDevices = "mlx5_0",
    WindowBytes = (large ? 64 : 5) * 1024 * 1024
};
using var s3 = new S3Client(settings);
await using var client = new RdmaObjectClient(settings, options);
var bucket = "s3sharp-lab-" + Guid.NewGuid().ToString("N")[..12];
const string key = "images/测试 +%/raw.bin";
await s3.CreateBucketAsync(bucket);
try
{

    static async Task<(long Reads, long Writes)> Sample(string phase)
    {
        const string root = "/sys/class/infiniband/mlx5_0/ports/1/";
        if (!Directory.Exists(root)) return (-1, -1);
        // mlx5 exposes cached counters. Wait past the refresh interval between phases.
        await Task.Delay(100);
        long Read(string name) => File.Exists(root + name) ? long.Parse(File.ReadAllText(root + name).Trim()) : -1;
        var reads = Read("hw_counters/rx_read_requests");
        var writes = Read("hw_counters/rx_write_requests");
        var sent = Read("counters/port_xmit_data");
        var received = Read("counters/port_rcv_data");
        Console.WriteLine($"{phase} reads={reads} writes={writes} tx={sent} rx={received}");
        return (reads, writes);
    }
    if (large)
    {
        const long length = (4L << 30) + 4093;
        var file = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        await using var input = new FileStream(file, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            65536, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        var block = new byte[1 << 20];
        using var original = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (long pos = 0; pos < length;)
        {
            var n = (int)Math.Min(length - pos, block.Length);
            RandomNumberGenerator.Fill(block.AsSpan(0, n));
            original.AppendData(block, 0, n);
            await input.WriteAsync(block.AsMemory(0, n));
            pos += n;
        }
        input.Position = 0;
        var initial = await Sample("before");
        var sent = await client.PutFromAsync(bucket, key, input, length);
        var afterPut = await Sample("uploaded");
        using var hash = SHA256.Create();
        await using var target = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write);
        var read = await client.GetToAsync(bucket, key, target);
        await target.FlushFinalBlockAsync();
        var afterGet = await Sample("downloaded");
        if (sent.Bytes != length || read.Bytes != length || sent.Path != hostPath || read.Path != hostPath ||
            !original.GetHashAndReset().SequenceEqual(hash.Hash!))
            throw new InvalidDataException("Large object content or transport mismatch.");
        foreach (long boundary in new[] { 2L << 30, 4L << 30 })
        {
            using var slice = new MemoryStream();
            input.Position = boundary - 9;
            await input.ReadExactlyAsync(block.AsMemory(0, 17));
            var result = await client.GetToAsync(bucket, key, slice, boundary - 9, 17);
            if (result.Path != hostPath || !slice.ToArray().AsSpan().SequenceEqual(block.AsSpan(0, 17)))
                throw new InvalidDataException($"Boundary mismatch at {boundary}.");
        }
        var afterRange = await Sample("ranged");
        if (args.Contains("--verify-roce") && (initial.Reads < 0 || initial.Writes < 0 ||
            afterPut.Reads <= initial.Reads || afterGet.Writes <= afterPut.Writes || afterRange.Writes <= afterGet.Writes))
            throw new InvalidDataException("Missing large object RDMA counter increments.");
        if (args.Contains("--cpu") || args.Contains("--cuda") || args.Contains("--cuda-direct"))
        {
            bool direct = args.Contains("--cuda-direct");
            bool useGpu = direct || args.Contains("--cuda");
            using var ctx = Context.Create(b => { if (useGpu) b.Cuda(); else b.CPU(); });
            using Accelerator accel = useGpu ? ctx.CreateCudaAccelerator(0) : ctx.CreateCPUAccelerator(0);
            using var directResult = direct
                ? await client.GetToCudaDirectAsync(bucket, key, (CudaAccelerator)accel, length)
                : null;
            using var staged = direct ? null : accel.Allocate1D<byte>(length);
            var data = directResult?.Buffer ?? staged!;
            var transfer = directResult?.Transfer ?? await client.GetToAcceleratorAsync(bucket, key, data);
            var expectedPath = direct ? (cuObject ? TransferPath.CuObjectCuda : TransferPath.NixlCuda) : hostPath;
            if (transfer.Bytes != length || transfer.Path != expectedPath)
                throw new InvalidDataException("Wrong accelerator transfer path.");
            using var check = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using (accel.BindScoped())
            {
                for (long at = 0; at < length;)
                {
                    int count = (int)Math.Min(length - at, block.Length);
                    data.View.SubView(at, count).CopyToCPU(accel.DefaultStream, block.AsSpan(0, count));
                    check.AppendData(block, 0, count);
                    at += count;
                }
            }
            if (!check.GetHashAndReset().SequenceEqual(hash.Hash!))
                throw new InvalidDataException("Large accelerator mismatch.");
            var afterAccelerator = await Sample("accelerator");
            if (args.Contains("--verify-roce") && afterAccelerator.Writes <= afterRange.Writes)
                throw new InvalidDataException("Missing accelerator RDMA writes.");
            Console.WriteLine($"PASS accelerator={accel.AcceleratorType} path={transfer.Path} bytes={length}");
        }
        Console.WriteLine($"PASS bytes={read.Bytes} path={read.Path} boundaries=2GiB,4GiB SHA256={Convert.ToHexString(hash.Hash!)}");
        return;
    }
    var bytes = RandomNumberGenerator.GetBytes(options.WindowBytes + 4093);
    using var source = new MemoryStream(bytes);
    var before = await Sample("before");
    var put = await client.PutFromAsync(bucket, key, source, bytes.Length);
    var uploaded = await Sample("uploaded");
    using var sink = new MemoryStream();
    var get = await client.GetToAsync(bucket, key, sink);
    if (!sink.ToArray().SequenceEqual(bytes)) throw new InvalidDataException("GET mismatch");
    var downloaded = await Sample("downloaded");
    using var range = new MemoryStream();
    var partial = await client.GetToAsync(bucket, key, range, options.WindowBytes - 3, 17);
    if (!range.ToArray().SequenceEqual(bytes.Skip(options.WindowBytes - 3).Take(17)))
        throw new InvalidDataException("Range mismatch");
    var ranged = await Sample("ranged");
    if (options.Mode == RdmaMode.Require && (put.Path != hostPath ||
        get.Path != hostPath || partial.Path != hostPath))
        throw new InvalidOperationException("Strict RDMA transport required.");
    if (args.Contains("--verify-roce") && (options.Mode != RdmaMode.Require ||
        before.Reads < 0 || before.Writes < 0 || uploaded.Reads <= before.Reads ||
        downloaded.Writes <= uploaded.Writes || ranged.Writes <= downloaded.Writes))
        throw new InvalidDataException("Missing per-phase mlx5 RDMA request increments.");
    var http = await s3.GetObjectBytesAsync(bucket, key);
    if (!bytes.SequenceEqual(http.Data)) throw new InvalidDataException("HTTP mismatch");
    if (options.Mode == RdmaMode.Require && !args.Contains("--cuda") && !args.Contains("--cpu") && !args.Contains("--cuda-direct"))
    {
        using var small = new MemoryStream(bytes, 0, 4093, writable: false);
        var smallPut = await client.PutFromAsync(bucket, key, small, 4093);
        using var smallOutput = new MemoryStream();
        var smallGet = await client.GetToAsync(bucket, key, smallOutput);
        if (smallPut.Path != hostPath || smallGet.Path != hostPath ||
            !smallOutput.ToArray().SequenceEqual(bytes.Take(4093)))
            throw new InvalidDataException("Single-window RDMA mismatch.");
        Console.WriteLine("PASS single-window RDMA 4093 bytes");

    }
    if (args.Contains("--cuda-direct"))
    {
        using var context = Context.Create(b => b.Cuda());
        using var gpu = context.CreateCudaAccelerator(0);
        using var download = await client.GetToCudaDirectAsync(bucket, key, gpu, bytes.Length);
        if (!download.Buffer.GetAsArray1D().SequenceEqual(bytes)) throw new InvalidDataException("CUDA mismatch");
        Console.WriteLine("PASS registered CUDA buffer");
    }
    else if (args.Contains("--cpu") || args.Contains("--cuda"))
    {
        bool cuda = args.Contains("--cuda");
        using var context = Context.Create(b => { if (cuda) b.Cuda(); else b.CPU(); });
        using Accelerator device = cuda ? context.CreateCudaAccelerator(0) : context.CreateCPUAccelerator(0);
        using var buffer = device.Allocate1D<byte>(bytes.Length);
        await client.GetToAcceleratorAsync(bucket, key, buffer);
        if (!buffer.GetAsArray1D().SequenceEqual(bytes)) throw new InvalidDataException("ILGPU mismatch");
        Console.WriteLine($"PASS staged ILGPU {device.AcceleratorType}");
    }
    Console.WriteLine($"PASS bytes={get.Bytes} upload={put.Path} download={get.Path} range={partial.Bytes} rangePath={partial.Path} reason={get.FallbackReason} SHA256={Convert.ToHexString(SHA256.HashData(bytes))}");
}
finally
{
    try { await s3.DeleteObjectAsync(bucket, key); } catch (Exception ex) { Console.Error.WriteLine(ex.Message); }
    await s3.DeleteBucketAsync(bucket);
}
