using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using S3Sharp.Client;
using S3Sharp.Exceptions;
using S3Sharp.Internal;
using S3Sharp.Models;

namespace S3Sharp.Transfer;

/// <summary>
/// 高级大文件传输管理器：支持自动选择普通/分片上传、多线程并行分片上传与 Range 下载、断点续传检查点、变更检测与进度通知。
/// </summary>
public sealed class S3TransferManager
{
    private readonly S3Client m_client;

    /// <summary>初始化 <see cref="S3TransferManager"/> 实例。</summary>
    public S3TransferManager(S3Client client)
    {
        m_client = client ?? throw new ArgumentNullException(nameof(client));
    }

    /// <summary>上传本地文件：自动选择普通上传或多线程并行分片上传，支持持久化检查点断点续传与源文件变更检测。</summary>
    public async Task<string?> UploadFileAsync(
        string bucket,
        string key,
        string filePath,
        string contentType = "application/octet-stream",
        IReadOnlyDictionary<string, string>? userMetadata = null,
        IReadOnlyDictionary<string, string>? tags = null,
        IProgress<S3TransferProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(filePath)) throw new FileNotFoundException("Source file not found.", filePath);

        var fi = new FileInfo(filePath);
        var fileSize = fi.Length;
        var opts = m_client.Options;

