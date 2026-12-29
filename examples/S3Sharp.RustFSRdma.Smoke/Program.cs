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
var options = new RdmaOptions
{
    Mode = args.Contains("--require") || args.Contains("--verify-roce") || args.Contains("--cuda-direct") ? RdmaMode.Require : RdmaMode.Auto,
    ThresholdBytes = 1, TrustedEndpoint = endpoint, AllowPlaintext = true, UcxDevices = "mlx5_0",
    WindowBytes = 5 * 1024 * 1024
};
using var s3 = new S3Client(settings);
await using var client = new RdmaObjectClient(settings, options);
var bucket = "s3sharp-lab-" + Guid.NewGuid().ToString("N")[..12];
const string key = "images/测试 +%/raw.bin";
await s3.CreateBucketAsync(bucket);
try
{
    var bytes = RandomNumberGenerator.GetBytes(options.WindowBytes + 4093);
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
    if (options.Mode == RdmaMode.Require && (put.Path != TransferPath.NixlHost ||
        get.Path != TransferPath.NixlHost || partial.Path != TransferPath.NixlHost))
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
        if (smallPut.Path != TransferPath.NixlHost || smallGet.Path != TransferPath.NixlHost ||
            !smallOutput.ToArray().SequenceEqual(bytes.Take(4093)))
            throw new InvalidDataException("Single-window NIXL mismatch.");
        Console.WriteLine("PASS single-window NIXL 4093 bytes");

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
