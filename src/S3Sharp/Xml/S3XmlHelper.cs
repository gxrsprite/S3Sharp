using System.Globalization;
using System.Text;
using System.Xml;
using S3Sharp.Models;

namespace S3Sharp.Xml;

/// <summary>基于 <see cref="XmlReader"/> 与 <see cref="XmlWriter"/> 的 NativeAOT 兼容 S3 XML 解析与构造工具。</summary>
public static class S3XmlHelper
{
    private const string S3Namespace = "http://s3.amazonaws.com/doc/2006-03-01/";

    private static XmlReader CreateReader(ReadOnlyMemory<byte> xmlBytes)
    {
        var stream = new MemoryStream(xmlBytes.ToArray(), writable: false);
        return XmlReader.Create(stream, new XmlReaderSettings
        {
            IgnoreWhitespace = true,
            IgnoreComments = true,
            DtdProcessing = DtdProcessing.Prohibit
        });
    }

    private static string ReadText(XmlReader reader, out bool advance)
    {
        advance = false;
        return reader.ReadElementContentAsString();
    }

    /// <summary>解析 S3 错误响应 XML。</summary>
    public static S3ErrorResponse? ParseError(ReadOnlyMemory<byte> xmlBytes)
    {
        if (xmlBytes.IsEmpty) return null;
        try
        {
            using var reader = CreateReader(xmlBytes);
            var err = new S3ErrorResponse();
            var found = false;
            var advance = true;
            while (!advance || reader.Read())
            {
                advance = true;
                if (reader.NodeType == XmlNodeType.Element)
                {
                    switch (reader.LocalName)
                    {
                        case "Code": err.Code = ReadText(reader, out advance); found = true; break;
                        case "Message": err.Message = ReadText(reader, out advance); found = true; break;
                        case "Resource": err.Resource = ReadText(reader, out advance); break;
                        case "RequestId": err.RequestId = ReadText(reader, out advance); break;
                        case "HostId": err.HostId = ReadText(reader, out advance); break;
                    }
                }
            }
            return found ? err : null;
        }
        catch { return null; }
    }