        if (fileSize < opts.MultipartThresholdBytes)
        {
            long sent = 0;
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var res = await m_client.PutObjectAsync(
                bucket, key, fs, fileSize, contentType, userMetadata, tags,
                onBytesWritten: delta => progress?.Report(new S3TransferProgress(Interlocked.Add(ref sent, delta), fileSize)),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            progress?.Report(new S3TransferProgress(fileSize, fileSize));
            return res.ETag;
        }

        var partSize = Math.Max(64 * 1024L, opts.DefaultPartSizeBytes);
        var partCount = (int)Math.Ceiling((double)fileSize / partSize);
        var ckptKey = ComputeCheckpointKey("up", bucket, key, fi.FullName);

        var checkpoint = await TryLoadUploadCheckpointAsync(ckptKey, cancellationToken).ConfigureAwait(false);
        string uploadId;
        var completedParts = new ConcurrentDictionary<int, string>();

        if (checkpoint is not null &&
            checkpoint.FileSize == fileSize &&
            checkpoint.FileLastWriteUtcTicks == fi.LastWriteTimeUtc.Ticks &&
            checkpoint.PartSize == partSize)
        {
            uploadId = checkpoint.UploadId;
            foreach (var kv in checkpoint.CompletedParts) completedParts[kv.Key] = kv.Value;
        }
        else
        {
            if (checkpoint is not null && checkpoint.FileLastWriteUtcTicks != fi.LastWriteTimeUtc.Ticks)
            {
                try { await m_client.AbortMultipartUploadAsync(bucket, key, checkpoint.UploadId, cancellationToken).ConfigureAwait(false); } catch { }
                DeleteCheckpoint(ckptKey);
            }

            uploadId = await m_client.CreateMultipartUploadAsync(bucket, key, contentType, userMetadata, tags, cancellationToken).ConfigureAwait(false);
            checkpoint = new S3UploadCheckpoint
            {
                Bucket = bucket,
                Key = key,
                UploadId = uploadId,
                FilePath = fi.FullName,
                FileSize = fileSize,
                FileLastWriteUtcTicks = fi.LastWriteTimeUtc.Ticks,
                PartSize = partSize
            };
            await SaveUploadCheckpointAsync(ckptKey, checkpoint, cancellationToken).ConfigureAwait(false);
        }

        long totalSent = 0;
        foreach (var pn in completedParts.Keys)
            totalSent += Math.Min(partSize, fileSize - (pn - 1) * partSize);
        progress?.Report(new S3TransferProgress(totalSent, fileSize));

        using var sem = new SemaphoreSlim(Math.Max(1, opts.MaxConcurrency), Math.Max(1, opts.MaxConcurrency));
        using var ckptLock = new SemaphoreSlim(1, 1);
        var tasks = new List<Task>(partCount);

        for (var partNum = 1; partNum <= partCount; partNum++)
        {
            if (completedParts.ContainsKey(partNum)) continue;

            var currentPart = partNum;
            var offset = (currentPart - 1) * partSize;
            var length = Math.Min(partSize, fileSize - offset);

            tasks.Add(Task.Run(async () =>
            {
                await sem.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    var curInfo = new FileInfo(filePath);
                    if (curInfo.Length != fileSize || curInfo.LastWriteTimeUtc.Ticks != fi.LastWriteTimeUtc.Ticks)
                        throw new S3SourceModifiedException($"Source file '{filePath}' was modified during multipart upload.");

                    using var partStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
                    partStream.Seek(offset, SeekOrigin.Begin);

                    var partResult = await m_client.UploadPartAsync(
                        bucket, key, uploadId, currentPart, partStream, length,
                        onBytesWritten: delta => progress?.Report(new S3TransferProgress(Interlocked.Add(ref totalSent, delta), fileSize)),
                        cancellationToken: cancellationToken).ConfigureAwait(false);

                    completedParts[currentPart] = partResult.ETag;

                    await ckptLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        checkpoint.CompletedParts[currentPart] = partResult.ETag;
                        await SaveUploadCheckpointAsync(ckptKey, checkpoint, cancellationToken).ConfigureAwait(false);
                    }
                    finally { ckptLock.Release(); }
                }
                finally { sem.Release(); }
            }, cancellationToken));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);

        var orderedParts = completedParts
            .OrderBy(static kv => kv.Key)
            .Select(static kv => new S3CompletedPart(kv.Key, kv.Value))
            .ToArray();

        var completeResult = await m_client.CompleteMultipartUploadAsync(bucket, key, uploadId, orderedParts, cancellationToken).ConfigureAwait(false);
        DeleteCheckpoint(ckptKey);
        progress?.Report(new S3TransferProgress(fileSize, fileSize));
        return completeResult.ETag;
    }

    /// <summary>下载对象到本地文件：支持多线程 Range 并发下载、断点续传检查点、ETag 变更检测与原子落盘。</summary>
    public async Task<S3ObjectMetadata> DownloadFileAsync(
        string bucket,
        string key,
        string destinationPath,
        IProgress<S3TransferProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var fullDest = Path.GetFullPath(destinationPath);
        var parentDir = Path.GetDirectoryName(fullDest);
        if (!string.IsNullOrEmpty(parentDir)) Directory.CreateDirectory(parentDir);

        var head = await m_client.HeadObjectAsync(bucket, key, cancellationToken).ConfigureAwait(false);
        var totalSize = head.ContentLength;
        var opts = m_client.Options;
        var tempPath = fullDest + ".s3tmp";

        if (totalSize <= opts.DefaultPartSizeBytes || opts.MaxConcurrency <= 1)
        {
            long received = 0;
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous))
            {
                await m_client.GetObjectAsync(
                    bucket, key, fs, null, null, head.ETag,
                    onBytesRead: delta => progress?.Report(new S3TransferProgress(Interlocked.Add(ref received, delta), totalSize)),
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            CompatHelper.MoveFileOverwrite(tempPath, fullDest);
            progress?.Report(new S3TransferProgress(totalSize, totalSize));
            return head;
        }

        var chunkSize = Math.Max(64 * 1024L, opts.DefaultPartSizeBytes);
        var chunkCount = (int)Math.Ceiling((double)totalSize / chunkSize);
        var ckptKey = ComputeCheckpointKey("dl", bucket, key, fullDest);

        var checkpoint = await TryLoadDownloadCheckpointAsync(ckptKey, cancellationToken).ConfigureAwait(false);
        var completedSet = new HashSet<int>();

        if (checkpoint is not null &&
            File.Exists(tempPath) &&
            checkpoint.TotalSize == totalSize &&
            string.Equals(checkpoint.ETag, head.ETag, StringComparison.Ordinal) &&
            checkpoint.ChunkSize == chunkSize)
        {
            foreach (var c in checkpoint.CompletedChunks) completedSet.Add(c);
        }
        else
        {
            using (var preAlloc = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite, 4096, FileOptions.Asynchronous))
            {
                preAlloc.SetLength(totalSize);
            }

            checkpoint = new S3DownloadCheckpoint
            {
                Bucket = bucket,
                Key = key,
                ETag = head.ETag,
                TotalSize = totalSize,
                DestinationPath = fullDest,
                ChunkSize = chunkSize
            };
            await SaveDownloadCheckpointAsync(ckptKey, checkpoint, cancellationToken).ConfigureAwait(false);
        }

        long totalReceived = 0;
        foreach (var cIdx in completedSet)
            totalReceived += Math.Min(chunkSize, totalSize - cIdx * chunkSize);
        progress?.Report(new S3TransferProgress(totalReceived, totalSize));

        using var sem = new SemaphoreSlim(Math.Max(1, opts.MaxConcurrency), Math.Max(1, opts.MaxConcurrency));
        using var ckptLock = new SemaphoreSlim(1, 1);
        var tasks = new List<Task>(chunkCount);

        for (var i = 0; i < chunkCount; i++)
        {
            if (completedSet.Contains(i)) continue;

            var chunkIdx = i;
            var start = chunkIdx * chunkSize;
            var end = Math.Min(totalSize - 1, start + chunkSize - 1);

            tasks.Add(Task.Run(async () =>
            {
                await sem.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    using var partFile = new FileStream(tempPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 64 * 1024, FileOptions.Asynchronous);
                    partFile.Seek(start, SeekOrigin.Begin);

                    await m_client.GetObjectAsync(
                        bucket, key, partFile, start, end, head.ETag,
                        onBytesRead: delta => progress?.Report(new S3TransferProgress(Interlocked.Add(ref totalReceived, delta), totalSize)),
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    await partFile.FlushAsync(cancellationToken).ConfigureAwait(false);

                    await ckptLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        checkpoint.CompletedChunks.Add(chunkIdx);
                        await SaveDownloadCheckpointAsync(ckptKey, checkpoint, cancellationToken).ConfigureAwait(false);
                    }
                    finally { ckptLock.Release(); }
                }
                finally { sem.Release(); }
            }, cancellationToken));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);

        CompatHelper.MoveFileOverwrite(tempPath, fullDest);
        DeleteCheckpoint(ckptKey);
        progress?.Report(new S3TransferProgress(totalSize, totalSize));
        return head;
    }

    private string ComputeCheckpointKey(string prefix, string bucket, string key, string localPath)
    {
        var raw = $"{prefix}|{m_client.Options.Endpoint.AbsoluteUri}|{bucket}|{key}|{localPath}";
        return CompatHelper.ToLowerHex(CompatHelper.Sha256HashData(Encoding.UTF8.GetBytes(raw)));
    }

    private string? GetCheckpointPath(string ckptKey)
    {
        var dir = m_client.Options.CheckpointDirectory;
        if (string.IsNullOrWhiteSpace(dir)) return null;
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, ckptKey + ".s3ckpt.json");
    }

    private async Task<S3UploadCheckpoint?> TryLoadUploadCheckpointAsync(string ckptKey, CancellationToken ct)
    {
        var path = GetCheckpointPath(ckptKey);
        if (path is null || !File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize(await CompatHelper.ReadAllBytesAsync(path, ct).ConfigureAwait(false), S3JsonContext.Default.S3UploadCheckpoint); }
        catch { return null; }
    }

    private async Task SaveUploadCheckpointAsync(string ckptKey, S3UploadCheckpoint ckpt, CancellationToken ct)
    {
        var path = GetCheckpointPath(ckptKey);
        if (path is null) return;
        var tmp = path + ".tmp";
        await CompatHelper.WriteAllBytesAsync(tmp, JsonSerializer.SerializeToUtf8Bytes(ckpt, S3JsonContext.Default.S3UploadCheckpoint), ct).ConfigureAwait(false);
        CompatHelper.MoveFileOverwrite(tmp, path);
    }

    private async Task<S3DownloadCheckpoint?> TryLoadDownloadCheckpointAsync(string ckptKey, CancellationToken ct)
    {
        var path = GetCheckpointPath(ckptKey);
        if (path is null || !File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize(await CompatHelper.ReadAllBytesAsync(path, ct).ConfigureAwait(false), S3JsonContext.Default.S3DownloadCheckpoint); }
        catch { return null; }
    }

    private async Task SaveDownloadCheckpointAsync(string ckptKey, S3DownloadCheckpoint ckpt, CancellationToken ct)
    {
        var path = GetCheckpointPath(ckptKey);
        if (path is null) return;
        var tmp = path + ".tmp";
        await CompatHelper.WriteAllBytesAsync(tmp, JsonSerializer.SerializeToUtf8Bytes(ckpt, S3JsonContext.Default.S3DownloadCheckpoint), ct).ConfigureAwait(false);
        CompatHelper.MoveFileOverwrite(tmp, path);
    }

    private void DeleteCheckpoint(string ckptKey)
    {
        var path = GetCheckpointPath(ckptKey);
        if (path is not null && File.Exists(path))
        {
            try { File.Delete(path); } catch { }
        }
    }
}
