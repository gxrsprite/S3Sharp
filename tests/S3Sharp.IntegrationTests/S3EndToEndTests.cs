using System.Buffers;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using S3Sharp.Client;
using S3Sharp.Exceptions;
using S3Sharp.Options;
using S3Sharp.TouchSocket;
using S3Sharp.Transfer;
using Xunit;

namespace S3Sharp.IntegrationTests;

public sealed class S3EndToEndTests
{
    private static S3Client CreateClient(Uri endpoint, bool useTouchSocket, Action<S3ClientOptions>? configure = null)
    {
        var opts = new S3ClientOptions
        {
            Endpoint = endpoint,
            Region = "us-east-1",
            AccessKey = "admin",
            SecretKey = "12345678",
            UsePathStyle = true
        };
        configure?.Invoke(opts);
        if (useTouchSocket) opts.UseTouchSocket();
        return new S3Client(opts);
    }

    [Theory]
    [InlineData(false)] // Official HttpClient
    [InlineData(true)]  // TouchSocket.Http
    public async Task BucketAndObjectCrud_UnmanagedMemory_Tags_Copy_DeleteObjects_Work(bool useTouchSocket)
    {
        using var server = new InMemoryS3HttpServer();
        using var client = CreateClient(server.Endpoint, useTouchSocket);

        Assert.False(await client.BucketExistsAsync("photos"));
        await client.CreateBucketAsync("photos");
        Assert.True(await client.BucketExistsAsync("photos"));
        Assert.Contains(await client.ListBucketsAsync(), b => b.Name == "photos");
        Assert.Equal("us-east-1", await client.GetBucketLocationAsync("photos"));

        var payload = new byte[48 * 1024 + 19];
        RandomNumberGenerator.Fill(payload);
        using var unmanaged = new UnmanagedByteMemoryManager(payload);

        var putRes = await client.PutObjectAsync(
            "photos", "cam1/frame001.raw", unmanaged, "application/octet-stream",
            userMetadata: new Dictionary<string, string> { ["camera"] = "basler-01" });
        Assert.False(string.IsNullOrEmpty(putRes.ETag));

        var head = await client.HeadObjectAsync("photos", "cam1/frame001.raw");
        Assert.Equal(payload.Length, head.ContentLength);
        Assert.Equal("basler-01", head.UserMetadata["camera"]);

        var (fullBytes, _) = await client.GetObjectBytesAsync("photos", "cam1/frame001.raw");
        Assert.Equal(payload, fullBytes);

        var (rangeBytes, _) = await client.GetObjectBytesAsync("photos", "cam1/frame001.raw", 100, 199);
        Assert.Equal(payload[100..200], rangeBytes);

        await client.PutObjectTaggingAsync("photos", "cam1/frame001.raw", new Dictionary<string, string> { ["shift"] = "night" });
        Assert.Equal("night", (await client.GetObjectTaggingAsync("photos", "cam1/frame001.raw"))["shift"]);
        await client.DeleteObjectTaggingAsync("photos", "cam1/frame001.raw");
        Assert.Empty(await client.GetObjectTaggingAsync("photos", "cam1/frame001.raw"));

        await client.CopyObjectAsync("photos", "cam1/frame001.raw", "photos", "cam1/frame001-copy.raw");
        Assert.Equal(2, (await client.ListObjectsV2Async("photos", prefix: "cam1/")).Contents.Count);

        var delRes = await client.DeleteObjectsAsync("photos", ["cam1/frame001.raw", "cam1/frame001-copy.raw"]);
        Assert.Equal(2, delRes.DeletedKeys.Count);

        await Assert.ThrowsAsync<S3ObjectNotFoundException>(() => client.HeadObjectAsync("photos", "cam1/frame001.raw"));
        await client.DeleteBucketAsync("photos");
        Assert.False(await client.BucketExistsAsync("photos"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MultipartLifecycle_AutoCreateBucket_TransferManager_And_Retry_Work(bool useTouchSocket)
    {
        using var server = new InMemoryS3HttpServer();
        var tempDir = Path.Combine(Path.GetTempPath(), "s3sharp_tx_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            using var client = CreateClient(server.Endpoint, useTouchSocket, o =>
            {
                o.AutoCreateBucket = true;
                o.MultipartThresholdBytes = 128 * 1024;
                o.DefaultPartSizeBytes = 64 * 1024;
                o.MaxConcurrency = 4;
                o.MaxRetries = 3;
                o.RetryBaseDelay = TimeSpan.FromMilliseconds(20);
                o.CheckpointDirectory = Path.Combine(tempDir, "ckpt");
            });

            // 1. Multipart full lifecycle (UploadPart + UploadPartCopy + ListParts + ListUploads + Complete + Abort)
            await client.PutObjectAsync("mp-bkt", "src.bin", Encoding.UTF8.GetBytes("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ"));
            var uid = await client.CreateMultipartUploadAsync("mp-bkt", "combined.bin");
            Assert.Contains((await client.ListMultipartUploadsAsync("mp-bkt")).Uploads, u => u.UploadId == uid);

            var p1 = await client.UploadPartAsync("mp-bkt", "combined.bin", uid, 1, Encoding.UTF8.GetBytes("HDR:"));
            var p2 = await client.UploadPartCopyAsync("mp-bkt", "src.bin", "mp-bkt", "combined.bin", uid, 2, 10, 19);
            Assert.Equal(2, (await client.ListPartsAsync("mp-bkt", "combined.bin", uid)).Parts.Count);
            await client.CompleteMultipartUploadAsync("mp-bkt", "combined.bin", uid, [p1, p2]);
            var (combined, _) = await client.GetObjectBytesAsync("mp-bkt", "combined.bin");
            Assert.Equal("HDR:ABCDEFGHIJ", Encoding.UTF8.GetString(combined));

            var abortUid = await client.CreateMultipartUploadAsync("mp-bkt", "abort.bin");
            await client.AbortMultipartUploadAsync("mp-bkt", "abort.bin", abortUid);
            Assert.DoesNotContain((await client.ListMultipartUploadsAsync("mp-bkt")).Uploads, u => u.UploadId == abortUid);

            // 2. S3TransferManager + transient 503 retry + Range download
            var srcPath = Path.Combine(tempDir, "large.bin");
            var dstPath = Path.Combine(tempDir, "down.bin");
            var payload = new byte[280 * 1024 + 33];
            RandomNumberGenerator.Fill(payload);
            await File.WriteAllBytesAsync(srcPath, payload);

            server.InjectTransient503(2);
            var transfer = new S3TransferManager(client);
            var etag = await transfer.UploadFileAsync("archive", "2026/large.bin", srcPath);
            Assert.False(string.IsNullOrEmpty(etag));

            var meta = await transfer.DownloadFileAsync("archive", "2026/large.bin", dstPath);
            Assert.Equal(payload.Length, meta.ContentLength);
            Assert.Equal(payload, await File.ReadAllBytesAsync(dstPath));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "RealEndpoint")]
    public async Task RealMinio_FullWorkflow_WorksForBothTransports(bool useTouchSocket)
    {
        var ep = Environment.GetEnvironmentVariable("S3_TEST_ENDPOINT");
        var ak = Environment.GetEnvironmentVariable("S3_TEST_ACCESS_KEY");
        var sk = Environment.GetEnvironmentVariable("S3_TEST_SECRET_KEY");
        if (string.IsNullOrWhiteSpace(ep) || string.IsNullOrWhiteSpace(ak) || string.IsNullOrWhiteSpace(sk)) return;

        var bucket = "s3sharp-real-" + (useTouchSocket ? "ts-" : "hc-") + Guid.NewGuid().ToString("N")[..6];
        var tmpDir = Path.Combine(Path.GetTempPath(), "s3sharp_real_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);

        var opts = new S3ClientOptions
        {
            Endpoint = new Uri(ep),
            Region = Environment.GetEnvironmentVariable("S3_TEST_REGION") ?? "us-east-1",
            AccessKey = ak,
            SecretKey = sk,
            UsePathStyle = true,
            AutoCreateBucket = true,
            MultipartThresholdBytes = 10 * 1024 * 1024,
            DefaultPartSizeBytes = 5 * 1024 * 1024,
            MaxConcurrency = 4
        };
        if (useTouchSocket) opts.UseTouchSocket();

        using var client = new S3Client(opts);
        try
        {
            var raw = Encoding.UTF8.GetBytes("S3Sharp real MinIO 中文路径测试 2026!");
            await client.PutObjectAsync(bucket, "目录/测试 文件.txt", raw, "text/plain",
                userMetadata: new Dictionary<string, string> { ["transport"] = useTouchSocket ? "touchsocket" : "httpclient" },
                tags: new Dictionary<string, string> { ["env"] = "real-minio" });

            var head = await client.HeadObjectAsync(bucket, "目录/测试 文件.txt");
            Assert.Equal(raw.Length, head.ContentLength);
            Assert.Equal("real-minio", (await client.GetObjectTaggingAsync(bucket, "目录/测试 文件.txt"))["env"]);

            // Presigned PUT & GET
            using var stdHttp = new HttpClient(new HttpClientHandler { UseProxy = false });
            var preData = Encoding.UTF8.GetBytes("presigned-s3sharp");
            using (var r = await stdHttp.PutAsync(client.GetPresignedUrl("PUT", bucket, "pre/a.txt", TimeSpan.FromMinutes(5)), new ByteArrayContent(preData)))
                Assert.True(r.IsSuccessStatusCode);
            Assert.Equal(preData, await stdHttp.GetByteArrayAsync(client.GetPresignedUrl("GET", bucket, "pre/a.txt", TimeSpan.FromMinutes(5))));

            // 11MB Multipart upload + Range download
            var bigSrc = Path.Combine(tmpDir, "big11m.bin");
            var bigDst = Path.Combine(tmpDir, "big11m_down.bin");
            var bigData = new byte[11 * 1024 * 1024 + 17];
            RandomNumberGenerator.Fill(bigData);
            await File.WriteAllBytesAsync(bigSrc, bigData);

            var transfer = new S3TransferManager(client);
            await transfer.UploadFileAsync(bucket, "big/11m.bin", bigSrc);
            await transfer.DownloadFileAsync(bucket, "big/11m.bin", bigDst);
            Assert.Equal(SHA256.HashData(bigData), SHA256.HashData(await File.ReadAllBytesAsync(bigDst)));

            var listed = await client.ListObjectsV2Async(bucket);
            await client.DeleteObjectsAsync(bucket, listed.Contents.Select(c => c.Key));
            await client.DeleteBucketAsync(bucket);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
            try
            {
                if (await client.BucketExistsAsync(bucket))
                {
                    var rem = await client.ListObjectsV2Async(bucket);
                    if (rem.Contents.Count > 0) await client.DeleteObjectsAsync(bucket, rem.Contents.Select(c => c.Key));
                    await client.DeleteBucketAsync(bucket);
                }
            }
            catch { }
        }
    }

    private sealed unsafe class UnmanagedByteMemoryManager : MemoryManager<byte>
    {
        private readonly IntPtr m_ptr;
        private readonly int m_length;
        private bool m_disposed;

        public UnmanagedByteMemoryManager(ReadOnlySpan<byte> source)
        {
            m_length = source.Length;
            m_ptr = Marshal.AllocHGlobal(m_length);
            source.CopyTo(new Span<byte>((void*)m_ptr, m_length));
        }

        public override Span<byte> GetSpan() => new((void*)m_ptr, m_length);
        public override MemoryHandle Pin(int elementIndex = 0) => new((byte*)m_ptr + elementIndex);
        public override void Unpin() { }
        protected override void Dispose(bool disposing)
        {
            if (!m_disposed) { m_disposed = true; Marshal.FreeHGlobal(m_ptr); }
        }
    }
}
