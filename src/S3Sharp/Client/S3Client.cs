using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using S3Sharp.Auth;
using S3Sharp.Exceptions;
using S3Sharp.Internal;
using S3Sharp.Models;
using S3Sharp.Options;
using S3Sharp.Transport;
using S3Sharp.Xml;

namespace S3Sharp.Client;

/// <summary>
/// 轻量高性能 S3 兼容客户端（默认使用官方 <see cref="HttpClient"/>，支持通过 <see cref="S3ClientOptions.TransportFactory"/> 切换为 TouchSocket.Http 等传输层）。
/// </summary>
public sealed class S3Client : IDisposable
{
    private readonly S3ClientOptions m_options;
    private readonly IS3HttpTransport m_transport;
    private readonly S3RateLimiter? m_rateLimiter;
    private readonly ConcurrentDictionary<string, byte> m_knownBuckets = new(StringComparer.Ordinal);
    private bool m_disposed;

    /// <summary>初始化 <see cref="S3Client"/> 实例。</summary>
    public S3Client(S3ClientOptions options)
    {
        m_options = options ?? throw new ArgumentNullException(nameof(options));
        if (options.Endpoint is null || !options.Endpoint.IsAbsoluteUri)
        {
            throw new ArgumentException("S3ClientOptions.Endpoint must be an absolute URI.", nameof(options));
        }

        m_transport = options.TransportFactory is not null
            ? options.TransportFactory(options)
            : new HttpClientS3Transport(options);

        if (options.MaxBytesPerSecond is > 0)
        {
            m_rateLimiter = new S3RateLimiter(options.MaxBytesPerSecond.Value);
        }
    }

    /// <summary>客户端配置选项。</summary>
    public S3ClientOptions Options => m_options;

    #region 存储桶管理

