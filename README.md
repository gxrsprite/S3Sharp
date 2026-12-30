# S3Sharp

Lightweight, high-performance, NativeAOT-ready S3-compatible client for .NET (MinIO, AWS S3, RustFS, Cloudflare R2, Aliyun OSS, etc.).

## Packages

| Package | Description | Runtime Dependencies (.NET 8+) | Target Frameworks |
|---|---|---|---|
| [`S3Sharp`](https://www.nuget.org/packages/S3Sharp/) | Core S3 client using official `System.Net.Http.HttpClient` (`SocketsHttpHandler`) | **Zero** | `net462`, `netstandard2.0`, `netstandard2.1`, `net6.0`, `net8.0`, `net9.0`, `net10.0`, `net11.0` |
| [`S3Sharp.TouchSocket`](https://www.nuget.org/packages/S3Sharp.TouchSocket/) | Optional `TouchSocket.Http` transport provider (`options.UseTouchSocket()`) | [`S3Sharp`](https://www.nuget.org/packages/S3Sharp/), [`TouchSocket.Http`](https://www.nuget.org/packages/TouchSocket.Http/) | `net462`, `netstandard2.0`, `netstandard2.1`, `net6.0`, `net8.0`, `net9.0`, `net10.0`, `net11.0` |
| [`S3Sharp.RustFSRdma`](https://www.nuget.org/packages/S3Sharp.RustFSRdma/) | RustFS multipart uploads and full or range downloads over RDMA | [`S3Sharp`](https://www.nuget.org/packages/S3Sharp/), Linux x64, NIXL/UCX or cuObject | `net8.0`, `net9.0`, `net10.0`, `net11.0` |
| [`S3Sharp.RustFSRdma.ILGPU`](https://www.nuget.org/packages/S3Sharp.RustFSRdma.ILGPU/) | ILGPU staging and experimental direct CUDA downloads | [`S3Sharp.RustFSRdma`](https://www.nuget.org/packages/S3Sharp.RustFSRdma/), [`ILGPU`](https://www.nuget.org/packages/ILGPU/) 1.5.3 | `net8.0`, `net9.0`, `net10.0`, `net11.0` |

**RustFS RDMA is supported on Linux x64 only.** Select the [backend matching the RustFS server build](https://www.nuget.org/packages/S3Sharp.RustFSRdma/) with `RdmaOptions.Backend`. Windows and macOS clients can use ordinary S3 HTTP transfers. The core client and TouchSocket transport have no RDMA dependency.

## RustFS RDMA 1.2.0

- Choose NIXL/UCX or NVIDIA cuObject with the same client. HTTP remains the default.
- Stream objects beyond 4 GiB with 64-bit offsets. Both RDMA backends passed host-memory and ILGPU CPU tests over RoCE. Direct CUDA downloads remain experimental.
- Both extensions target .NET 8 through 11 and use S3Sharp 1.1.0.

## What's new in 1.1.0

- Read `VersionId` and `ContentRange` from object metadata.
- Multipart completion now reports embedded S3 errors even on HTTP 200 and rejects malformed results or missing ETags.
- Two optional [RustFS RDMA packages](https://github.com/gxrsprite/S3Sharp/blob/main/src/S3Sharp.RustFSRdma/README.md) add host-memory transfers and ILGPU integration. Direct CUDA downloads are experimental.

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

MIT License — see [LICENSE](https://github.com/gxrsprite/S3Sharp/blob/main/LICENSE).
