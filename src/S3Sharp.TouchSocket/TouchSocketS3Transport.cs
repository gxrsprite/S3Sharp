using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Pipelines;
using S3Sharp.Options;
using S3Sharp.Transport;
using TouchSocket.Core;
using TouchSocket.Http;
using TouchSocket.Sockets;

namespace S3Sharp.TouchSocket;

/// <summary>
/// 基于 TouchSocket.Http 的可插拔 S3 HTTP 传输层实现（支持连接池复用与零复制内存发送）。
/// </summary>
public sealed class TouchSocketS3Transport : IS3HttpTransport
{
    private readonly ConcurrentDictionary<string, ConcurrentBag<global::TouchSocket.Http.HttpClient>> m_pools = new(StringComparer.OrdinalIgnoreCase);
    private readonly ClientSslOption? m_sslOption;
    private readonly int m_maxPerHost;
    private int m_disposed;

    /// <summary>初始化 <see cref="TouchSocketS3Transport"/> 实例。</summary>
    public TouchSocketS3Transport(ClientSslOption? sslOption = null, int maxConnectionsPerHost = 32)
    {
        m_sslOption = sslOption;
        m_maxPerHost = Math.Max(1, maxConnectionsPerHost);
    }

    /// <inheritdoc/>
    public async Task<IS3TransportResponse> SendAsync(S3TransportRequest request, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref m_disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(TouchSocketS3Transport));
        }

        var authorityUrl = $"{request.Scheme}://{request.Host}";
        var tsRequest = new HttpRequest
        {
            Method = new global::TouchSocket.Http.HttpMethod(request.Method),
            URL = request.CanonicalUri
        };

        if (request.QueryParams is not null)
        {
            foreach (var (qk, qv) in request.QueryParams)
            {
                tsRequest.Query.Add(qk, qv);
            }
        }

        foreach (var kv in request.Headers)
        {
            tsRequest.Headers[kv.Key] = kv.Value;
        }

        if (request.MemoryBody.HasValue)
        {
            tsRequest.Content = new MemoryBodyContent(
                request.MemoryBody.Value,
                request.ContentType ?? "application/octet-stream",
                request.ThrottleAsync,
                request.OnBytesWritten);
        }
        else if (request.StreamBody is not null)
        {
            tsRequest.Content = new StreamSliceContent(
                request.StreamBody,
                request.ContentLength,
                request.ContentType ?? "application/octet-stream",
                request.ThrottleAsync,
                request.OnBytesWritten);
        }
        else if (string.Equals(request.Method, "PUT", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(request.Method, "POST", StringComparison.OrdinalIgnoreCase))
        {
            tsRequest.Headers[HttpHeaders.ContentLength] = "0";
        }

        var client = await RentAsync(authorityUrl, cancellationToken).ConfigureAwait(false);
        try
        {
            var result = await client.RequestAsync(tsRequest, cancellationToken).ConfigureAwait(false);
            var isHead = string.Equals(request.Method, "HEAD", StringComparison.OrdinalIgnoreCase);
            return new TouchSocketResponseWrapper(this, authorityUrl, client, result, isHead);
        }
        catch
        {
            Return(authorityUrl, client, broken: true);
            throw;
        }
    }

    private async ValueTask<global::TouchSocket.Http.HttpClient> RentAsync(string authorityUrl, CancellationToken cancellationToken)
    {
        var bag = m_pools.GetOrAdd(authorityUrl, static _ => new ConcurrentBag<global::TouchSocket.Http.HttpClient>());
        while (bag.TryTake(out var existing))
        {
            if (existing.Online) return existing;
            existing.SafeDispose();
        }

        var client = new global::TouchSocket.Http.HttpClient();
        var config = new TouchSocketConfig()
            .SetRemoteIPHost(new IPHost(authorityUrl));

        if (m_sslOption is not null)
        {
            config.SetValue(TouchSocketConfigExtension.ClientSslOptionProperty, m_sslOption);
        }

        await client.SetupAsync(config).ConfigureAwait(false);
        await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
        return client;
    }

    internal void Return(string authorityUrl, global::TouchSocket.Http.HttpClient client, bool broken)
    {
        if (broken || Volatile.Read(ref m_disposed) != 0 || !client.Online)
        {
            client.SafeDispose();
            return;
        }

        var bag = m_pools.GetOrAdd(authorityUrl, static _ => new ConcurrentBag<global::TouchSocket.Http.HttpClient>());
        if (bag.Count >= m_maxPerHost)
        {
            client.SafeDispose();
            return;
        }
        bag.Add(client);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref m_disposed, 1) == 0)
        {
            foreach (var bag in m_pools.Values)
            {
                while (bag.TryTake(out var client)) client.SafeDispose();
            }
            m_pools.Clear();
        }
    }

    private sealed class TouchSocketResponseWrapper : IS3TransportResponse
    {
        private readonly TouchSocketS3Transport m_owner;
        private readonly string m_authority;
        private readonly global::TouchSocket.Http.HttpClient m_client;
        private readonly HttpResponseResult m_result;
        private readonly bool m_isHead;
        private bool m_bodyConsumed;
        private int m_disposed;

        public TouchSocketResponseWrapper(
            TouchSocketS3Transport owner,
            string authority,
            global::TouchSocket.Http.HttpClient client,
            HttpResponseResult result,
            bool isHead)
        {
            m_owner = owner;
            m_authority = authority;
            m_client = client;
            m_result = result;
            m_isHead = isHead;
        }

        public int StatusCode => m_result.Response.StatusCode;
        public string? ReasonPhrase => m_result.Response.StatusMessage;
        public long ContentLength => m_result.Response.ContentLength >= 0 ? m_result.Response.ContentLength : 0;
        public string? ContentType => GetHeader("Content-Type");
        public DateTimeOffset? LastModified => null;

        public string? GetHeader(string name)
        {
            if (m_result.Response.Headers.TryGetValue(name, out var val) && !val.IsEmpty)
            {
                return val.ToString();
            }
            return null;
        }

        public IEnumerable<KeyValuePair<string, string>> GetAllHeaders()
        {
            foreach (var kv in m_result.Response.Headers)
            {
                yield return new KeyValuePair<string, string>(kv.Key, kv.Value.ToString());
            }
        }

        public async Task<byte[]> ReadBodyAsBytesAsync(CancellationToken cancellationToken)
        {
            var mem = await m_result.Response.GetContentAsync(cancellationToken).ConfigureAwait(false);
            m_bodyConsumed = true;
            return mem.IsEmpty ? Array.Empty<byte>() : mem.ToArray();
        }

        public async Task CopyBodyToAsync(
            Stream destination,
            Func<int, CancellationToken, ValueTask>? throttleAsync,
            Action<long>? onBytesRead,
            CancellationToken cancellationToken)
        {
            var buf = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                while (true)
                {
                    var r = await m_result.Response.ReadAsync(buf, cancellationToken).ConfigureAwait(false);
                    if (r <= 0) break;
                    if (throttleAsync is not null)
                    {
                        await throttleAsync(r, cancellationToken).ConfigureAwait(false);
                    }
#if NETSTANDARD2_1_OR_GREATER || NETCOREAPP2_1_OR_GREATER
                    await destination.WriteAsync(buf.AsMemory(0, r), cancellationToken).ConfigureAwait(false);
#else
                    await destination.WriteAsync(buf, 0, r, cancellationToken).ConfigureAwait(false);
#endif
                    onBytesRead?.Invoke(r);
                }
                m_bodyConsumed = true;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref m_disposed, 1) == 0)
            {
                var broken = !m_bodyConsumed && (m_isHead || m_result.Response.ContentLength != 0 || m_result.Response.IsChunk);
                m_result.Dispose();
                m_owner.Return(m_authority, m_client, broken: broken);
            }
        }
    }

    private sealed class MemoryBodyContent : global::TouchSocket.Http.HttpContent
    {
        private readonly ReadOnlyMemory<byte> m_memory;
        private readonly string m_contentType;
        private readonly Func<int, CancellationToken, ValueTask>? m_throttle;
        private readonly Action<long>? m_onBytesWritten;

        public MemoryBodyContent(
            ReadOnlyMemory<byte> memory,
            string contentType,
            Func<int, CancellationToken, ValueTask>? throttle,
            Action<long>? onBytesWritten)
        {
            m_memory = memory;
            m_contentType = contentType;
            m_throttle = throttle;
            m_onBytesWritten = onBytesWritten;
        }

        protected override bool OnBuildingContent<TByteBlock>(ref TByteBlock byteBlock)
        {
            if (m_memory.IsEmpty) return true;
            if (m_throttle is null && m_onBytesWritten is null && m_memory.Length <= 512 * 1024)
            {
                byteBlock.Write(m_memory.Span);
                return true;
            }
            return false;
        }

        protected override void OnBuildingHeader(IHttpHeader header)
        {
            header[HttpHeaders.ContentLength] = m_memory.Length.ToString(CultureInfo.InvariantCulture);
            header[HttpHeaders.ContentType] = m_contentType;
        }

        protected override async Task WriteContent(PipeWriter writer, CancellationToken cancellationToken)
        {
            const int sliceSize = 64 * 1024;
            var offset = 0;
            while (offset < m_memory.Length)
            {
                var len = Math.Min(sliceSize, m_memory.Length - offset);
                if (m_throttle is not null) await m_throttle(len, cancellationToken).ConfigureAwait(false);
                await writer.WriteAsync(m_memory.Slice(offset, len), cancellationToken).ConfigureAwait(false);
                offset += len;
                m_onBytesWritten?.Invoke(len);
            }
        }
    }

    private sealed class StreamSliceContent : global::TouchSocket.Http.HttpContent
    {
        private readonly Stream m_stream;
        private readonly long m_length;
        private readonly string m_contentType;
        private readonly Func<int, CancellationToken, ValueTask>? m_throttle;
        private readonly Action<long>? m_onBytesWritten;

        public StreamSliceContent(
            Stream stream,
            long length,
            string contentType,
            Func<int, CancellationToken, ValueTask>? throttle,
            Action<long>? onBytesWritten)
        {
            m_stream = stream;
            m_length = length;
            m_contentType = contentType;
            m_throttle = throttle;
            m_onBytesWritten = onBytesWritten;
        }

        protected override bool OnBuildingContent<TByteBlock>(ref TByteBlock byteBlock) => m_length == 0;

        protected override void OnBuildingHeader(IHttpHeader header)
        {
            header[HttpHeaders.ContentLength] = m_length.ToString(CultureInfo.InvariantCulture);
            header[HttpHeaders.ContentType] = m_contentType;
        }

        protected override async Task WriteContent(PipeWriter writer, CancellationToken cancellationToken)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                long remaining = m_length;
                while (remaining > 0)
                {
                    var toRead = (int)Math.Min(buffer.Length, remaining);
#if NETSTANDARD2_1_OR_GREATER || NETCOREAPP2_1_OR_GREATER
                    var read = await m_stream.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
#else
                    var read = await m_stream.ReadAsync(buffer, 0, toRead, cancellationToken).ConfigureAwait(false);
#endif
                    if (read <= 0) throw new EndOfStreamException($"Stream ended prematurely with {remaining} bytes remaining.");
                    if (m_throttle is not null) await m_throttle(read, cancellationToken).ConfigureAwait(false);
                    await writer.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    remaining -= read;
                    m_onBytesWritten?.Invoke(read);
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
    }
}

/// <summary>
/// <see cref="S3ClientOptions"/> 的 TouchSocket.Http 传输层扩展方法。
/// </summary>
public static class S3ClientOptionsTouchSocketExtensions
{
    /// <summary>
    /// 配置 <see cref="S3ClientOptions"/> 使用 <see cref="TouchSocketS3Transport"/> 作为底层 HTTP 传输层。
    /// </summary>
    public static S3ClientOptions UseTouchSocket(
        this S3ClientOptions options,
        ClientSslOption? sslOption = null,
        int? maxConnectionsPerHost = null)
    {
        if (options is null) throw new ArgumentNullException(nameof(options));

        options.TransportFactory = opt => new TouchSocketS3Transport(
            sslOption,
            maxConnectionsPerHost ?? opt.MaxConnectionsPerServer);
        return options;
    }
}
