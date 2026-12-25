using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using S3Sharp.Xml;

namespace S3Sharp.IntegrationTests;

internal sealed class InMemoryS3HttpServer : IDisposable
{
    private sealed class StoredObject
    {
        public byte[] Data { get; set; } = Array.Empty<byte>();
        public string ContentType { get; set; } = "application/octet-stream";
        public string ETag { get; set; } = string.Empty;
        public Dictionary<string, string> Metadata { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Tags { get; set; } = new(StringComparer.Ordinal);
    }

    private sealed class MultipartSession
    {
        public string Bucket { get; init; } = string.Empty;
        public string Key { get; init; } = string.Empty;
        public ConcurrentDictionary<int, byte[]> Parts { get; } = new();
    }

    private readonly HttpListener m_listener;
    private readonly CancellationTokenSource m_cts = new();
    private readonly Task m_loopTask;
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, StoredObject>> m_buckets = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, MultipartSession> m_uploads = new(StringComparer.Ordinal);
    private int m_remaining503Faults;

    public Uri Endpoint { get; }

    public InMemoryS3HttpServer()
    {
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        Endpoint = new Uri($"http://127.0.0.1:{port}");
        m_listener = new HttpListener();
        m_listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        m_listener.Start();
        m_loopTask = Task.Run(() => AcceptLoopAsync(m_cts.Token));
    }

