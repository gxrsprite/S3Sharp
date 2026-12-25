namespace S3Sharp.Transport;

/// <summary>
/// 传输层无关的 S3 HTTP 请求描述。
/// </summary>
public sealed class S3TransportRequest
{
    /// <summary>HTTP 方法（GET/PUT/POST/DELETE/HEAD）。</summary>
    public required string Method { get; init; }

    /// <summary>协议（http 或 https）。</summary>
    public required string Scheme { get; init; }

    /// <summary>Host 头（含非默认端口）。</summary>
    public required string Host { get; init; }

    /// <summary>已规范化编码的路径（以 / 开头）。</summary>
    public required string CanonicalUri { get; init; }

    /// <summary>原始查询参数列表（未编码键值）。</summary>
    public IReadOnlyList<(string Key, string Value)>? QueryParams { get; init; }

    /// <summary>已签名规范查询字符串。</summary>
    public string CanonicalQueryString { get; init; } = string.Empty;

    /// <summary>已包含 SigV4 Authorization 的全部请求头。</summary>
    public required Dictionary<string, string> Headers { get; init; }

    /// <summary>请求体内容类型（如有）。</summary>
    public string? ContentType { get; init; }

    /// <summary>请求体字节长度。</summary>
    public long ContentLength { get; init; }

    /// <summary>只读内存请求体（与 <see cref="StreamBody"/> 二选一）。</summary>
    public ReadOnlyMemory<byte>? MemoryBody { get; init; }

    /// <summary>流式请求体（与 <see cref="MemoryBody"/> 二选一）。</summary>
    public Stream? StreamBody { get; init; }

    /// <summary>已发送字节回调。</summary>
    public Action<long>? OnBytesWritten { get; init; }

    /// <summary>可选异步限速器回调。</summary>
    public Func<int, CancellationToken, ValueTask>? ThrottleAsync { get; init; }
}

/// <summary>
/// 传输层无关的 S3 HTTP 响应抽象。
/// </summary>
public interface IS3TransportResponse : IDisposable
{
    /// <summary>HTTP 状态码。</summary>
    int StatusCode { get; }

    /// <summary>HTTP 状态说明。</summary>
    string? ReasonPhrase { get; }

    /// <summary>响应体长度（未知时为 0）。</summary>
    long ContentLength { get; }

    /// <summary>响应 Content-Type。</summary>
    string? ContentType { get; }

    /// <summary>响应 Last-Modified（如有）。</summary>
    DateTimeOffset? LastModified { get; }

    /// <summary>读取指定响应头值。</summary>
    string? GetHeader(string name);

    /// <summary>遍历全部响应头。</summary>
    IEnumerable<KeyValuePair<string, string>> GetAllHeaders();

    /// <summary>将响应体完整读取为字节数组。</summary>
    Task<byte[]> ReadBodyAsBytesAsync(CancellationToken cancellationToken);

    /// <summary>将响应体流式拷贝到目标流（支持限速与进度回调）。</summary>
    Task CopyBodyToAsync(
        Stream destination,
        Func<int, CancellationToken, ValueTask>? throttleAsync,
        Action<long>? onBytesRead,
        CancellationToken cancellationToken);
}

/// <summary>
/// 可插拔 HTTP 传输层抽象（默认实现为官方 HttpClient；可通过 S3Sharp.TouchSocket 切换为 TouchSocket.Http）。
/// </summary>
public interface IS3HttpTransport : IDisposable
{
    /// <summary>发送已签名的 S3 HTTP 请求并返回流式响应。</summary>
    Task<IS3TransportResponse> SendAsync(S3TransportRequest request, CancellationToken cancellationToken);
}
