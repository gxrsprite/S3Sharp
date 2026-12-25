using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using S3Sharp.Internal;
using S3Sharp.Options;

namespace S3Sharp.Transport;

/// <summary>轻量异步令牌桶限速器。</summary>
internal sealed class S3RateLimiter
{
    private readonly long m_bytesPerSecond;
    private readonly SemaphoreSlim m_gate = new(1, 1);
    private double m_tokens;
    private long m_lastTimestamp;

    public S3RateLimiter(long bytesPerSecond)
    {
        m_bytesPerSecond = Math.Max(1024, bytesPerSecond);
        m_tokens = m_bytesPerSecond;
        m_lastTimestamp = Stopwatch.GetTimestamp();
    }

    public async ValueTask ThrottleAsync(int byteCount, CancellationToken cancellationToken)
    {
        if (byteCount <= 0) return;

        await m_gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            while (true)
            {
                var now = Stopwatch.GetTimestamp();
                var elapsedSec = (double)(now - m_lastTimestamp) / Stopwatch.Frequency;
                if (elapsedSec > 0)
                {
                    m_tokens = Math.Min(m_bytesPerSecond, m_tokens + elapsedSec * m_bytesPerSecond);
                    m_lastTimestamp = now;
                }

                if (m_tokens >= byteCount)
                {
                    m_tokens -= byteCount;
                    return;
                }

                var deficit = byteCount - m_tokens;
                var waitMs = (int)Math.Ceiling(deficit * 1000.0 / m_bytesPerSecond);
                await Task.Delay(Math.Max(1, waitMs), cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            m_gate.Release();
        }
    }
}

/// <summary>
/// 基于官方 <see cref="HttpClient"/>（.NET 6+ 使用 SocketsHttpHandler）的默认 S3 HTTP 传输层实现（零第三方依赖）。
/// </summary>
public sealed class HttpClientS3Transport : IS3HttpTransport
{
    private readonly HttpClient m_httpClient;
    private readonly bool m_ownsClient;
    private bool m_disposed;

    /// <summary>使用指定选项初始化 <see cref="HttpClientS3Transport"/>。</summary>
    public HttpClientS3Transport(S3ClientOptions options)
    {
        CompatHelper.ThrowIfNull(options, nameof(options));
        if (options.HttpClient is not null)
        {
            m_httpClient = options.HttpClient;
            m_ownsClient = false;
        }
        else
        {
            m_httpClient = CreateDefaultHttpClient(options);
            m_ownsClient = true;
        }
    }

    private static HttpClient CreateDefaultHttpClient(S3ClientOptions options)
    {
#if NET6_0_OR_GREATER
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = Math.Max(1, options.MaxConnectionsPerServer),
            PooledConnectionLifetime = options.PooledConnectionLifetime,
            UseProxy = options.UseProxy || options.Proxy is not null,
            Proxy = options.Proxy
        };

        if (options.AllowInsecureTls)
        {
            handler.SslOptions = new System.Net.Security.SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = static (_, _, _, _) => true
            };
        }
#else
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            UseProxy = options.UseProxy || options.Proxy is not null,
            Proxy = options.Proxy
        };
#if !NETFRAMEWORK
        if (options.AllowInsecureTls)
        {
            handler.ServerCertificateCustomValidationCallback = static (_, _, _, _) => true;
        }