    /// <summary>解析 ListBuckets 响应 XML。</summary>
    public static List<S3BucketInfo> ParseListBuckets(ReadOnlyMemory<byte> xmlBytes)
    {
        var result = new List<S3BucketInfo>();
        if (xmlBytes.IsEmpty) return result;
        using var reader = CreateReader(xmlBytes);
        S3BucketInfo? current = null;
        var advance = true;
        while (!advance || reader.Read())
        {
            advance = true;
            if (reader.NodeType == XmlNodeType.Element)
            {
                switch (reader.LocalName)
                {
                    case "Bucket": current = new S3BucketInfo(); break;
                    case "Name" when current is not null: current.Name = ReadText(reader, out advance); break;
                    case "CreationDate" when current is not null:
                        if (DateTimeOffset.TryParse(ReadText(reader, out advance), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
                            current.CreationDate = dt;
                        break;
                }
            }
            else if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "Bucket" && current is not null)
            {
                result.Add(current);
                current = null;
            }
        }
        return result;
    }

    /// <summary>解析 GetBucketLocation 响应 XML。</summary>
    public static string ParseBucketLocation(ReadOnlyMemory<byte> xmlBytes)
    {
        if (xmlBytes.IsEmpty) return "us-east-1";
        using var reader = CreateReader(xmlBytes);
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "LocationConstraint")
            {
                var loc = reader.ReadElementContentAsString().Trim();
                return string.IsNullOrEmpty(loc) ? "us-east-1" : loc;
            }
        }
        return "us-east-1";
    }

    /// <summary>解析 ListObjectsV2 响应 XML。</summary>
    public static ListObjectsV2Result ParseListObjectsV2(ReadOnlyMemory<byte> xmlBytes)
    {
        var result = new ListObjectsV2Result();
        if (xmlBytes.IsEmpty) return result;
        using var reader = CreateReader(xmlBytes);
        S3ObjectSummary? currentObj = null;
        var inCommonPrefixes = false;
        var advance = true;

        while (!advance || reader.Read())
        {
            advance = true;
            if (reader.NodeType == XmlNodeType.Element)
            {
                switch (reader.LocalName)
                {
                    case "Name" when currentObj is null: result.Name = ReadText(reader, out advance); break;
                    case "Prefix" when !inCommonPrefixes && currentObj is null: result.Prefix = ReadText(reader, out advance); break;
                    case "Prefix" when inCommonPrefixes: result.CommonPrefixes.Add(ReadText(reader, out advance)); break;
                    case "KeyCount":
                        if (int.TryParse(ReadText(reader, out advance), NumberStyles.Integer, CultureInfo.InvariantCulture, out var kc))
                            result.KeyCount = kc;
                        break;
                    case "IsTruncated":
                        result.IsTruncated = string.Equals(ReadText(reader, out advance), "true", StringComparison.OrdinalIgnoreCase);
                        break;
                    case "NextContinuationToken": result.NextContinuationToken = ReadText(reader, out advance); break;
                    case "Contents": currentObj = new S3ObjectSummary(); break;
                    case "Key" when currentObj is not null: currentObj.Key = ReadText(reader, out advance); break;
                    case "LastModified" when currentObj is not null:
                        if (DateTimeOffset.TryParse(ReadText(reader, out advance), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var lm))
                            currentObj.LastModified = lm;
                        break;
                    case "ETag" when currentObj is not null: currentObj.ETag = ReadText(reader, out advance).Trim('"'); break;
                    case "Size" when currentObj is not null:
                        if (long.TryParse(ReadText(reader, out advance), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sz))
                            currentObj.Size = sz;
                        break;
                    case "StorageClass" when currentObj is not null: currentObj.StorageClass = ReadText(reader, out advance); break;
                    case "CommonPrefixes": inCommonPrefixes = true; break;
                }
            }
            else if (reader.NodeType == XmlNodeType.EndElement)
            {
                if (reader.LocalName == "Contents" && currentObj is not null) { result.Contents.Add(currentObj); currentObj = null; }
                else if (reader.LocalName == "CommonPrefixes") inCommonPrefixes = false;
            }
        }
        return result;
    }

    /// <summary>解析 CopyObject / UploadPartCopy 响应 XML。</summary>
    public static CopyObjectResult ParseCopyObjectResult(ReadOnlyMemory<byte> xmlBytes)
    {
        var result = new CopyObjectResult();
        if (xmlBytes.IsEmpty) return result;
        using var reader = CreateReader(xmlBytes);
        var advance = true;
        while (!advance || reader.Read())
        {
            advance = true;
            if (reader.NodeType == XmlNodeType.Element)
            {
                switch (reader.LocalName)
                {
                    case "ETag": result.ETag = ReadText(reader, out advance).Trim('"'); break;
                    case "LastModified":
                        if (DateTimeOffset.TryParse(ReadText(reader, out advance), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
                            result.LastModified = dt;
                        break;
                }
            }
        }
        return result;
    }

    /// <summary>解析 DeleteObjects 批量删除响应 XML。</summary>
    public static DeleteObjectsResult ParseDeleteObjectsResult(ReadOnlyMemory<byte> xmlBytes)
    {
        var result = new DeleteObjectsResult();
        if (xmlBytes.IsEmpty) return result;
        using var reader = CreateReader(xmlBytes);
        var inDeleted = false;
        var inError = false;
        string? errKey = null, errCode = null, errMsg = null;
        var advance = true;

        while (!advance || reader.Read())
        {
            advance = true;
            if (reader.NodeType == XmlNodeType.Element)
            {
                switch (reader.LocalName)
                {
                    case "Deleted": inDeleted = true; break;
                    case "Error": inError = true; errKey = errCode = errMsg = null; break;
                    case "Key" when inDeleted: result.DeletedKeys.Add(ReadText(reader, out advance)); break;
                    case "Key" when inError: errKey = ReadText(reader, out advance); break;
                    case "Code" when inError: errCode = ReadText(reader, out advance); break;
                    case "Message" when inError: errMsg = ReadText(reader, out advance); break;
                }
            }
            else if (reader.NodeType == XmlNodeType.EndElement)
            {
                if (reader.LocalName == "Deleted") inDeleted = false;
                else if (reader.LocalName == "Error")
                {
                    inError = false;
                    result.Errors.Add((errKey ?? string.Empty, errCode ?? string.Empty, errMsg ?? string.Empty));
                }
            }
        }
        return result;
    }

    /// <summary>解析 GetObjectTagging 响应 XML。</summary>
    public static Dictionary<string, string> ParseTagging(ReadOnlyMemory<byte> xmlBytes)
    {
        var tags = new Dictionary<string, string>(StringComparer.Ordinal);
        if (xmlBytes.IsEmpty) return tags;
        using var reader = CreateReader(xmlBytes);
        string? curKey = null, curVal = null;
        var advance = true;
        while (!advance || reader.Read())
        {
            advance = true;
            if (reader.NodeType == XmlNodeType.Element)
            {
                switch (reader.LocalName)
                {
                    case "Tag": curKey = curVal = null; break;
                    case "Key": curKey = ReadText(reader, out advance); break;
                    case "Value": curVal = ReadText(reader, out advance); break;
                }
            }
            else if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "Tag" && curKey is not null)
            {
                tags[curKey] = curVal ?? string.Empty;
            }
        }
        return tags;
    }

    /// <summary>解析 CreateMultipartUpload 响应 XML 中的 UploadId。</summary>
    public static string ParseInitiateMultipartUpload(ReadOnlyMemory<byte> xmlBytes)
    {
        using var reader = CreateReader(xmlBytes);
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "UploadId")
                return reader.ReadElementContentAsString();
        }
        throw new InvalidDataException("InitiateMultipartUploadResult missing UploadId element.");
    }

    /// <summary>解析 CompleteMultipartUpload 响应 XML。</summary>
    public static CompleteMultipartUploadResult ParseCompleteMultipartUpload(ReadOnlyMemory<byte> xmlBytes)
    {
        var result = new CompleteMultipartUploadResult();
        using var reader = CreateReader(xmlBytes);
        if (reader.MoveToContent() == XmlNodeType.Element && reader.LocalName == "Error")
        {
            var error = ParseError(xmlBytes);
            throw new Exceptions.S3Exception(error?.Message ?? "Multipart completion failed.",
                200, error?.Code, error?.RequestId);
        }
        if (reader.LocalName != "CompleteMultipartUploadResult")
            throw new InvalidDataException("Invalid multipart completion document.");
        var advance = true;
        while (!advance || reader.Read())
        {
            advance = true;
            if (reader.NodeType == XmlNodeType.Element)
            {
                switch (reader.LocalName)
                {
                    case "Location": result.Location = ReadText(reader, out advance); break;
                    case "Bucket": result.Bucket = ReadText(reader, out advance); break;
                    case "Key": result.Key = ReadText(reader, out advance); break;
                    case "ETag": result.ETag = ReadText(reader, out advance).Trim('"'); break;
                }
            }
        }
        if (string.IsNullOrWhiteSpace(result.ETag))
            throw new InvalidDataException("Multipart completion is missing the ETag.");
        return result;
    }

    /// <summary>解析 ListParts 响应 XML。</summary>
    public static ListPartsResult ParseListParts(ReadOnlyMemory<byte> xmlBytes)
    {
        var result = new ListPartsResult();
        if (xmlBytes.IsEmpty) return result;
        using var reader = CreateReader(xmlBytes);
        S3PartInfo? current = null;
        var advance = true;
        while (!advance || reader.Read())
        {
            advance = true;
            if (reader.NodeType == XmlNodeType.Element)
            {
                switch (reader.LocalName)
                {
                    case "Bucket": result.Bucket = ReadText(reader, out advance); break;
                    case "Key": result.Key = ReadText(reader, out advance); break;
                    case "UploadId": result.UploadId = ReadText(reader, out advance); break;
                    case "IsTruncated": result.IsTruncated = string.Equals(ReadText(reader, out advance), "true", StringComparison.OrdinalIgnoreCase); break;
                    case "NextPartNumberMarker":
                        if (int.TryParse(ReadText(reader, out advance), NumberStyles.Integer, CultureInfo.InvariantCulture, out var npm))
                            result.NextPartNumberMarker = npm;
                        break;
                    case "Part": current = new S3PartInfo(); break;
                    case "PartNumber" when current is not null:
                        if (int.TryParse(ReadText(reader, out advance), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pn))
                            current.PartNumber = pn;
                        break;
                    case "ETag" when current is not null: current.ETag = ReadText(reader, out advance).Trim('"'); break;
                    case "Size" when current is not null:
                        if (long.TryParse(ReadText(reader, out advance), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sz))
                            current.Size = sz;
                        break;
                    case "LastModified" when current is not null:
                        if (DateTimeOffset.TryParse(ReadText(reader, out advance), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
                            current.LastModified = dt;
                        break;
                }
            }
            else if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "Part" && current is not null)
            {
                result.Parts.Add(current);
                current = null;
            }
        }
        return result;
    }

    /// <summary>解析 ListMultipartUploads 响应 XML。</summary>
    public static ListMultipartUploadsResult ParseListMultipartUploads(ReadOnlyMemory<byte> xmlBytes)
    {
        var result = new ListMultipartUploadsResult();
        if (xmlBytes.IsEmpty) return result;
        using var reader = CreateReader(xmlBytes);
        S3MultipartUploadInfo? current = null;
        var advance = true;
        while (!advance || reader.Read())
        {
            advance = true;
            if (reader.NodeType == XmlNodeType.Element)
            {
                switch (reader.LocalName)
                {
                    case "Bucket": result.Bucket = ReadText(reader, out advance); break;
                    case "IsTruncated": result.IsTruncated = string.Equals(ReadText(reader, out advance), "true", StringComparison.OrdinalIgnoreCase); break;
                    case "Upload": current = new S3MultipartUploadInfo(); break;
                    case "Key" when current is not null: current.Key = ReadText(reader, out advance); break;
                    case "UploadId" when current is not null: current.UploadId = ReadText(reader, out advance); break;
                    case "Initiated" when current is not null:
                        if (DateTimeOffset.TryParse(ReadText(reader, out advance), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
                            current.Initiated = dt;
                        break;
                }
            }
            else if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "Upload" && current is not null)
            {
                result.Uploads.Add(current);
                current = null;
            }
        }
        return result;
    }

    /// <summary>构造 CreateBucketConfiguration XML。</summary>
    public static byte[] BuildCreateBucketConfiguration(string region) => BuildXmlBytes(w =>
    {
        w.WriteStartElement("CreateBucketConfiguration", S3Namespace);
        w.WriteElementString("LocationConstraint", region);
        w.WriteEndElement();
    });

    /// <summary>构造 DeleteObjects 请求 XML。</summary>
    public static byte[] BuildDeleteObjectsXml(IEnumerable<string> keys, bool quiet = false) => BuildXmlBytes(w =>
    {
        w.WriteStartElement("Delete", S3Namespace);
        if (quiet) w.WriteElementString("Quiet", "true");
        foreach (var key in keys)
        {
            w.WriteStartElement("Object");
            w.WriteElementString("Key", key);
            w.WriteEndElement();
        }
        w.WriteEndElement();
    });

    /// <summary>构造 PutObjectTagging 请求 XML。</summary>
    public static byte[] BuildTaggingXml(IReadOnlyDictionary<string, string> tags) => BuildXmlBytes(w =>
    {
        w.WriteStartElement("Tagging", S3Namespace);
        w.WriteStartElement("TagSet");
        foreach (var kv in tags)
        {
            w.WriteStartElement("Tag");
            w.WriteElementString("Key", kv.Key);
            w.WriteElementString("Value", kv.Value);
            w.WriteEndElement();
        }
        w.WriteEndElement();
        w.WriteEndElement();
    });

    /// <summary>构造 CompleteMultipartUpload 请求 XML。</summary>
    public static byte[] BuildCompleteMultipartUploadXml(IEnumerable<S3CompletedPart> parts) => BuildXmlBytes(w =>
    {
        w.WriteStartElement("CompleteMultipartUpload", S3Namespace);
        foreach (var part in parts.OrderBy(static p => p.PartNumber))
        {
            w.WriteStartElement("Part");
            w.WriteElementString("PartNumber", part.PartNumber.ToString(CultureInfo.InvariantCulture));
            var etag = part.ETag.StartsWith("\"", StringComparison.Ordinal) ? part.ETag : $"\"{part.ETag}\"";
            w.WriteElementString("ETag", etag);
            w.WriteEndElement();
        }
        w.WriteEndElement();
    });

    private static byte[] BuildXmlBytes(Action<XmlWriter> writeAction)
    {
        using var ms = new MemoryStream();
        using (var writer = XmlWriter.Create(ms, new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            OmitXmlDeclaration = false,
            Indent = false
        }))
        {
            writeAction(writer);
        }
        return ms.ToArray();
    }
}
