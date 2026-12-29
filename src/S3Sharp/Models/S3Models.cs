using System.Text.Json.Serialization;

namespace S3Sharp.Models;

/// <summary>S3 错误响应体。</summary>
public sealed class S3ErrorResponse
{
    /// <summary>S3 错误码。</summary>
    public string? Code { get; set; }
    /// <summary>错误描述。</summary>
    public string? Message { get; set; }
    /// <summary>资源路径。</summary>
    public string? Resource { get; set; }
    /// <summary>请求 ID。</summary>
    public string? RequestId { get; set; }
    /// <summary>主机 ID。</summary>
    public string? HostId { get; set; }
}

/// <summary>存储桶信息。</summary>
public sealed class S3BucketInfo
{
    /// <summary>存储桶名称。</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>创建时间（UTC）。</summary>
    public DateTimeOffset? CreationDate { get; set; }
}

/// <summary>对象摘要（ListObjectsV2 条目）。</summary>
public sealed class S3ObjectSummary
{
    /// <summary>对象键。</summary>
    public string Key { get; set; } = string.Empty;
    /// <summary>最后修改时间（UTC）。</summary>
    public DateTimeOffset? LastModified { get; set; }
    /// <summary>ETag。</summary>
    public string? ETag { get; set; }
    /// <summary>字节大小。</summary>
    public long Size { get; set; }
    /// <summary>存储类型。</summary>
    public string? StorageClass { get; set; }
}

/// <summary>ListObjectsV2 响应结果。</summary>
public sealed class ListObjectsV2Result
{
    /// <summary>存储桶名。</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>查询前缀。</summary>
    public string? Prefix { get; set; }
    /// <summary>返回条目数。</summary>
    public int KeyCount { get; set; }
    /// <summary>是否被截断。</summary>
    public bool IsTruncated { get; set; }
    /// <summary>下一页续传令牌。</summary>
    public string? NextContinuationToken { get; set; }
    /// <summary>对象列表。</summary>
    public List<S3ObjectSummary> Contents { get; set; } = new();
    /// <summary>公共前缀列表。</summary>
    public List<string> CommonPrefixes { get; set; } = new();
}

/// <summary>对象元数据（HeadObject / GetObject 响应头）。</summary>
public sealed class S3ObjectMetadata
{
    /// <summary>Object version returned by S3.</summary>
    public string? VersionId { get; set; }

    /// <summary>Raw Content-Range for partial responses.</summary>
    public string? ContentRange { get; set; }

