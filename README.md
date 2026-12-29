# S3Sharp

Lightweight, high-performance, NativeAOT-ready S3-compatible client for .NET (MinIO, AWS S3, RustFS, Cloudflare R2, Aliyun OSS, etc.).

## Packages

| Package | Description | Runtime Dependencies (.NET 8+) | Target Frameworks |
|---|---|---|---|
| **`S3Sharp`** | Core S3 client using official `System.Net.Http.HttpClient` (`SocketsHttpHandler`) | **Zero** | `net462`, `netstandard2.0`, `netstandard2.1`, `net6.0`, `net8.0`, `net9.0`, `net10.0`, `net11.0` |
| **`S3Sharp.TouchSocket`** | Optional `TouchSocket.Http` transport provider (`options.UseTouchSocket()`) | `S3Sharp`, `TouchSocket.Http` | `net462`, `netstandard2.0`, `netstandard2.1`, `net6.0`, `net8.0`, `net9.0`, `net10.0`, `net11.0` |
| [`S3Sharp.RustFSRdma`](src/S3Sharp.RustFSRdma/README.md) | Optional RustFS NIXL/UCX transfers to host memory or CUDA pointers | S3Sharp, Linux x64 NIXL/UCX. Experimental Windows x64 DLL requires a separate compatible provider | `net8.0` |
| [`S3Sharp.RustFSRdma.ILGPU`](src/S3Sharp.RustFSRdma/README.md) | Staged accelerator transfers and direct CUDA downloads | S3Sharp.RustFSRdma, ILGPU 1.5.3 | `net8.0` |

## Features

- **Zero-dependency core**: Pure .NET BCL `HttpClient` by default; optional `TouchSocket.Http` transport via pluggable `IS3HttpTransport`.
- **NativeAOT & Trimming ready**: Zero reflection XML (`XmlReader`/`XmlWriter`) and source-generated `System.Text.Json` checkpoints.
- **Full S3 Protocol Coverage**:
  - AWS Signature Version 4, Path-Style & Virtual-Hosted Style, STS `SessionToken`, Presigned URLs (`GET`/`PUT`/`HEAD`/`DELETE`)
  - Bucket management: `CreateBucketAsync`, `DeleteBucketAsync`, `BucketExistsAsync`, `EnsureBucketExistsAsync` (`AutoCreateBucket`), `ListBucketsAsync`, `GetBucketLocationAsync`
  - Object management: `PutObjectAsync` (`ReadOnlyMemory<byte>`, unmanaged `MemoryManager<byte>` zero-copy, `Stream`), `GetObjectAsync` (streaming + Range + `If-Match`), `HeadObjectAsync`, `DeleteObjectAsync`, `DeleteObjectsAsync`, `CopyObjectAsync`, `ListObjectsV2Async`, Tagging CRUD, User Metadata
  - Multipart Upload: `CreateMultipartUploadAsync`, `UploadPartAsync`, `UploadPartCopyAsync`, `ListPartsAsync`, `ListMultipartUploadsAsync`, `CompleteMultipartUploadAsync`, `AbortMultipartUploadAsync`
  - High-level `S3TransferManager`: automatic simple vs parallel multipart upload, parallel Range download, persistent resumable checkpoints, source file & remote ETag change detection, rate limiting, progress reporting

## Quick Start

### 1. Official `HttpClient` (default, zero dependencies)

```csharp
using S3Sharp.Client;
using S3Sharp.Options;
using S3Sharp.Transfer;

using var s3 = new S3Client(new S3ClientOptions
{
    Endpoint = new Uri("http://127.0.0.1:9000"),
    Region = "us-east-1",
    AccessKey = "admin",
    SecretKey = "12345678",
    UsePathStyle = true,
    AutoCreateBucket = true
});

await s3.PutObjectAsync("my-bucket", "hello.txt", "Hello S3Sharp!"u8.ToArray(), "text/plain");
var (bytes, meta) = await s3.GetObjectBytesAsync("my-bucket", "hello.txt");

// Large file parallel multipart upload & parallel Range download
var transfer = new S3TransferManager(s3);
await transfer.UploadFileAsync("my-bucket", "archive.bin", "./large.bin");
await transfer.DownloadFileAsync("my-bucket", "archive.bin", "./downloaded.bin");
```

### 2. Optional `TouchSocket.Http` Transport

```csharp
using S3Sharp.Client;
using S3Sharp.Options;
using S3Sharp.TouchSocket;

var options = new S3ClientOptions
{
    Endpoint = new Uri("http://127.0.0.1:9000"),
    AccessKey = "admin",
    SecretKey = "12345678",
    AutoCreateBucket = true
}.UseTouchSocket();

using var s3 = new S3Client(options);
```

## License

MIT License — see [LICENSE](LICENSE).
