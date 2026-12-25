using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using S3Sharp.Internal;
using S3Sharp.Options;

namespace S3Sharp.Auth;

/// <summary>
/// 传输层无关的 AWS Signature Version 4 签名与预签名 URL 生成器（零反射、NativeAOT 兼容）。
/// </summary>
public static class AwsSigV4Signer
{
    /// <summary>空请求体 SHA-256 十六进制摘要。</summary>
    public const string EmptyPayloadSha256 = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    /// <summary>不校验请求体哈希时使用的标记。</summary>
    public const string UnsignedPayload = "UNSIGNED-PAYLOAD";

    private const string ServiceName = "s3";
    private const string Algorithm = "AWS4-HMAC-SHA256";

    /// <summary>按 AWS SigV4 规范进行 URI 百分号编码。</summary>
    public static string AwsUriEncode(string value, bool encodeSlash = true)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;

        var bytes = Encoding.UTF8.GetBytes(value);
        var sb = new StringBuilder(bytes.Length * 2);
        foreach (var b in bytes)
        {
            if ((b >= 'A' && b <= 'Z') ||
                (b >= 'a' && b <= 'z') ||
                (b >= '0' && b <= '9') ||
                b == '-' || b == '_' || b == '.' || b == '~' ||
                (!encodeSlash && b == '/'))
            {
                sb.Append((char)b);
            }
            else
            {
                sb.Append('%');
                sb.Append(b.ToString("X2", CultureInfo.InvariantCulture));
            }
        }
        return sb.ToString();
    }

    /// <summary>计算字节切片的 SHA-256 小写十六进制摘要。</summary>
    public static string ComputeSha256Hex(ReadOnlySpan<byte> data)
        => CompatHelper.ToLowerHex(CompatHelper.Sha256HashData(data));

    /// <summary>对请求头字典写入 SigV4 必需头及 Authorization 签名头。</summary>
    public static void SignHeaders(
        IDictionary<string, string> headers,
        string httpMethod,
        string canonicalUri,
        IReadOnlyList<(string Key, string Value)>? queryParams,
        string host,
        string payloadHash,
        S3ClientOptions options,
        DateTimeOffset? utcNow = null)
    {
        var now = (utcNow ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var amzDate = now.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var dateStamp = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

        headers["Host"] = host;
        headers["x-amz-date"] = amzDate;
        headers["x-amz-content-sha256"] = payloadHash;
        if (!string.IsNullOrEmpty(options.SessionToken))
        {
            headers["x-amz-security-token"] = options.SessionToken!;
        }

        var sortedHeaders = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var kv in headers)
        {
            var lowerKey = kv.Key.ToLowerInvariant();
            if (lowerKey is "authorization" or "user-agent" or "connection" or "content-length")
            {
                continue;
            }
            if (!sortedHeaders.TryGetValue(lowerKey, out var values))
            {
                values = new List<string>(1);
                sortedHeaders[lowerKey] = values;
            }
            values.Add(CollapseWhitespace(kv.Value));
        }

        var canonicalHeadersSb = new StringBuilder();
        var signedHeadersSb = new StringBuilder();
        var first = true;
        foreach (var kv in sortedHeaders)
        {
            canonicalHeadersSb.Append(kv.Key).Append(':').Append(string.Join(",", kv.Value)).Append('\n');
            if (!first) signedHeadersSb.Append(';');
            first = false;
            signedHeadersSb.Append(kv.Key);
        }

        var signedHeaders = signedHeadersSb.ToString();
        var canonicalQuery = BuildCanonicalQueryString(queryParams);
        var canonicalRequest = $"{httpMethod.ToUpperInvariant()}\n{canonicalUri}\n{canonicalQuery}\n{canonicalHeadersSb}\n{signedHeaders}\n{payloadHash}";

        var credentialScope = $"{dateStamp}/{options.Region}/{ServiceName}/aws4_request";
        var hashedCanonicalRequest = ComputeSha256Hex(Encoding.UTF8.GetBytes(canonicalRequest));
        var stringToSign = $"{Algorithm}\n{amzDate}\n{credentialScope}\n{hashedCanonicalRequest}";

        var signingKey = DeriveSigningKey(options.SecretKey, dateStamp, options.Region, ServiceName);
        var signature = ComputeHmacSha256Hex(signingKey, stringToSign);

        headers["Authorization"] =
            $"{Algorithm} Credential={options.AccessKey}/{credentialScope}, SignedHeaders={signedHeaders}, Signature={signature}";
    }

    /// <summary>生成 AWS Signature Version 4 预签名 URL（支持 GET、PUT、HEAD、DELETE）。</summary>
    public static Uri CreatePresignedUrl(
        string httpMethod,
        string bucket,
        string key,
        TimeSpan expires,
        S3ClientOptions options,
        IReadOnlyDictionary<string, string>? extraQueryParams = null,
        DateTimeOffset? utcNow = null)
    {
        var expiresSeconds = (long)CompatHelper.Clamp(expires.TotalSeconds, 1, 604800);
        var now = (utcNow ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var amzDate = now.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var dateStamp = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var credentialScope = $"{dateStamp}/{options.Region}/{ServiceName}/aws4_request";

        var (host, canonicalUri) = ResolveEndpointHostAndUri(options, bucket, key);

        var queryList = new List<(string Key, string Value)>
        {
            ("X-Amz-Algorithm", Algorithm),
            ("X-Amz-Credential", $"{options.AccessKey}/{credentialScope}"),
            ("X-Amz-Date", amzDate),
            ("X-Amz-Expires", expiresSeconds.ToString(CultureInfo.InvariantCulture)),
            ("X-Amz-SignedHeaders", "host")
        };

        if (!string.IsNullOrEmpty(options.SessionToken))
        {
            queryList.Add(("X-Amz-Security-Token", options.SessionToken!));
        }

        if (extraQueryParams is not null)
        {
            foreach (var kv in extraQueryParams)
            {
                queryList.Add((kv.Key, kv.Value));
            }
        }

        var canonicalQuery = BuildCanonicalQueryString(queryList);
        var canonicalHeaders = $"host:{host}\n";
        var canonicalRequest = $"{httpMethod.ToUpperInvariant()}\n{canonicalUri}\n{canonicalQuery}\n{canonicalHeaders}\nhost\n{UnsignedPayload}";
        var hashedCanonicalRequest = ComputeSha256Hex(Encoding.UTF8.GetBytes(canonicalRequest));
        var stringToSign = $"{Algorithm}\n{amzDate}\n{credentialScope}\n{hashedCanonicalRequest}";

        var signingKey = DeriveSigningKey(options.SecretKey, dateStamp, options.Region, ServiceName);
        var signature = ComputeHmacSha256Hex(signingKey, stringToSign);

        var fullUrl = $"{options.Endpoint.Scheme}://{host}{canonicalUri}?{canonicalQuery}&X-Amz-Signature={signature}";
        return new Uri(fullUrl, UriKind.Absolute);
    }

    /// <summary>根据 Path-Style 或 Virtual-Hosted Style 解析请求 Host 头与规范 URI。</summary>
    public static (string Host, string CanonicalUri) ResolveEndpointHostAndUri(S3ClientOptions options, string? bucket, string? key)
    {
        var ep = options.Endpoint;
        var baseHost = ep.IsDefaultPort ? ep.Host : $"{ep.Host}:{ep.Port}";

        if (string.IsNullOrEmpty(bucket))
        {
            return (baseHost, "/");
        }

        var encodedKey = string.IsNullOrEmpty(key) ? string.Empty : AwsUriEncode(key!.TrimStart('/'), encodeSlash: false);

        if (options.UsePathStyle)
        {
            var encodedBucket = AwsUriEncode(bucket!, encodeSlash: true);
            var uri = string.IsNullOrEmpty(encodedKey) ? $"/{encodedBucket}" : $"/{encodedBucket}/{encodedKey}";
            return (baseHost, uri);
        }
        else
        {
            var virtualHost = ep.IsDefaultPort ? $"{bucket}.{ep.Host}" : $"{bucket}.{ep.Host}:{ep.Port}";
            var uri = string.IsNullOrEmpty(encodedKey) ? "/" : $"/{encodedKey}";
            return (virtualHost, uri);
        }
    }

    /// <summary>按 SigV4 规范构造排序后的规范查询字符串。</summary>
    public static string BuildCanonicalQueryString(IReadOnlyList<(string Key, string Value)>? queryParams)
    {
        if (queryParams is null || queryParams.Count == 0) return string.Empty;

        var encoded = new List<(string Key, string Value)>(queryParams.Count);
        foreach (var (k, v) in queryParams)
        {
            encoded.Add((AwsUriEncode(k, encodeSlash: true), AwsUriEncode(v ?? string.Empty, encodeSlash: true)));
        }

        encoded.Sort(static (a, b) =>
        {
            var cmp = string.CompareOrdinal(a.Key, b.Key);
            return cmp != 0 ? cmp : string.CompareOrdinal(a.Value, b.Value);
        });

        var sb = new StringBuilder();
        for (var i = 0; i < encoded.Count; i++)
        {
            if (i > 0) sb.Append('&');
            sb.Append(encoded[i].Key).Append('=').Append(encoded[i].Value);
        }
        return sb.ToString();
    }

    private static byte[] DeriveSigningKey(string secretKey, string dateStamp, string region, string service)
    {
        var kSecret = Encoding.UTF8.GetBytes("AWS4" + secretKey);
        var kDate = HmacSha256(kSecret, dateStamp);
        var kRegion = HmacSha256(kDate, region);
        var kService = HmacSha256(kRegion, service);
        return HmacSha256(kService, "aws4_request");
    }

    private static byte[] HmacSha256(byte[] key, string data)
    {
        using var hmac = new HMACSHA256(key);
        return hmac.ComputeHash(Encoding.UTF8.GetBytes(data));
    }

    private static string ComputeHmacSha256Hex(byte[] key, string data)
        => CompatHelper.ToLowerHex(HmacSha256(key, data));

    private static string CollapseWhitespace(string input)
    {
        var trimmed = input.Trim();
        if (trimmed.Length == 0) return string.Empty;

        var sb = new StringBuilder(trimmed.Length);
        var prevSpace = false;
        foreach (var ch in trimmed)
        {
            if (ch == ' ' || ch == '\t')
            {
                if (!prevSpace) { sb.Append(' '); prevSpace = true; }
            }
            else
            {
                sb.Append(ch);
                prevSpace = false;
            }
        }
        return sb.ToString();
    }
}
