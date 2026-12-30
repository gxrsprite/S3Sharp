using System.Buffers;
using System.Globalization;
using System.Net.Http.Headers;
using S3Sharp.Auth;
using S3Sharp.Client;
using S3Sharp.Models;
using S3Sharp.Options;

namespace S3Sharp.RustFSRdma;

/// <summary>One bounded transfer at a time. Use separate clients for independent windows.</summary>
public sealed class RdmaObjectClient : IAsyncDisposable
{
    private readonly S3ClientOptions settings;
    private readonly RdmaOptions options;
    private readonly S3Client s3;
    private readonly HttpClient control;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Func<IWindow> createWindow;
    internal RdmaBackend Backend => options.Backend;
    private TransferPath HostPath => Backend == RdmaBackend.CuObject ? TransferPath.CuObjectHost : TransferPath.NixlHost;
    private IWindow? host;
    private bool poisoned;
    private int closed;

    public RdmaObjectClient(S3ClientOptions settings, RdmaOptions? options = null)
        : this(settings, options ?? new(), null, null) { }

    internal RdmaObjectClient(S3ClientOptions source, RdmaOptions options,
        Func<IWindow>? factory, HttpMessageHandler? handler)
    {
        ArgumentNullException.ThrowIfNull(source);
        this.options = options;
        settings = source.Clone();
        settings.MaxRetries = 0;
        var ep = settings.Endpoint;
        if (!Enum.IsDefined(options.Backend) || !Enum.IsDefined(options.Mode) || options.WindowBytes is < 5242880 or > 1073741824 ||
            options.ThresholdBytes < 0 || settings.RequestTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options));
        if (ep is not { IsAbsoluteUri: true, Scheme: "http" or "https", AbsolutePath: "/", Query: "", Fragment: "", UserInfo: "" })
            throw new ArgumentException("Expected an absolute HTTP(S) origin.");
        if (options.Mode != RdmaMode.Off && (settings.HttpClient != null || settings.TransportFactory != null))
            throw new ArgumentException("RDMA requires the dedicated transport for all control requests.");
        if (options.Mode != RdmaMode.Off &&
            (ep != options.TrustedEndpoint || !settings.UsePathStyle ||
            (ep.Scheme != "https" && !options.AllowPlaintext) || settings.AllowInsecureTls ||
            settings.UseProxy || settings.Proxy != null))
            throw new ArgumentException("RDMA requires an explicitly trusted path-style endpoint and direct validated TLS or explicit lab plaintext.");
        createWindow = factory ?? (() => Backend == RdmaBackend.CuObject
            ? new CuObjectWindow(options.WindowBytes)
            : new NixlWindow(options.WindowBytes, options.UcxDevices));
        control = new HttpClient(handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
            PooledConnectionLifetime = TimeSpan.Zero, ActivityHeadersPropagator = null
        }) { Timeout = Timeout.InfiniteTimeSpan };
        if (settings.TransportFactory == null && settings.HttpClient == null && options.Mode != RdmaMode.Off)
            settings.HttpClient = control;
        s3 = new S3Client(settings);
    }

    public async ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref closed, 1);
        await gate.WaitAsync().ConfigureAwait(false);
        try { host?.Dispose(); }
        finally { s3.Dispose(); control.Dispose(); gate.Release(); }
    }

    private async Task Enter(string bucket, string key, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bucket);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (bucket.Contains('/') || bucket is "." or ".." || key.StartsWith('/') ||
            key.Split('/').Any(segment => segment is "." or ".."))
            throw new ArgumentException("Ambiguous S3 path.");
        await gate.WaitAsync(ct).ConfigureAwait(false);
        if (Volatile.Read(ref closed) != 0 || poisoned)
        {
            gate.Release();
            ObjectDisposedException.ThrowIf(Volatile.Read(ref closed) != 0, this);
            throw new InvalidOperationException("An unconfirmed exchange quarantined this client.");
        }
    }

    private string? Select(long length)
    {
        if (options.Mode == RdmaMode.Off) return "Disabled";
        if (length == 0 || (options.Mode == RdmaMode.Auto && length < options.ThresholdBytes))
        {
            if (options.Mode == RdmaMode.Require) throw new NotSupportedException("Empty transfer.");
            return "BelowThreshold";
        }
        try { host ??= createWindow(); return null; }
        catch (Exception e) when (options.Mode == RdmaMode.Auto &&
            e is NotSupportedException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        { return e.GetType().Name; }
    }

    public async Task<TransferResult> GetToAsync(string bucket, string key, Stream destination,
        long offset = 0, long? length = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite) throw new ArgumentException("Destination is not writable.");
        await Enter(bucket, key, cancellationToken).ConfigureAwait(false);
        try
        {
            var meta = await s3.HeadObjectAsync(bucket, key, cancellationToken).ConfigureAwait(false);
            var count = Count(meta.ContentLength, offset, length);
            var fallback = Select(count);
            if (fallback != null)
            {
                bool partial = count != meta.ContentLength;
                long received = 0;
                var actual = await s3.GetObjectAsync(bucket, key, destination, partial ? offset : null,
                    partial ? offset + count - 1 : null, meta.ETag, n => received += n, cancellationToken).ConfigureAwait(false);
                if (received != count || (meta.ETag != null && actual.ETag != meta.ETag) ||
                    (partial && actual.ContentRange != RangeText(offset, count, meta.ContentLength)))
                    throw new InvalidDataException("Unexpected HTTP object range.");
                return new(count, TransferPath.Http, actual.ETag, actual.VersionId, fallback);
            }
            return await ReadWindows(bucket, key, meta, offset, count, host!, destination, cancellationToken).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    private static long Count(long total, long start, long? length)
    {
        if (start < 0 || start > total || length is <= 0 || length > total - start || (start == total && total != 0))
            throw new ArgumentOutOfRangeException(nameof(length));
        return length ?? total - start;
    }

    private static string RangeText(long start, long size, long total) =>
        FormattableString.Invariant($"bytes {start}-{start + size - 1}/{total}");

    private async Task<TransferResult> ReadWindows(string bucket, string key, S3ObjectMetadata meta,
        long start, long count, IWindow window, Stream? output, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(meta.ETag))
            throw new InvalidDataException("A stable ETag is required for RDMA.");
        var bytes = output == null ? null : ArrayPool<byte>.Shared.Rent((int)Math.Min(options.WindowBytes, count));
        try
        {
            for (long done = 0; done < count;)
            {
                int size = (int)Math.Min(options.WindowBytes, count - done);
                await Exchange(bucket, key, window, window.Cuda ? done : 0, size, null, 0,
                    meta, start + done, ct).ConfigureAwait(false);
                if (bytes != null)
                {
                    window.Load(bytes, size);
                    await output!.WriteAsync(bytes.AsMemory(0, size), ct).ConfigureAwait(false);
                }
                done += size;
            }
            return new(count, !window.Cuda ? HostPath : Backend == RdmaBackend.CuObject ? TransferPath.CuObjectCuda : TransferPath.NixlCuda, meta.ETag, meta.VersionId);
        }
        finally { if (bytes != null) ArrayPool<byte>.Shared.Return(bytes, true); }
    }

    /// <summary>Download directly to a registered caller-owned CUDA allocation. No HTTP fallback.</summary>
    public Task<TransferResult> GetToCudaPointerAsync(string bucket, string key, CudaDeviceBuffer destination,
        long destinationOffset = 0, long offset = 0, long? length = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        destination.Slice(destinationOffset, length ?? 1);
        return GetCudaAsync(bucket, key, offset, length,
            (size, devices) => destination.Register(destinationOffset, size, devices, Backend), cancellationToken);
    }

    internal async Task<TransferResult> GetCudaAsync(string bucket, string key, long offset, long? length,
        Func<long, string, IWindow> allocate, CancellationToken ct)
    {
        await Enter(bucket, key, ct).ConfigureAwait(false);
        try
        {
            if (options.Mode == RdmaMode.Off) throw new NotSupportedException("RDMA disabled.");
            ct.ThrowIfCancellationRequested();
            var meta = await s3.HeadObjectAsync(bucket, key, ct).ConfigureAwait(false);
            var count = Count(meta.ContentLength, offset, length);
            if (count == 0) throw new NotSupportedException("Empty CUDA registration.");
            var window = allocate(count, options.UcxDevices);
            try { return await ReadWindows(bucket, key, meta, offset, count, window, null, ct).ConfigureAwait(false); }
            finally
            {
                try { window.Dispose(); }
                catch { poisoned = true; throw; }
            }
        }
        finally { gate.Release(); }
    }

    public async Task<TransferResult> PutFromAsync(string bucket, string key, Stream source,
        long length, string contentType = "application/octet-stream", CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.CanRead || length < 0 || (source.CanSeek && length > source.Length - source.Position))
            throw new ArgumentException("Invalid stream or source length.");
        var ct = cancellationToken;
        await Enter(bucket, key, ct).ConfigureAwait(false);
        try
        {
            var fallback = Select(length);
            if (fallback != null && length <= options.WindowBytes)
            {
                var result = await s3.PutObjectAsync(bucket, key, source, length, contentType, cancellationToken: ct).ConfigureAwait(false);
                return new(length, TransferPath.Http, result.ETag, result.VersionId, fallback);
            }
            if (length > 10000L * options.WindowBytes) throw new ArgumentOutOfRangeException(nameof(length));
            var id = await s3.CreateMultipartUploadAsync(bucket, key, contentType, cancellationToken: ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(id)) throw new InvalidDataException("Empty upload ID.");
            var parts = new List<S3CompletedPart>();
            try
            {
                var bytes = ArrayPool<byte>.Shared.Rent((int)Math.Min(length, options.WindowBytes));
                try
                {
                    for (long done = 0; done < length;)
                    {
                        int n = (int)Math.Min(length - done, options.WindowBytes);
                        await source.ReadExactlyAsync(bytes.AsMemory(0, n), ct).ConfigureAwait(false);
                        int number = parts.Count + 1;
                        if (fallback != null)
                        {
                            var part = await s3.UploadPartAsync(bucket, key, id, number, bytes.AsMemory(0, n),
                                cancellationToken: ct).ConfigureAwait(false);
                            if (string.IsNullOrWhiteSpace(part.ETag)) throw new InvalidDataException("Missing part ETag.");
                            parts.Add(part);
                        }
                        else
                        {
                            host!.Store(bytes, n);
                            var tag = await Exchange(bucket, key, host, 0, n, id, number, null, 0, ct).ConfigureAwait(false);
                            parts.Add(new(number, tag));
                        }
                        done += n;
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(bytes, true); }
                ct.ThrowIfCancellationRequested();
            }
            catch (Exception ex)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try { await s3.AbortMultipartUploadAsync(bucket, key, id, cleanup.Token).ConfigureAwait(false); }
                catch (Exception abort) { ex.Data["AbortFailure"] = abort; ex.Data["UploadId"] = id; }
                throw;
            }

            try
            {
                var result = await s3.CompleteMultipartUploadAsync(bucket, key, id, parts, ct).ConfigureAwait(false);
                var confirmed = await s3.HeadObjectAsync(bucket, key, ct).ConfigureAwait(false);
                if (confirmed.ContentLength != length || confirmed.ETag != result.ETag)
                    throw new InvalidDataException("Object changed or commit verification failed.");
                return new(length, fallback == null ? HostPath : TransferPath.Http, result.ETag, confirmed.VersionId, fallback);
            }
            catch (Exception ex) { throw new CommitUnknownException(id, ex); }
        }
        finally { gate.Release(); }
    }

    private async Task<string> Exchange(string bucket, string key, IWindow window, long localOffset,
        int size, string? upload, int number, S3ObjectMetadata? meta, long start, CancellationToken ct)
    {
        if (localOffset < 0 || size <= 0 || size > window.Capacity - localOffset)
            throw new ArgumentOutOfRangeException(nameof(size));
        bool get = meta != null;
        bool range = get && size != meta!.ContentLength;
        List<(string, string)> query = [];
        if (!get) query.AddRange([("partNumber", number.ToString(CultureInfo.InvariantCulture)), ("uploadId", upload!)]);
        else if (meta!.VersionId is { Length: > 0 } version && version != "null") query.Add(("versionId", version));
        var (authority, path) = AwsSigV4Signer.ResolveEndpointHostAndUri(settings, bucket, key);
        var target = $"{settings.Endpoint.Scheme}://{authority}{path}";
        if (query.Count != 0) target += "?" + AwsSigV4Signer.BuildCanonicalQueryString(query);
        var method = get ? HttpMethod.Get : HttpMethod.Put;
        using var request = new HttpRequestMessage(method, target);
        if (request.RequestUri!.AbsoluteUri != target) throw new ArgumentException("URL would be rewritten.");
        if (!get) request.Content = new ByteArrayContent([]);
        bool cu = Backend == RdmaBackend.CuObject;
        bool uncertain = false;
        ct.ThrowIfCancellationRequested();
        try
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (cu)
                headers["x-amz-rdma-token"] = window.AcquireToken(localOffset, size, get);
            else
            {
                var address = checked((ulong)window.Address + (ulong)localOffset);
                var kind = window.Cuda ? "vram" : "dram";
                headers["x-rustfs-nixl-agent"] = window.Agent;
                headers["x-rustfs-nixl-metadata"] = window.Metadata;
                headers["x-rustfs-nixl-buffer"] = FormattableString.Invariant($"{kind}:{window.Device}:{address}:{size}");
            }
            if (get) headers["If-Match"] = new EntityTagHeaderValue($"\"{meta!.ETag}\"").ToString();
            if (range) headers["Range"] = FormattableString.Invariant($"bytes={start}-{start + size - 1}");
            AwsSigV4Signer.SignHeaders(headers, method.Method, path, query, authority, AwsSigV4Signer.UnsignedPayload, settings);
            foreach (var header in headers)
            {
                if (header.Value.Any(char.IsControl) || !request.Headers.TryAddWithoutValidation(header.Key, header.Value))
                    throw new InvalidDataException("Invalid control header.");
            }
            request.Headers.ConnectionClose = true;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(settings.RequestTimeout);
            ct.ThrowIfCancellationRequested();
            uncertain = true;
            using var response = await control.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            int status = range ? 206 : 200;
            if ((int)response.StatusCode != status || response.RequestMessage?.RequestUri != request.RequestUri ||
                Single(response, "x-amz-rdma-reply") != status.ToString(CultureInfo.InvariantCulture) ||
                Single(response, "x-amz-rdma-bytes-transferred") != size.ToString(CultureInfo.InvariantCulture) ||
                !await EmptyBody(response.Content, timeout.Token).ConfigureAwait(false))
                throw new InvalidDataException($"Unconfirmed RDMA transfer (HTTP {(int)response.StatusCode}).");
            uncertain = false;
            var rawTag = Single(response, "ETag");
            if (!EntityTagHeaderValue.TryParse(rawTag, out var parsed) || parsed.IsWeak || parsed.Tag == "*")
                throw new InvalidDataException("Missing or invalid ETag.");
            var etag = parsed.Tag.Trim('"');
            if (string.IsNullOrWhiteSpace(etag) || (get && etag != meta!.ETag) ||
                (range && response.Content.Headers.ContentRange?.ToString() != RangeText(start, size, meta!.ContentLength)) ||
                (get && meta!.VersionId is { Length: > 0 } v && v != "null" && Single(response, "x-amz-version-id") != v))
                throw new InvalidDataException("Unexpected object identity or range.");
            return etag;
        }
        finally
        {
            if (uncertain) { poisoned = true; window.Quarantine(); }
            else if (cu)
            {
                try { window.ReleaseToken(); }
                catch { poisoned = true; window.Quarantine(); throw; }
            }
        }
    }

    private static async Task<bool> EmptyBody(HttpContent content, CancellationToken ct)
    {
        if (content.Headers.ContentLength is > 0) return false;
        var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await stream.ReadAsync(new byte[1], ct).ConfigureAwait(false) == 0;
    }

    private static string? Single(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.SingleOrDefault() : null;
}
