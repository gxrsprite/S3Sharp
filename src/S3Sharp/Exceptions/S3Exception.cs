namespace S3Sharp.Exceptions;

/// <summary>S3 操作基础异常。</summary>
public class S3Exception : Exception
{
    /// <summary>HTTP 状态码。</summary>
    public int StatusCode { get; }

    /// <summary>S3 错误码。</summary>
    public string? ErrorCode { get; }

    /// <summary>服务端请求 ID。</summary>
    public string? RequestId { get; }

    /// <summary>服务端主机 ID。</summary>
    public string? HostId { get; }

    /// <summary>涉及的资源路径。</summary>
    public string? Resource { get; }

    /// <summary>初始化 <see cref="S3Exception"/> 实例。</summary>
    public S3Exception(
        string message,
        int statusCode,
        string? errorCode = null,
        string? requestId = null,
        string? hostId = null,
        string? resource = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
        RequestId = requestId;
        HostId = hostId;
        Resource = resource;
    }
}

/// <summary>存储桶不存在异常。</summary>
public sealed class S3BucketNotFoundException : S3Exception
{
    /// <summary>初始化 <see cref="S3BucketNotFoundException"/>。</summary>
    public S3BucketNotFoundException(string bucket, string? message = null, string? requestId = null)
        : base(message ?? $"Bucket '{bucket}' does not exist.", 404, "NoSuchBucket", requestId, resource: bucket)
    {
    }
}

/// <summary>对象不存在异常。</summary>
public sealed class S3ObjectNotFoundException : S3Exception
{
    /// <summary>初始化 <see cref="S3ObjectNotFoundException"/>。</summary>
    public S3ObjectNotFoundException(string bucket, string key, string? message = null, string? requestId = null)
        : base(message ?? $"Object '{bucket}/{key}' does not exist.", 404, "NoSuchKey", requestId, resource: $"/{bucket}/{key}")
    {
    }
}

/// <summary>访问被拒绝异常（403）。</summary>
public sealed class S3AccessDeniedException : S3Exception
{
    /// <summary>初始化 <see cref="S3AccessDeniedException"/>。</summary>
    public S3AccessDeniedException(string message, string? errorCode = "AccessDenied", string? requestId = null)
        : base(message, 403, errorCode, requestId)
    {
    }
}

/// <summary>断点续传期间检测到源文件或远端对象发生变更时抛出的异常。</summary>
public sealed class S3SourceModifiedException : S3Exception
{
    /// <summary>初始化 <see cref="S3SourceModifiedException"/>。</summary>
    public S3SourceModifiedException(string message)
        : base(message, 412, "PreconditionFailed")
    {
    }
}