#endif
#endif
        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    /// <inheritdoc/>
    public async Task<IS3TransportResponse> SendAsync(S3TransportRequest request, CancellationToken cancellationToken)
    {
        CompatHelper.ThrowIfDisposed(m_disposed, this);

        var uriStr = string.IsNullOrEmpty(request.CanonicalQueryString)
            ? $"{request.Scheme}://{request.Host}{request.CanonicalUri}"
            : $"{request.Scheme}://{request.Host}{request.CanonicalUri}?{request.CanonicalQueryString}";

        using var msg = new HttpRequestMessage(new HttpMethod(request.Method), new Uri(uriStr, UriKind.Absolute));

        if (request.MemoryBody.HasValue)
        {
            msg.Content = new MemoryBodyHttpContent(
                request.MemoryBody.Value,
                request.ContentType ?? "application/octet-stream",
                request.ThrottleAsync,
                request.OnBytesWritten);
        }
        else if (request.StreamBody is not null)
        {
            msg.Content = new StreamSliceHttpContent(
                request.StreamBody,
                request.ContentLength,
                request.ContentType ?? "application/octet-stream",
                request.ThrottleAsync,
                request.OnBytesWritten);
        }
        else if (string.Equals(request.Method, "PUT", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(request.Method, "POST", StringComparison.OrdinalIgnoreCase))
        {
            msg.Content = new ByteArrayContent(Array.Empty<byte>());
            if (!string.IsNullOrEmpty(request.ContentType))
            {
                msg.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(request.ContentType);
            }
        }

        foreach (var kv in request.Headers)
        {
            if (string.Equals(kv.Key, "Host", StringComparison.OrdinalIgnoreCase))
            {
                msg.Headers.Host = kv.Value;
            }
            else if (string.Equals(kv.Key, "Content-Type", StringComparison.OrdinalIgnoreCase))
            {
                if (msg.Content is not null)
                {
                    msg.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(kv.Value);
                }
            }
            else if (string.Equals(kv.Key, "Content-MD5", StringComparison.OrdinalIgnoreCase))
            {
                if (msg.Content is not null)
                {
                    msg.Content.Headers.TryAddWithoutValidation("Content-MD5", kv.Value);
                }
            }
            else
            {
                msg.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
            }
        }

        var response = await m_httpClient.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        return new HttpClientResponseWrapper(response);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (!m_disposed)
        {
            m_disposed = true;
            if (m_ownsClient)
            {
                m_httpClient.Dispose();
            }
        }
    }

    private sealed class HttpClientResponseWrapper : IS3TransportResponse
    {
        private readonly HttpResponseMessage m_response;

        public HttpClientResponseWrapper(HttpResponseMessage response) => m_response = response;

        public int StatusCode => (int)m_response.StatusCode;
        public string? ReasonPhrase => m_response.ReasonPhrase;
        public long ContentLength => m_response.Content.Headers.ContentLength ?? 0;
        public string? ContentType => m_response.Content.Headers.ContentType?.ToString();
        public DateTimeOffset? LastModified => m_response.Content.Headers.LastModified;

        public string? GetHeader(string name)
        {
            if (m_response.Headers.TryGetValues(name, out var vals)) return string.Join(",", vals);
            if (m_response.Content.Headers.TryGetValues(name, out var cvals)) return string.Join(",", cvals);
            return null;
        }

        public IEnumerable<KeyValuePair<string, string>> GetAllHeaders()
        {
            foreach (var kv in m_response.Headers)
                yield return new KeyValuePair<string, string>(kv.Key, string.Join(",", kv.Value));
            foreach (var kv in m_response.Content.Headers)
                yield return new KeyValuePair<string, string>(kv.Key, string.Join(",", kv.Value));
        }

        public Task<byte[]> ReadBodyAsBytesAsync(CancellationToken cancellationToken)
            => CompatHelper.ReadHttpContentBytesAsync(m_response.Content, cancellationToken);

        public async Task CopyBodyToAsync(
            Stream destination,
            Func<int, CancellationToken, ValueTask>? throttleAsync,
            Action<long>? onBytesRead,
            CancellationToken cancellationToken)
        {
            using var stream = await CompatHelper.ReadHttpContentStreamAsync(m_response.Content, cancellationToken).ConfigureAwait(false);
            var buf = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                while (true)
                {
                    var r = await CompatHelper.ReadStreamAsync(stream, buf, 0, buf.Length, cancellationToken).ConfigureAwait(false);
                    if (r <= 0) break;
                    if (throttleAsync is not null)
                    {
                        await throttleAsync(r, cancellationToken).ConfigureAwait(false);
                    }
                    await CompatHelper.WriteStreamAsync(destination, buf, 0, r, cancellationToken).ConfigureAwait(false);
                    onBytesRead?.Invoke(r);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }

        public void Dispose() => m_response.Dispose();
    }

    private sealed class MemoryBodyHttpContent : HttpContent
    {
        private readonly ReadOnlyMemory<byte> m_memory;
        private readonly Func<int, CancellationToken, ValueTask>? m_throttle;
        private readonly Action<long>? m_onBytesWritten;

        public MemoryBodyHttpContent(
            ReadOnlyMemory<byte> memory,
            string contentType,
            Func<int, CancellationToken, ValueTask>? throttle,
            Action<long>? onBytesWritten)
        {
            m_memory = memory;
            m_throttle = throttle;
            m_onBytesWritten = onBytesWritten;
            Headers.ContentLength = memory.Length;
            Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        }

        protected override bool TryComputeLength(out long length) { length = m_memory.Length; return true; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => SerializeCoreAsync(stream, CancellationToken.None);

#if NET5_0_OR_GREATER
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
            => SerializeCoreAsync(stream, cancellationToken);
#endif

        private async Task SerializeCoreAsync(Stream stream, CancellationToken ct)
        {
            const int sliceSize = 64 * 1024;
            var offset = 0;
#if !(NETSTANDARD2_1_OR_GREATER || NETCOREAPP2_1_OR_GREATER)
            var rented = ArrayPool<byte>.Shared.Rent(sliceSize);
            try
            {
                while (offset < m_memory.Length)
                {
                    var len = Math.Min(sliceSize, m_memory.Length - offset);
                    if (m_throttle is not null) await m_throttle(len, ct).ConfigureAwait(false);
                    m_memory.Slice(offset, len).Span.CopyTo(rented);
                    await stream.WriteAsync(rented, 0, len, ct).ConfigureAwait(false);
                    offset += len;
                    m_onBytesWritten?.Invoke(len);
                }
            }
            finally { ArrayPool<byte>.Shared.Return(rented); }
#else
            while (offset < m_memory.Length)
            {
                var len = Math.Min(sliceSize, m_memory.Length - offset);
                if (m_throttle is not null) await m_throttle(len, ct).ConfigureAwait(false);
                await stream.WriteAsync(m_memory.Slice(offset, len), ct).ConfigureAwait(false);
                offset += len;
                m_onBytesWritten?.Invoke(len);
            }
#endif
        }
    }

    private sealed class StreamSliceHttpContent : HttpContent
    {
        private readonly Stream m_stream;
        private readonly long m_length;
        private readonly Func<int, CancellationToken, ValueTask>? m_throttle;
        private readonly Action<long>? m_onBytesWritten;

        public StreamSliceHttpContent(
            Stream stream,
            long length,
            string contentType,
            Func<int, CancellationToken, ValueTask>? throttle,
            Action<long>? onBytesWritten)
        {
            m_stream = stream;
            m_length = length;
            m_throttle = throttle;
            m_onBytesWritten = onBytesWritten;
            Headers.ContentLength = length;
            Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        }

        protected override bool TryComputeLength(out long length) { length = m_length; return true; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => SerializeCoreAsync(stream, CancellationToken.None);

#if NET5_0_OR_GREATER
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
            => SerializeCoreAsync(stream, cancellationToken);
#endif

        private async Task SerializeCoreAsync(Stream destination, CancellationToken ct)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                long remaining = m_length;
                while (remaining > 0)
                {
                    var toRead = (int)Math.Min(buffer.Length, remaining);
                    var read = await CompatHelper.ReadStreamAsync(m_stream, buffer, 0, toRead, ct).ConfigureAwait(false);
                    if (read <= 0) throw new EndOfStreamException($"Stream ended prematurely with {remaining} bytes remaining.");
                    if (m_throttle is not null) await m_throttle(read, ct).ConfigureAwait(false);
                    await CompatHelper.WriteStreamAsync(destination, buffer, 0, read, ct).ConfigureAwait(false);
                    remaining -= read;
                    m_onBytesWritten?.Invoke(read);
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
    }
}