    /// <summary>创建存储桶。</summary>
    public async Task CreateBucketAsync(string bucket, CancellationToken cancellationToken = default)
    {
        ValidateBucketName(bucket);
        byte[]? body = null;
        if (!string.Equals(m_options.Region, "us-east-1", StringComparison.OrdinalIgnoreCase))
        {
            body = S3XmlHelper.BuildCreateBucketConfiguration(m_options.Region);
        }

        await SendMemoryAsync(
            "PUT", bucket, null, null, null,
            body is not null ? body : null,
            body is not null ? "application/xml" : null,
            static (resp, _) => Task.FromResult(resp.StatusCode),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        m_knownBuckets.TryAdd(bucket, 0);
    }

    /// <summary>删除存储桶。</summary>
    public async Task DeleteBucketAsync(string bucket, CancellationToken cancellationToken = default)
    {
        ValidateBucketName(bucket);
        await SendMemoryAsync(
            "DELETE", bucket, null, null, null, null, null,
            static (resp, _) => Task.FromResult(resp.StatusCode),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        m_knownBuckets.TryRemove(bucket, out _);
    }

    /// <summary>确保目标存储桶存在；若不存在则自动创建。</summary>
    public async Task EnsureBucketExistsAsync(string bucket, CancellationToken cancellationToken = default)
    {
        ValidateBucketName(bucket);
        if (m_knownBuckets.ContainsKey(bucket)) return;

        if (await BucketExistsAsync(bucket, cancellationToken).ConfigureAwait(false))
        {
            m_knownBuckets.TryAdd(bucket, 0);
            return;
        }

        try
        {
            await CreateBucketAsync(bucket, cancellationToken).ConfigureAwait(false);
        }
        catch (S3Exception ex) when (ex.StatusCode == 409 &&
            (string.Equals(ex.ErrorCode, "BucketAlreadyOwnedByYou", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(ex.ErrorCode, "BucketAlreadyExists", StringComparison.OrdinalIgnoreCase)))
        {
            m_knownBuckets.TryAdd(bucket, 0);
        }
    }

    /// <summary>判断存储桶是否存在。</summary>
    public async Task<bool> BucketExistsAsync(string bucket, CancellationToken cancellationToken = default)
    {
        ValidateBucketName(bucket);
        try
        {
            await SendMemoryAsync(
                "HEAD", bucket, null, null, null, null, null,
                static (resp, _) => Task.FromResult(resp.StatusCode),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (S3Exception ex) when (ex.StatusCode == 404)
        {
            return false;
        }
    }

    /// <summary>查询所有存储桶列表。</summary>
    public async Task<List<S3BucketInfo>> ListBucketsAsync(CancellationToken cancellationToken = default)
    {
        return await SendMemoryAsync(
            "GET", null, null, null, null, null, null,
            async (resp, ct) => S3XmlHelper.ParseListBuckets(await resp.ReadBodyAsBytesAsync(ct).ConfigureAwait(false)),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>查询存储桶所在区域。</summary>
    public async Task<string> GetBucketLocationAsync(string bucket, CancellationToken cancellationToken = default)
    {
        ValidateBucketName(bucket);
        return await SendMemoryAsync(
            "GET", bucket, null, [("location", string.Empty)], null, null, null,
            async (resp, ct) => S3XmlHelper.ParseBucketLocation(await resp.ReadBodyAsBytesAsync(ct).ConfigureAwait(false)),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    #endregion

    #region 对象管理

    /// <summary>上传只读内存（支持 byte[]、Memory、ReadOnlyMemory、非托管 MemoryManager），零额外复制。</summary>
    public async Task<PutObjectResult> PutObjectAsync(
        string bucket,
        string key,
        ReadOnlyMemory<byte> data,
        string contentType = "application/octet-stream",
        IReadOnlyDictionary<string, string>? userMetadata = null,
        IReadOnlyDictionary<string, string>? tags = null,
        Action<long>? onBytesWritten = null,
        CancellationToken cancellationToken = default)
    {
        ValidateBucketAndKey(bucket, key);
        if (m_options.AutoCreateBucket)
        {
            await EnsureBucketExistsAsync(bucket, cancellationToken).ConfigureAwait(false);
        }

        var headers = BuildMetadataAndTagHeaders(userMetadata, tags);
        Task<PutObjectResult> ExecuteAsync() => SendMemoryAsync(
            "PUT", bucket, key, null, headers, data, contentType,
            static (resp, _) => Task.FromResult(new PutObjectResult
            {
                ETag = resp.GetHeader("ETag")?.Trim('"'),
                VersionId = resp.GetHeader("x-amz-version-id")
            }),
            onBytesWritten: onBytesWritten,
            useThrottle: true,
            cancellationToken: cancellationToken);

        try
        {
            return await ExecuteAsync().ConfigureAwait(false);
        }
        catch (S3BucketNotFoundException) when (m_options.AutoCreateBucket)
        {
            m_knownBuckets.TryRemove(bucket, out _);
            await EnsureBucketExistsAsync(bucket, cancellationToken).ConfigureAwait(false);
            return await ExecuteAsync().ConfigureAwait(false);
        }
    }

    /// <summary>直接上传基于 <see cref="MemoryManager{T}"/> 的非托管内存对象，零额外复制。</summary>
    public Task<PutObjectResult> PutObjectAsync(
        string bucket,
        string key,
        MemoryManager<byte> memoryManager,
        string contentType = "application/octet-stream",
        IReadOnlyDictionary<string, string>? userMetadata = null,
        IReadOnlyDictionary<string, string>? tags = null,
        CancellationToken cancellationToken = default)
    {
        CompatHelper.ThrowIfNull(memoryManager, nameof(memoryManager));
        return PutObjectAsync(bucket, key, (ReadOnlyMemory<byte>)memoryManager.Memory, contentType, userMetadata, tags, null, cancellationToken);
    }

    /// <summary>流式上传定长 Stream 作为对象。</summary>
    public async Task<PutObjectResult> PutObjectAsync(
        string bucket,
        string key,
        Stream stream,
        long contentLength,
        string contentType = "application/octet-stream",
        IReadOnlyDictionary<string, string>? userMetadata = null,
        IReadOnlyDictionary<string, string>? tags = null,
        Action<long>? onBytesWritten = null,
        CancellationToken cancellationToken = default)
    {
        ValidateBucketAndKey(bucket, key);
        CompatHelper.ThrowIfNull(stream, nameof(stream));
        if (m_options.AutoCreateBucket)
        {
            await EnsureBucketExistsAsync(bucket, cancellationToken).ConfigureAwait(false);
        }

        var startPos = stream.CanSeek ? stream.Position : -1;
        var headers = BuildMetadataAndTagHeaders(userMetadata, tags);
        var payloadHash = m_options.UseUnsignedPayloadForStreams
            ? AwsSigV4Signer.UnsignedPayload
            : await ComputeStreamSha256Async(stream, contentLength, cancellationToken).ConfigureAwait(false);

        Task<PutObjectResult> ExecuteAsync() => SendStreamAsync(
            "PUT", bucket, key, null, headers, stream, startPos, contentLength, contentType, payloadHash,
            static (resp, _) => Task.FromResult(new PutObjectResult
            {
                ETag = resp.GetHeader("ETag")?.Trim('"'),
                VersionId = resp.GetHeader("x-amz-version-id")
            }),
            onBytesWritten: onBytesWritten,
            cancellationToken: cancellationToken);

        try
        {
            return await ExecuteAsync().ConfigureAwait(false);
        }
        catch (S3BucketNotFoundException) when (m_options.AutoCreateBucket && stream.CanSeek && startPos >= 0)
        {
            m_knownBuckets.TryRemove(bucket, out _);
            await EnsureBucketExistsAsync(bucket, cancellationToken).ConfigureAwait(false);
            return await ExecuteAsync().ConfigureAwait(false);
        }
    }

    /// <summary>流式下载对象（支持可选 Range 字节范围与 If-Match 条件）到目标 Stream。</summary>
    public async Task<S3ObjectMetadata> GetObjectAsync(
        string bucket,
        string key,
        Stream destination,
        long? rangeStart = null,
        long? rangeEnd = null,
        string? ifMatchETag = null,
        Action<long>? onBytesRead = null,
        CancellationToken cancellationToken = default)
    {
        ValidateBucketAndKey(bucket, key);
        CompatHelper.ThrowIfNull(destination, nameof(destination));

        Dictionary<string, string>? headers = null;
        if (rangeStart.HasValue)
        {
            headers ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            headers["Range"] = rangeEnd.HasValue
                ? $"bytes={rangeStart.Value}-{rangeEnd.Value}"
                : $"bytes={rangeStart.Value}-";
        }
        if (!string.IsNullOrEmpty(ifMatchETag))
        {
            headers ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            headers["If-Match"] = ifMatchETag!.StartsWith("\"", StringComparison.Ordinal) ? ifMatchETag : $"\"{ifMatchETag}\"";
        }

        Func<int, CancellationToken, ValueTask>? throttle = m_rateLimiter is not null
            ? m_rateLimiter.ThrottleAsync
            : null;

        return await SendMemoryAsync(
            "GET", bucket, key, null, headers, null, null,
            async (resp, ct) =>
            {
                var meta = ParseObjectMetadata(resp);
                await resp.CopyBodyToAsync(destination, throttle, onBytesRead, ct).ConfigureAwait(false);
                return meta;
            },
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>下载对象并返回字节数组。</summary>
    public async Task<(byte[] Data, S3ObjectMetadata Metadata)> GetObjectBytesAsync(
        string bucket,
        string key,
        long? rangeStart = null,
        long? rangeEnd = null,
        CancellationToken cancellationToken = default)
    {
        using var ms = new MemoryStream();
        var meta = await GetObjectAsync(bucket, key, ms, rangeStart, rangeEnd, null, null, cancellationToken).ConfigureAwait(false);
        return (ms.ToArray(), meta);
    }

    /// <summary>获取对象元数据（HeadObject）。</summary>
    public async Task<S3ObjectMetadata> HeadObjectAsync(string bucket, string key, CancellationToken cancellationToken = default)
    {
        ValidateBucketAndKey(bucket, key);
        return await SendMemoryAsync(
            "HEAD", bucket, key, null, null, null, null,
            static (resp, _) => Task.FromResult(ParseObjectMetadata(resp)),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>删除单个对象。</summary>
    public async Task DeleteObjectAsync(string bucket, string key, CancellationToken cancellationToken = default)
    {
        ValidateBucketAndKey(bucket, key);
        await SendMemoryAsync(
            "DELETE", bucket, key, null, null, null, null,
            static (resp, _) => Task.FromResult(resp.StatusCode),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>批量删除对象（DeleteObjects）。</summary>
    public async Task<DeleteObjectsResult> DeleteObjectsAsync(
        string bucket,
        IEnumerable<string> keys,
        bool quiet = false,
        CancellationToken cancellationToken = default)
    {
        ValidateBucketName(bucket);
        var xml = S3XmlHelper.BuildDeleteObjectsXml(keys, quiet);
        var md5 = Convert.ToBase64String(CompatHelper.Md5HashData(xml));

        return await SendMemoryAsync(
            "POST", bucket, null, [("delete", string.Empty)],
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Content-MD5"] = md5 },
            xml, "application/xml",
            async (resp, ct) => S3XmlHelper.ParseDeleteObjectsResult(await resp.ReadBodyAsBytesAsync(ct).ConfigureAwait(false)),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>服务端复制对象（CopyObject）。</summary>
    public async Task<CopyObjectResult> CopyObjectAsync(
        string sourceBucket,
        string sourceKey,
        string destBucket,
        string destKey,
        IReadOnlyDictionary<string, string>? replaceMetadata = null,
        CancellationToken cancellationToken = default)
    {
        ValidateBucketAndKey(sourceBucket, sourceKey);
        ValidateBucketAndKey(destBucket, destKey);
        if (m_options.AutoCreateBucket)
        {
            await EnsureBucketExistsAsync(destBucket, cancellationToken).ConfigureAwait(false);
        }

        var copySource = $"/{AwsSigV4Signer.AwsUriEncode(sourceBucket, true)}/{AwsSigV4Signer.AwsUriEncode(sourceKey.TrimStart('/'), false)}";
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["x-amz-copy-source"] = copySource };
        if (replaceMetadata is not null)
        {
            headers["x-amz-metadata-directive"] = "REPLACE";
            foreach (var kv in replaceMetadata) headers["x-amz-meta-" + kv.Key.ToLowerInvariant()] = kv.Value;
        }

        return await SendMemoryAsync(
            "PUT", destBucket, destKey, null, headers, null, null,
            async (resp, ct) => S3XmlHelper.ParseCopyObjectResult(await resp.ReadBodyAsBytesAsync(ct).ConfigureAwait(false)),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>分页列举对象（ListObjectsV2）。</summary>
    public async Task<ListObjectsV2Result> ListObjectsV2Async(
        string bucket,
        string? prefix = null,
        string? delimiter = null,
        int? maxKeys = null,
        string? continuationToken = null,
        string? startAfter = null,
        CancellationToken cancellationToken = default)
    {
        ValidateBucketName(bucket);
        var q = new List<(string, string)> { ("list-type", "2") };
        if (!string.IsNullOrEmpty(prefix)) q.Add(("prefix", prefix!));
        if (!string.IsNullOrEmpty(delimiter)) q.Add(("delimiter", delimiter!));
        if (maxKeys.HasValue) q.Add(("max-keys", maxKeys.Value.ToString(CultureInfo.InvariantCulture)));
        if (!string.IsNullOrEmpty(continuationToken)) q.Add(("continuation-token", continuationToken!));
        if (!string.IsNullOrEmpty(startAfter)) q.Add(("start-after", startAfter!));

        return await SendMemoryAsync(
            "GET", bucket, null, q, null, null, null,
            async (resp, ct) => S3XmlHelper.ParseListObjectsV2(await resp.ReadBodyAsBytesAsync(ct).ConfigureAwait(false)),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>获取对象标签（GetObjectTagging）。</summary>
    public async Task<Dictionary<string, string>> GetObjectTaggingAsync(string bucket, string key, CancellationToken cancellationToken = default)
    {
        ValidateBucketAndKey(bucket, key);
        return await SendMemoryAsync(
            "GET", bucket, key, [("tagging", string.Empty)], null, null, null,
            async (resp, ct) => S3XmlHelper.ParseTagging(await resp.ReadBodyAsBytesAsync(ct).ConfigureAwait(false)),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>设置对象标签（PutObjectTagging）。</summary>
    public async Task PutObjectTaggingAsync(string bucket, string key, IReadOnlyDictionary<string, string> tags, CancellationToken cancellationToken = default)
    {
        ValidateBucketAndKey(bucket, key);
        var xml = S3XmlHelper.BuildTaggingXml(tags);
        var md5 = Convert.ToBase64String(CompatHelper.Md5HashData(xml));

        await SendMemoryAsync(
            "PUT", bucket, key, [("tagging", string.Empty)],
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Content-MD5"] = md5 },
            xml, "application/xml",
            static (resp, _) => Task.FromResult(resp.StatusCode),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>删除对象标签（DeleteObjectTagging）。</summary>
    public async Task DeleteObjectTaggingAsync(string bucket, string key, CancellationToken cancellationToken = default)
    {
        ValidateBucketAndKey(bucket, key);
        await SendMemoryAsync(
            "DELETE", bucket, key, [("tagging", string.Empty)], null, null, null,
            static (resp, _) => Task.FromResult(resp.StatusCode),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>生成预签名上传/下载 URL。</summary>
    public Uri GetPresignedUrl(
        string httpMethod,
        string bucket,
        string key,
        TimeSpan expires,
        IReadOnlyDictionary<string, string>? extraQueryParams = null)
    {
        ValidateBucketAndKey(bucket, key);
        return AwsSigV4Signer.CreatePresignedUrl(httpMethod, bucket, key, expires, m_options, extraQueryParams);
    }

    #endregion

    #region Multipart Upload 协议接口

    /// <summary>发起分片上传（CreateMultipartUpload），返回 UploadId。</summary>
    public async Task<string> CreateMultipartUploadAsync(
        string bucket,
        string key,
        string contentType = "application/octet-stream",
        IReadOnlyDictionary<string, string>? userMetadata = null,
        IReadOnlyDictionary<string, string>? tags = null,
        CancellationToken cancellationToken = default)
    {
        ValidateBucketAndKey(bucket, key);
        if (m_options.AutoCreateBucket)
        {
            await EnsureBucketExistsAsync(bucket, cancellationToken).ConfigureAwait(false);
        }

        var headers = BuildMetadataAndTagHeaders(userMetadata, tags);
        return await SendMemoryAsync(
            "POST", bucket, key, [("uploads", string.Empty)], headers, ReadOnlyMemory<byte>.Empty, contentType,
            async (resp, ct) => S3XmlHelper.ParseInitiateMultipartUpload(await resp.ReadBodyAsBytesAsync(ct).ConfigureAwait(false)),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>上传单个分片（ReadOnlyMemory / 非托管内存零复制）。</summary>
    public async Task<S3CompletedPart> UploadPartAsync(
        string bucket,
        string key,
        string uploadId,
        int partNumber,
        ReadOnlyMemory<byte> data,
        Action<long>? onBytesWritten = null,
        CancellationToken cancellationToken = default)
    {
        ValidateBucketAndKey(bucket, key);
        return await SendMemoryAsync(
            "PUT", bucket, key,
            [("partNumber", partNumber.ToString(CultureInfo.InvariantCulture)), ("uploadId", uploadId)],
            null, data, "application/octet-stream",
            (resp, _) => Task.FromResult(new S3CompletedPart(partNumber, resp.GetHeader("ETag")?.Trim('"') ?? string.Empty)),
            onBytesWritten: onBytesWritten,
            useThrottle: true,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>流式上传单个分片（Stream）。</summary>
    public async Task<S3CompletedPart> UploadPartAsync(
        string bucket,
        string key,
        string uploadId,
        int partNumber,
        Stream stream,
        long partLength,
        Action<long>? onBytesWritten = null,
        CancellationToken cancellationToken = default)
    {
        ValidateBucketAndKey(bucket, key);
        var startPos = stream.CanSeek ? stream.Position : -1;
        var payloadHash = m_options.UseUnsignedPayloadForStreams
            ? AwsSigV4Signer.UnsignedPayload
            : await ComputeStreamSha256Async(stream, partLength, cancellationToken).ConfigureAwait(false);

        return await SendStreamAsync(
            "PUT", bucket, key,
            [("partNumber", partNumber.ToString(CultureInfo.InvariantCulture)), ("uploadId", uploadId)],
            null, stream, startPos, partLength, "application/octet-stream", payloadHash,
            (resp, _) => Task.FromResult(new S3CompletedPart(partNumber, resp.GetHeader("ETag")?.Trim('"') ?? string.Empty)),
            onBytesWritten: onBytesWritten,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>服务端分片复制（UploadPartCopy）。</summary>
    public async Task<S3CompletedPart> UploadPartCopyAsync(
        string sourceBucket,
        string sourceKey,
        string destBucket,
        string destKey,
        string uploadId,
        int partNumber,
        long? rangeStart = null,
        long? rangeEnd = null,
        CancellationToken cancellationToken = default)
    {
        ValidateBucketAndKey(sourceBucket, sourceKey);
        ValidateBucketAndKey(destBucket, destKey);

        var copySource = $"/{AwsSigV4Signer.AwsUriEncode(sourceBucket, true)}/{AwsSigV4Signer.AwsUriEncode(sourceKey.TrimStart('/'), false)}";
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["x-amz-copy-source"] = copySource };
        if (rangeStart.HasValue && rangeEnd.HasValue)
        {
            headers["x-amz-copy-source-range"] = $"bytes={rangeStart.Value}-{rangeEnd.Value}";
        }

        return await SendMemoryAsync(
            "PUT", destBucket, destKey,
            [("partNumber", partNumber.ToString(CultureInfo.InvariantCulture)), ("uploadId", uploadId)],
            headers, null, null,
            async (resp, ct) =>
            {
                var copyRes = S3XmlHelper.ParseCopyObjectResult(await resp.ReadBodyAsBytesAsync(ct).ConfigureAwait(false));
                return new S3CompletedPart(partNumber, copyRes.ETag ?? string.Empty);
            },
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>列出指定分片上传任务已上传的分片（ListParts）。</summary>
    public async Task<ListPartsResult> ListPartsAsync(
        string bucket,
        string key,
        string uploadId,
        int? maxParts = null,
        int? partNumberMarker = null,
        CancellationToken cancellationToken = default)
    {
        ValidateBucketAndKey(bucket, key);
        var q = new List<(string, string)> { ("uploadId", uploadId) };
        if (maxParts.HasValue) q.Add(("max-parts", maxParts.Value.ToString(CultureInfo.InvariantCulture)));
        if (partNumberMarker.HasValue) q.Add(("part-number-marker", partNumberMarker.Value.ToString(CultureInfo.InvariantCulture)));

        return await SendMemoryAsync(
            "GET", bucket, key, q, null, null, null,
            async (resp, ct) => S3XmlHelper.ParseListParts(await resp.ReadBodyAsBytesAsync(ct).ConfigureAwait(false)),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>列出存储桶内正在进行的分片上传（ListMultipartUploads）。</summary>
    public async Task<ListMultipartUploadsResult> ListMultipartUploadsAsync(
        string bucket,
        string? prefix = null,
        int? maxUploads = null,
        CancellationToken cancellationToken = default)
    {
        ValidateBucketName(bucket);
        var q = new List<(string, string)> { ("uploads", string.Empty) };
        if (!string.IsNullOrEmpty(prefix)) q.Add(("prefix", prefix!));
        if (maxUploads.HasValue) q.Add(("max-uploads", maxUploads.Value.ToString(CultureInfo.InvariantCulture)));

        return await SendMemoryAsync(
            "GET", bucket, null, q, null, null, null,
            async (resp, ct) => S3XmlHelper.ParseListMultipartUploads(await resp.ReadBodyAsBytesAsync(ct).ConfigureAwait(false)),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>完成分片上传（CompleteMultipartUpload）。</summary>
    public async Task<CompleteMultipartUploadResult> CompleteMultipartUploadAsync(
        string bucket,
        string key,
        string uploadId,
        IEnumerable<S3CompletedPart> parts,
        CancellationToken cancellationToken = default)
    {
        ValidateBucketAndKey(bucket, key);
        var xml = S3XmlHelper.BuildCompleteMultipartUploadXml(parts);

        return await SendMemoryAsync(
            "POST", bucket, key, [("uploadId", uploadId)], null, xml, "application/xml",
            async (resp, ct) => S3XmlHelper.ParseCompleteMultipartUpload(await resp.ReadBodyAsBytesAsync(ct).ConfigureAwait(false)),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>中止并清理分片上传（AbortMultipartUpload）。</summary>
    public async Task AbortMultipartUploadAsync(string bucket, string key, string uploadId, CancellationToken cancellationToken = default)
    {
        ValidateBucketAndKey(bucket, key);
        await SendMemoryAsync(
            "DELETE", bucket, key, [("uploadId", uploadId)], null, null, null,
            static (resp, _) => Task.FromResult(resp.StatusCode),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    #endregion

    #region 底层传输调度与 SigV4 签名

    private Task<T> SendMemoryAsync<T>(
        string method,
        string? bucket,
        string? key,
        IReadOnlyList<(string Key, string Value)>? queryParams,
        IReadOnlyDictionary<string, string>? extraHeaders,
        ReadOnlyMemory<byte>? body,
        string? contentType,
        Func<IS3TransportResponse, CancellationToken, Task<T>> handleResponse,
        Action<long>? onBytesWritten = null,
        bool useThrottle = false,
        CancellationToken cancellationToken = default)
    {
        var payloadHash = body.HasValue && !body.Value.IsEmpty
            ? AwsSigV4Signer.ComputeSha256Hex(body.Value.Span)
            : AwsSigV4Signer.EmptyPayloadSha256;

        return ExecuteCoreAsync(
            method, bucket, key, queryParams, extraHeaders, payloadHash,
            () => (body, null, body?.Length ?? 0, contentType),
            handleResponse, onBytesWritten, useThrottle, allowRetry: true, cancellationToken);
    }

    private Task<T> SendStreamAsync<T>(
        string method,
        string? bucket,
        string? key,
        IReadOnlyList<(string Key, string Value)>? queryParams,
        IReadOnlyDictionary<string, string>? extraHeaders,
        Stream stream,
        long startPos,
        long contentLength,
        string contentType,
        string payloadHash,
        Func<IS3TransportResponse, CancellationToken, Task<T>> handleResponse,
        Action<long>? onBytesWritten = null,
        CancellationToken cancellationToken = default)
    {
        return ExecuteCoreAsync(
            method, bucket, key, queryParams, extraHeaders, payloadHash,
            () =>
            {
                if (stream.CanSeek && startPos >= 0) stream.Seek(startPos, SeekOrigin.Begin);
                return (null, stream, contentLength, contentType);
            },
            handleResponse, onBytesWritten, useThrottle: true, allowRetry: stream.CanSeek, cancellationToken);
    }

    private async Task<T> ExecuteCoreAsync<T>(
        string method,
        string? bucket,
        string? key,
        IReadOnlyList<(string Key, string Value)>? queryParams,
        IReadOnlyDictionary<string, string>? extraHeaders,
        string payloadHash,
        Func<(ReadOnlyMemory<byte>? Memory, Stream? Stream, long Length, string? ContentType)> bodyFactory,
        Func<IS3TransportResponse, CancellationToken, Task<T>> handleResponse,
        Action<long>? onBytesWritten,
        bool useThrottle,
        bool allowRetry,
        CancellationToken cancellationToken)
    {
        CompatHelper.ThrowIfDisposed(m_disposed, this);

        var (host, canonicalUri) = AwsSigV4Signer.ResolveEndpointHostAndUri(m_options, bucket, key);
        var canonicalQuery = AwsSigV4Signer.BuildCanonicalQueryString(queryParams);
        Func<int, CancellationToken, ValueTask>? throttle = useThrottle && m_rateLimiter is not null
            ? m_rateLimiter.ThrottleAsync
            : null;

        var attempt = 0;
        var maxRetries = allowRetry ? m_options.MaxRetries : 0;

        while (true)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (m_options.RequestTimeout > TimeSpan.Zero)
            {
                timeoutCts.CancelAfter(m_options.RequestTimeout);
            }

            try
            {
                var (memBody, streamBody, contentLength, contentType) = bodyFactory();
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (extraHeaders is not null)
                {
                    foreach (var kv in extraHeaders) headers[kv.Key] = kv.Value;
                }
                if (!string.IsNullOrEmpty(contentType))
                {
                    headers["Content-Type"] = contentType!;
                }

                AwsSigV4Signer.SignHeaders(headers, method, canonicalUri, queryParams, host, payloadHash, m_options);

                var transportReq = new S3TransportRequest
                {
                    Method = method,
                    Scheme = m_options.Endpoint.Scheme,
                    Host = host,
                    CanonicalUri = canonicalUri,
                    QueryParams = queryParams,
                    CanonicalQueryString = canonicalQuery,
                    Headers = headers,
                    ContentType = contentType,
                    ContentLength = contentLength,
                    MemoryBody = memBody,
                    StreamBody = streamBody,
                    OnBytesWritten = onBytesWritten,
                    ThrottleAsync = throttle
                };

                using var response = await m_transport.SendAsync(transportReq, timeoutCts.Token).ConfigureAwait(false);
                if (response.StatusCode is >= 200 and < 300)
                {
                    return await handleResponse(response, timeoutCts.Token).ConfigureAwait(false);
                }

                throw await BuildS3ExceptionAsync(response, method, bucket, key, timeoutCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < maxRetries && IsRetryable(ex) && !cancellationToken.IsCancellationRequested)
            {
                attempt++;
                var delay = TimeSpan.FromMilliseconds(m_options.RetryBaseDelay.TotalMilliseconds * Math.Pow(2, attempt - 1));
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task<S3Exception> BuildS3ExceptionAsync(IS3TransportResponse response, string method, string? bucket, string? key, CancellationToken ct)
    {
        var status = response.StatusCode;
        ReadOnlyMemory<byte> body = ReadOnlyMemory<byte>.Empty;
        if (!string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase))
        {
            try { body = await response.ReadBodyAsBytesAsync(ct).ConfigureAwait(false); } catch { }
        }

        var err = S3XmlHelper.ParseError(body);
        var code = err?.Code;
        var msg = err?.Message ?? $"S3 request failed with HTTP {status} {response.ReasonPhrase}.";
        var reqId = err?.RequestId ?? response.GetHeader("x-amz-request-id");
        var hostId = err?.HostId ?? response.GetHeader("x-amz-id-2");

        if (status == 404)
        {
            if (bucket is not null && (string.Equals(code, "NoSuchBucket", StringComparison.OrdinalIgnoreCase) || (code is null && key is null)))
                return new S3BucketNotFoundException(bucket, msg, reqId);
            if (bucket is not null && key is not null && (string.Equals(code, "NoSuchKey", StringComparison.OrdinalIgnoreCase) || code is null))
                return new S3ObjectNotFoundException(bucket, key, msg, reqId);
        }

        if (status == 403)
        {
            return new S3AccessDeniedException(msg, code ?? "AccessDenied", reqId);
        }

        return new S3Exception(msg, status, code, reqId, hostId, err?.Resource);
    }

    private static S3ObjectMetadata ParseObjectMetadata(IS3TransportResponse response)
    {
        var meta = new S3ObjectMetadata
        {
            VersionId = response.GetHeader("x-amz-version-id"),
            ContentRange = response.GetHeader("Content-Range"),
            ContentLength = response.ContentLength,
            ContentType = response.ContentType,
            ETag = response.GetHeader("ETag")?.Trim('"'),
            LastModified = response.LastModified
        };

        if (!meta.LastModified.HasValue)
        {
            var lmRaw = response.GetHeader("Last-Modified");
            if (!string.IsNullOrEmpty(lmRaw) && DateTimeOffset.TryParse(lmRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var lm))
                meta.LastModified = lm;
        }

        foreach (var kv in response.GetAllHeaders())
        {
            if (kv.Key.StartsWith("x-amz-meta-", StringComparison.OrdinalIgnoreCase))
            {
                meta.UserMetadata[kv.Key.Substring(11)] = kv.Value;
            }
        }

        return meta;
    }

    private static Dictionary<string, string>? BuildMetadataAndTagHeaders(
        IReadOnlyDictionary<string, string>? userMetadata,
        IReadOnlyDictionary<string, string>? tags)
    {
        if ((userMetadata is null || userMetadata.Count == 0) && (tags is null || tags.Count == 0)) return null;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (userMetadata is not null)
        {
            foreach (var kv in userMetadata) headers["x-amz-meta-" + kv.Key.ToLowerInvariant()] = kv.Value;
        }
        if (tags is { Count: > 0 })
        {
            headers["x-amz-tagging"] = string.Join("&", tags.Select(static kv =>
                $"{AwsSigV4Signer.AwsUriEncode(kv.Key, true)}={AwsSigV4Signer.AwsUriEncode(kv.Value, true)}"));
        }
        return headers;
    }

    private static async Task<string> ComputeStreamSha256Async(Stream stream, long length, CancellationToken ct)
    {
        if (!stream.CanSeek) return AwsSigV4Signer.UnsignedPayload;

        var pos = stream.Position;
        var buf = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
#if NETFRAMEWORK
            using var sha = SHA256.Create();
            long rem = length;
            while (rem > 0)
            {
                var r = await CompatHelper.ReadStreamAsync(stream, buf, 0, (int)Math.Min(buf.Length, rem), ct).ConfigureAwait(false);
                if (r <= 0) break;
                sha.TransformBlock(buf, 0, r, null, 0);
                rem -= r;
            }
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            stream.Seek(pos, SeekOrigin.Begin);
            return CompatHelper.ToLowerHex(sha.Hash!);
#else
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long rem = length;
            while (rem > 0)
            {
                var r = await CompatHelper.ReadStreamAsync(stream, buf, 0, (int)Math.Min(buf.Length, rem), ct).ConfigureAwait(false);
                if (r <= 0) break;
                hasher.AppendData(buf, 0, r);
                rem -= r;
            }
            stream.Seek(pos, SeekOrigin.Begin);
            return CompatHelper.ToLowerHex(hasher.GetHashAndReset());
#endif
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }

    private static bool IsRetryable(Exception ex)
    {
        return ex is HttpRequestException
            or IOException
            or TimeoutException
            or System.Net.Sockets.SocketException
            or S3Exception { StatusCode: >= 500 or 408 or 429 };
    }

    private static void ValidateBucketName(string bucket)
    {
        if (string.IsNullOrWhiteSpace(bucket))
            throw new ArgumentException("Bucket name cannot be empty.", nameof(bucket));
    }

    private static void ValidateBucketAndKey(string bucket, string key)
    {
        ValidateBucketName(bucket);
        if (string.IsNullOrWhiteSpace(key))
            throw new ArgumentException("Object key cannot be empty.", nameof(key));
    }

    /// <summary>释放底层 HTTP 传输层资源。</summary>
    public void Dispose()
    {
        if (!m_disposed)
        {
            m_disposed = true;
            m_transport.Dispose();
        }
    }

    #endregion
}