    public void InjectTransient503(int count) => Interlocked.Exchange(ref m_remaining503Faults, count);

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await m_listener.GetContextAsync().ConfigureAwait(false); }
            catch { break; }
            _ = Task.Run(() => HandleContextAsync(ctx), ct);
        }
    }

    private async Task HandleContextAsync(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        var resp = ctx.Response;
        try
        {
            if (Interlocked.Decrement(ref m_remaining503Faults) >= 0)
            {
                await WriteXmlAsync(resp, 503, "<Error><Code>SlowDown</Code><Message>Injected transient fault</Message></Error>");
                return;
            }

            var auth = req.Headers["Authorization"];
            if (string.IsNullOrEmpty(auth) || !auth.StartsWith("AWS4-HMAC-SHA256 ", StringComparison.Ordinal))
            {
                await WriteXmlAsync(resp, 403, "<Error><Code>AccessDenied</Code><Message>Missing SigV4</Message></Error>");
                return;
            }

            var rawPath = req.Url!.AbsolutePath.TrimStart('/');
            var slashIdx = rawPath.IndexOf('/');
            var bucket = slashIdx >= 0 ? Uri.UnescapeDataString(rawPath[..slashIdx]) : Uri.UnescapeDataString(rawPath);
            var key = slashIdx >= 0 ? Uri.UnescapeDataString(rawPath[(slashIdx + 1)..]) : string.Empty;
            var method = req.HttpMethod.ToUpperInvariant();
            var query = ParseQuery(req.Url.Query);

            if (string.IsNullOrEmpty(bucket) && method == "GET")
            {
                var sb = new StringBuilder("<ListAllMyBucketsResult><Buckets>");
                foreach (var b in m_buckets.Keys) sb.Append($"<Bucket><Name>{b}</Name><CreationDate>2026-01-01T00:00:00Z</CreationDate></Bucket>");
                sb.Append("</Buckets></ListAllMyBucketsResult>");
                await WriteXmlAsync(resp, 200, sb.ToString());
                return;
            }

            if (string.IsNullOrEmpty(key))
            {
                if (method == "PUT") { m_buckets.TryAdd(bucket, new ConcurrentDictionary<string, StoredObject>(StringComparer.Ordinal)); resp.StatusCode = 200; resp.Close(); return; }
                if (method == "HEAD") { resp.StatusCode = m_buckets.ContainsKey(bucket) ? 200 : 404; resp.Close(); return; }
                if (method == "DELETE") { m_buckets.TryRemove(bucket, out _); resp.StatusCode = 204; resp.Close(); return; }
                if (method == "GET" && query.ContainsKey("location")) { await WriteXmlAsync(resp, 200, "<LocationConstraint>us-east-1</LocationConstraint>"); return; }
                if (method == "GET" && query.ContainsKey("uploads"))
                {
                    var sb = new StringBuilder($"<ListMultipartUploadsResult><Bucket>{bucket}</Bucket><IsTruncated>false</IsTruncated>");
                    foreach (var kv in m_uploads.Where(u => u.Value.Bucket == bucket))
                        sb.Append($"<Upload><Key>{kv.Value.Key}</Key><UploadId>{kv.Key}</UploadId><Initiated>2026-01-01T00:00:00Z</Initiated></Upload>");
                    sb.Append("</ListMultipartUploadsResult>");
                    await WriteXmlAsync(resp, 200, sb.ToString());
                    return;
                }
                if (method == "GET" && query.ContainsKey("list-type"))
                {
                    if (!m_buckets.TryGetValue(bucket, out var objs)) { await WriteXmlAsync(resp, 404, "<Error><Code>NoSuchBucket</Code><Message>Not found</Message></Error>"); return; }
                    query.TryGetValue("prefix", out var prefix); prefix ??= string.Empty;
                    var matched = objs.Where(kv => kv.Key.StartsWith(prefix, StringComparison.Ordinal)).ToList();
                    var sb = new StringBuilder($"<ListBucketResult><Name>{bucket}</Name><KeyCount>{matched.Count}</KeyCount><IsTruncated>false</IsTruncated>");
                    foreach (var kv in matched) sb.Append($"<Contents><Key>{kv.Key}</Key><Size>{kv.Value.Data.Length}</Size><ETag>\"{kv.Value.ETag}\"</ETag></Contents>");
                    sb.Append("</ListBucketResult>");
                    await WriteXmlAsync(resp, 200, sb.ToString());
                    return;
                }
                if (method == "POST" && query.ContainsKey("delete"))
                {
                    var xmlText = Encoding.UTF8.GetString(await ReadBodyAsync(req));
                    var deleted = new List<string>();
                    if (m_buckets.TryGetValue(bucket, out var objs))
                    {
                        var idx = 0;
                        while ((idx = xmlText.IndexOf("<Key>", idx, StringComparison.Ordinal)) >= 0)
                        {
                            var end = xmlText.IndexOf("</Key>", idx, StringComparison.Ordinal);
                            if (end < 0) break;
                            var k = xmlText[(idx + 5)..end];
                            objs.TryRemove(k, out _);
                            deleted.Add(k);
                            idx = end + 6;
                        }
                    }
                    var sb = new StringBuilder("<DeleteResult>");
                    foreach (var d in deleted) sb.Append($"<Deleted><Key>{d}</Key></Deleted>");
                    sb.Append("</DeleteResult>");
                    await WriteXmlAsync(resp, 200, sb.ToString());
                    return;
                }
            }

            if (!m_buckets.TryGetValue(bucket, out var bucketStore))
            {
                await WriteXmlAsync(resp, 404, "<Error><Code>NoSuchBucket</Code><Message>NoSuchBucket</Message></Error>");
                return;
            }

            if (method == "POST" && query.ContainsKey("uploads"))
            {
                var uid = Guid.NewGuid().ToString("N");
                m_uploads[uid] = new MultipartSession { Bucket = bucket, Key = key };
                await WriteXmlAsync(resp, 200, $"<InitiateMultipartUploadResult><Bucket>{bucket}</Bucket><Key>{key}</Key><UploadId>{uid}</UploadId></InitiateMultipartUploadResult>");
                return;
            }

            if (method == "GET" && query.TryGetValue("uploadId", out var listUid))
            {
                if (!m_uploads.TryGetValue(listUid, out var sess)) { await WriteXmlAsync(resp, 404, "<Error><Code>NoSuchUpload</Code><Message>Missing</Message></Error>"); return; }
                var sb = new StringBuilder($"<ListPartsResult><Bucket>{bucket}</Bucket><Key>{key}</Key><UploadId>{listUid}</UploadId><IsTruncated>false</IsTruncated>");
                foreach (var kv in sess.Parts.OrderBy(static p => p.Key))
                    sb.Append($"<Part><PartNumber>{kv.Key}</PartNumber><ETag>\"{Convert.ToHexString(MD5.HashData(kv.Value)).ToLowerInvariant()}\"</ETag><Size>{kv.Value.Length}</Size></Part>");
                sb.Append("</ListPartsResult>");
                await WriteXmlAsync(resp, 200, sb.ToString());
                return;
            }

            if (method == "DELETE" && query.TryGetValue("uploadId", out var abortUid))
            {
                m_uploads.TryRemove(abortUid, out _); resp.StatusCode = 204; resp.Close(); return;
            }

            if (method == "PUT" && query.TryGetValue("uploadId", out var upUid) && query.TryGetValue("partNumber", out var pnVal))
            {
                var pn = int.Parse(pnVal);
                var copySrc = req.Headers["x-amz-copy-source"];
                if (!string.IsNullOrEmpty(copySrc))
                {
                    var srcPath = copySrc.TrimStart('/');
                    var sIdx = srcPath.IndexOf('/');
                    var srcData = m_buckets[Uri.UnescapeDataString(srcPath[..sIdx])][Uri.UnescapeDataString(srcPath[(sIdx + 1)..])].Data;
                    var rangeHdr = req.Headers["x-amz-copy-source-range"];
                    byte[] partBytes;
                    if (!string.IsNullOrEmpty(rangeHdr))
                    {
                        var parts = rangeHdr.Replace("bytes=", "", StringComparison.OrdinalIgnoreCase).Split('-');
                        partBytes = srcData[int.Parse(parts[0])..(int.Parse(parts[1]) + 1)];
                    }
                    else partBytes = srcData.ToArray();
                    m_uploads[upUid].Parts[pn] = partBytes;
                    await WriteXmlAsync(resp, 200, $"<CopyPartResult><ETag>\"{Convert.ToHexString(MD5.HashData(partBytes)).ToLowerInvariant()}\"</ETag></CopyPartResult>");
                    return;
                }
                var body = await ReadBodyAsync(req);
                m_uploads[upUid].Parts[pn] = body;
                resp.Headers["ETag"] = $"\"{Convert.ToHexString(MD5.HashData(body)).ToLowerInvariant()}\"";
                resp.StatusCode = 200;
                resp.Close();
                return;
            }

            if (method == "POST" && query.TryGetValue("uploadId", out var compUid))
            {
                var session = m_uploads[compUid];
                using var ms = new MemoryStream();
                foreach (var kv in session.Parts.OrderBy(static p => p.Key)) ms.Write(kv.Value);
                var combined = ms.ToArray();
                var etag = Convert.ToHexString(MD5.HashData(combined)).ToLowerInvariant() + "-" + session.Parts.Count;
                bucketStore[key] = new StoredObject { Data = combined, ETag = etag };
                m_uploads.TryRemove(compUid, out _);
                await WriteXmlAsync(resp, 200, $"<CompleteMultipartUploadResult><Bucket>{bucket}</Bucket><Key>{key}</Key><ETag>\"{etag}\"</ETag></CompleteMultipartUploadResult>");
                return;
            }

            if (query.ContainsKey("tagging"))
            {
                if (!bucketStore.TryGetValue(key, out var obj)) { await WriteXmlAsync(resp, 404, "<Error><Code>NoSuchKey</Code><Message>Not found</Message></Error>"); return; }
                if (method == "GET") { await WriteXmlAsync(resp, 200, Encoding.UTF8.GetString(S3XmlHelper.BuildTaggingXml(obj.Tags))); return; }
                if (method == "PUT") { obj.Tags = S3XmlHelper.ParseTagging(await ReadBodyAsync(req)); resp.StatusCode = 200; resp.Close(); return; }
                if (method == "DELETE") { obj.Tags.Clear(); resp.StatusCode = 204; resp.Close(); return; }
            }

            if (method == "PUT")
            {
                var copySrc = req.Headers["x-amz-copy-source"];
                if (!string.IsNullOrEmpty(copySrc))
                {
                    var srcPath = copySrc.TrimStart('/');
                    var sIdx = srcPath.IndexOf('/');
                    var srcObj = m_buckets[Uri.UnescapeDataString(srcPath[..sIdx])][Uri.UnescapeDataString(srcPath[(sIdx + 1)..])];
                    bucketStore[key] = new StoredObject { Data = srcObj.Data.ToArray(), ETag = srcObj.ETag, ContentType = srcObj.ContentType };
                    await WriteXmlAsync(resp, 200, $"<CopyObjectResult><ETag>\"{srcObj.ETag}\"</ETag></CopyObjectResult>");
                    return;
                }
                var data = await ReadBodyAsync(req);
                var obj = new StoredObject { Data = data, ContentType = req.ContentType ?? "application/octet-stream", ETag = Convert.ToHexString(MD5.HashData(data)).ToLowerInvariant() };
                foreach (string? hName in req.Headers.AllKeys)
                    if (hName is not null && hName.StartsWith("x-amz-meta-", StringComparison.OrdinalIgnoreCase))
                        obj.Metadata[hName[11..]] = req.Headers[hName] ?? string.Empty;
                bucketStore[key] = obj;
                resp.Headers["ETag"] = $"\"{obj.ETag}\"";
                resp.StatusCode = 200;
                resp.Close();
                return;
            }

            if (method == "HEAD")
            {
                if (!bucketStore.TryGetValue(key, out var obj)) { resp.StatusCode = 404; resp.Close(); return; }
                resp.ContentLength64 = obj.Data.Length;
                resp.ContentType = obj.ContentType;
                resp.Headers["ETag"] = $"\"{obj.ETag}\"";
                foreach (var kv in obj.Metadata) resp.Headers["x-amz-meta-" + kv.Key] = kv.Value;
                resp.StatusCode = 200;
                resp.Close();
                return;
            }

            if (method == "GET")
            {
                if (!bucketStore.TryGetValue(key, out var obj)) { await WriteXmlAsync(resp, 404, "<Error><Code>NoSuchKey</Code><Message>Not found</Message></Error>"); return; }
                var ifMatch = req.Headers["If-Match"]?.Trim('"');
                if (!string.IsNullOrEmpty(ifMatch) && !string.Equals(ifMatch, obj.ETag, StringComparison.Ordinal))
                {
                    await WriteXmlAsync(resp, 412, "<Error><Code>PreconditionFailed</Code><Message>ETag mismatch</Message></Error>");
                    return;
                }
                var slice = obj.Data;
                var status = 200;
                var rangeHdr = req.Headers["Range"];
                if (!string.IsNullOrEmpty(rangeHdr))
                {
                    var parts = rangeHdr.Replace("bytes=", "", StringComparison.OrdinalIgnoreCase).Split('-');
                    var s = int.Parse(parts[0]);
                    var e = string.IsNullOrEmpty(parts[1]) ? obj.Data.Length - 1 : int.Parse(parts[1]);
                    slice = obj.Data[s..(e + 1)];
                    status = 206;
                }
                resp.StatusCode = status;
                resp.ContentType = obj.ContentType;
                resp.ContentLength64 = slice.Length;
                resp.Headers["ETag"] = $"\"{obj.ETag}\"";
                foreach (var kv in obj.Metadata) resp.Headers["x-amz-meta-" + kv.Key] = kv.Value;
                await resp.OutputStream.WriteAsync(slice);
                resp.Close();
                return;
            }

            if (method == "DELETE") { bucketStore.TryRemove(key, out _); resp.StatusCode = 204; resp.Close(); return; }
            resp.StatusCode = 400; resp.Close();
        }
        catch { try { resp.StatusCode = 500; resp.Close(); } catch { } }
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(query)) return dict;
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq < 0) dict[Uri.UnescapeDataString(part)] = string.Empty;
            else dict[Uri.UnescapeDataString(part[..eq])] = Uri.UnescapeDataString(part[(eq + 1)..]);
        }
        return dict;
    }

    private static async Task<byte[]> ReadBodyAsync(HttpListenerRequest req)
    {
        using var ms = new MemoryStream();
        await req.InputStream.CopyToAsync(ms);
        return ms.ToArray();
    }

    private static async Task WriteXmlAsync(HttpListenerResponse resp, int statusCode, string xml)
    {
        var bytes = Encoding.UTF8.GetBytes(xml);
        resp.StatusCode = statusCode;
        resp.ContentType = "application/xml";
        resp.ContentLength64 = bytes.Length;
        await resp.OutputStream.WriteAsync(bytes);
        resp.Close();
    }

    public void Dispose()
    {
        m_cts.Cancel();
        try { m_listener.Stop(); m_listener.Close(); } catch { }
        try { m_loopTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
        m_cts.Dispose();
    }
}
