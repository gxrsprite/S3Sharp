using System.Net;
using System.Net.Http;
using S3Sharp.Transport;

namespace S3Sharp.Options;

/// <summary>
/// S3Sharp 客户端配置选项。
/// </summary>
public sealed class S3ClientOptions
{
    /// <summary>Copy settings while retaining references to injected clients and factories.</summary>
    public S3ClientOptions Clone() => (S3ClientOptions)MemberwiseClone();

    /// <summary>S3 服务端端点（如 "http://127.0.0.1:9000" 或 "https://s3.amazonaws.com"）。</summary>
    public required Uri Endpoint { get; set; }

    /// <summary>AWS Region（默认 "us-east-1"）。</summary>
    public string Region { get; set; } = "us-east-1";

    /// <summary>Access Key ID。</summary>
    public required string AccessKey { get; set; }

    /// <summary>Secret Access Key。</summary>
    public required string SecretKey { get; set; }

    /// <summary>可选临时安全令牌（STS Session Token）。</summary>
    public string? SessionToken { get; set; }

    /// <summary>是否使用 Path-Style 寻址（默认 true，兼容 MinIO；设为 false 时使用 Virtual-Hosted Style）。</summary>
    public bool UsePathStyle { get; set; } = true;

    /// <summary>单次请求超时时间（默认 100 秒）。</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(100);

    /// <summary>可重试错误的最大重试次数（默认 3）。</summary>
    public int MaxRetries { get; set; } = 3;

    /// <summary>指数退避基础延迟（默认 250ms）。</summary>
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>单服务器最大并发连接数（默认 64）。</summary>
    public int MaxConnectionsPerServer { get; set; } = 64;

    /// <summary>连接池连接最大生存时间（默认 10 分钟，仅 .NET 6+ SocketsHttpHandler 生效）。</summary>
    public TimeSpan PooledConnectionLifetime { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>是否启用系统代理（默认 false，直连避免本地 MinIO 误走代理）。</summary>
    public bool UseProxy { get; set; }

    /// <summary>自定义代理（设置后自动启用代理）。</summary>
    public IWebProxy? Proxy { get; set; }

    /// <summary>是否跳过 HTTPS 证书校验（仅建议用于本地自签测试环境，默认 false）。</summary>
    public bool AllowInsecureTls { get; set; }

    /// <summary>可选外部注入的官方 <see cref="HttpClient"/>（如来自 IHttpClientFactory）；提供时客户端不会释放它。</summary>
    public HttpClient? HttpClient { get; set; }

    /// <summary>
    /// 可选自定义 HTTP 传输层工厂（未设置时默认使用官方 <see cref="System.Net.Http.HttpClient"/>；
    /// 安装 S3Sharp.TouchSocket 后可调用 <c>options.UseTouchSocket()</c> 切换）。
    /// </summary>
    public Func<S3ClientOptions, IS3HttpTransport>? TransportFactory { get; set; }

    /// <summary>自动切换为分片上传的文件大小阈值（默认 16MB）。</summary>
    public long MultipartThresholdBytes { get; set; } = 16 * 1024 * 1024;

    /// <summary>默认分片大小（默认 8MB）。</summary>
    public long DefaultPartSizeBytes { get; set; } = 8 * 1024 * 1024;

    /// <summary>并行上传/下载的默认并发度（默认 4）。</summary>
    public int MaxConcurrency { get; set; } = 4;

    /// <summary>传输限速（字节/秒）；<see langword="null"/> 表示不限速。</summary>
    public long? MaxBytesPerSecond { get; set; }

    /// <summary>断点续传检查点持久化目录；<see langword="null"/> 表示不持久化。</summary>
    public string? CheckpointDirectory { get; set; }

    /// <summary>上传或复制对象时，若目标存储桶不存在是否自动创建（默认 false）。</summary>
    public bool AutoCreateBucket { get; set; }

    /// <summary>是否在流式上传请求中发送 UNSIGNED-PAYLOAD（默认 true）。</summary>
    public bool UseUnsignedPayloadForStreams { get; set; } = true;
}