    /// <summary>字节长度。</summary>
    public long ContentLength { get; set; }
    /// <summary>内容类型。</summary>
    public string? ContentType { get; set; }
    /// <summary>ETag。</summary>
    public string? ETag { get; set; }
    /// <summary>最后修改时间。</summary>
    public DateTimeOffset? LastModified { get; set; }
    /// <summary>用户自定义元数据（不含 x-amz-meta- 前缀）。</summary>
    public Dictionary<string, string> UserMetadata { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>PutObject 响应结果。</summary>
public sealed class PutObjectResult
{
    /// <summary>对象 ETag。</summary>
    public string? ETag { get; set; }
    /// <summary>版本 ID。</summary>
    public string? VersionId { get; set; }
}

/// <summary>CopyObject 响应结果。</summary>
public sealed class CopyObjectResult
{
    /// <summary>目标对象 ETag。</summary>
    public string? ETag { get; set; }
    /// <summary>最后修改时间。</summary>
    public DateTimeOffset? LastModified { get; set; }
}

/// <summary>DeleteObjects 批量删除响应结果。</summary>
public sealed class DeleteObjectsResult
{
    /// <summary>成功删除的键列表。</summary>
    public List<string> DeletedKeys { get; set; } = new();
    /// <summary>删除失败的错误条目。</summary>
    public List<(string Key, string Code, string Message)> Errors { get; set; } = new();
}

/// <summary>已上传分片条目。</summary>
public readonly record struct S3CompletedPart(int PartNumber, string ETag);

/// <summary>分片详情。</summary>
public sealed class S3PartInfo
{
    /// <summary>分片号。</summary>
    public int PartNumber { get; set; }
    /// <summary>ETag。</summary>
    public string ETag { get; set; } = string.Empty;
    /// <summary>字节大小。</summary>
    public long Size { get; set; }
    /// <summary>最后修改时间。</summary>
    public DateTimeOffset? LastModified { get; set; }
}

/// <summary>ListParts 响应结果。</summary>
public sealed class ListPartsResult
{
    /// <summary>存储桶名。</summary>
    public string Bucket { get; set; } = string.Empty;
    /// <summary>对象键。</summary>
    public string Key { get; set; } = string.Empty;
    /// <summary>分片上传 ID。</summary>
    public string UploadId { get; set; } = string.Empty;
    /// <summary>是否截断。</summary>
    public bool IsTruncated { get; set; }
    /// <summary>下一页起始分片号标记。</summary>
    public int? NextPartNumberMarker { get; set; }
    /// <summary>分片列表。</summary>
    public List<S3PartInfo> Parts { get; set; } = new();
}

/// <summary>进行中的分片上传条目。</summary>
public sealed class S3MultipartUploadInfo
{
    /// <summary>对象键。</summary>
    public string Key { get; set; } = string.Empty;
    /// <summary>上传 ID。</summary>
    public string UploadId { get; set; } = string.Empty;
    /// <summary>发起时间。</summary>
    public DateTimeOffset? Initiated { get; set; }
}

/// <summary>ListMultipartUploads 响应结果。</summary>
public sealed class ListMultipartUploadsResult
{
    /// <summary>存储桶名。</summary>
    public string Bucket { get; set; } = string.Empty;
    /// <summary>是否截断。</summary>
    public bool IsTruncated { get; set; }
    /// <summary>进行中的上传列表。</summary>
    public List<S3MultipartUploadInfo> Uploads { get; set; } = new();
}

/// <summary>CompleteMultipartUpload 响应结果。</summary>
public sealed class CompleteMultipartUploadResult
{
    /// <summary>对象位置 URL。</summary>
    public string? Location { get; set; }
    /// <summary>存储桶。</summary>
    public string? Bucket { get; set; }
    /// <summary>对象键。</summary>
    public string? Key { get; set; }
    /// <summary>最终 ETag。</summary>
    public string? ETag { get; set; }
}

/// <summary>传输进度报告。</summary>
public readonly record struct S3TransferProgress(long BytesTransferred, long? TotalBytes)
{
    /// <summary>进度百分比（0–100）。</summary>
    public double? Percentage => TotalBytes is > 0 ? Math.Min(100.0, (double)BytesTransferred * 100.0 / TotalBytes.Value) : null;
}

/// <summary>分片上传断点续传检查点。</summary>
public sealed class S3UploadCheckpoint
{
    /// <summary>存储桶名。</summary>
    public string Bucket { get; set; } = string.Empty;
    /// <summary>对象键。</summary>
    public string Key { get; set; } = string.Empty;
    /// <summary>服务端 Multipart UploadId。</summary>
    public string UploadId { get; set; } = string.Empty;
    /// <summary>源文件绝对路径。</summary>
    public string FilePath { get; set; } = string.Empty;
    /// <summary>源文件大小。</summary>
    public long FileSize { get; set; }
    /// <summary>源文件最后修改时间（UTC ticks）。</summary>
    public long FileLastWriteUtcTicks { get; set; }
    /// <summary>分片大小。</summary>
    public long PartSize { get; set; }
    /// <summary>已完成的分片映射（PartNumber -> ETag）。</summary>
    public Dictionary<int, string> CompletedParts { get; set; } = new();
}

/// <summary>Range 多线程下载断点续传检查点。</summary>
public sealed class S3DownloadCheckpoint
{
    /// <summary>存储桶名。</summary>
    public string Bucket { get; set; } = string.Empty;
    /// <summary>对象键。</summary>
    public string Key { get; set; } = string.Empty;
    /// <summary>远端对象 ETag。</summary>
    public string? ETag { get; set; }
    /// <summary>远端对象总大小。</summary>
    public long TotalSize { get; set; }
    /// <summary>目标本地文件路径。</summary>
    public string DestinationPath { get; set; } = string.Empty;
    /// <summary>分块大小。</summary>
    public long ChunkSize { get; set; }
    /// <summary>已完成的分块序号集合。</summary>
    public List<int> CompletedChunks { get; set; } = new();
}

/// <summary>NativeAOT 源生成 JSON 上下文。</summary>
[JsonSourceGenerationOptions(WriteIndented = false, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(S3UploadCheckpoint))]
[JsonSerializable(typeof(S3DownloadCheckpoint))]
internal partial class S3JsonContext : JsonSerializerContext
{
}
