using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace JeekTools.Sync;

/// <summary>
/// Manages resumable chunked uploads for large files (such as 4K videos or lossless music albums).
/// Temporary partial files are hidden and prefixed with <c>.jeek-sync-up-</c> so both our watcher
/// and Syncthing ignore them until atomically committed.
/// </summary>
public sealed class SyncUploadStore
{
    private sealed class PartialUploadMeta
    {
        public string UploadId { get; set; } = "";
        public string DeviceId { get; set; } = "";
        public string RelativePath { get; set; } = "";
        public long TotalSize { get; set; }
        public long? LastModifiedMs { get; set; }
        public DateTimeOffset UpdatedAtUtc { get; set; }
    }

    private sealed class RefCountedLock
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int RefCount;
    }

    private readonly SyncDirectoryOptions _options;
    private readonly Lock _locksGuard = new();
    private readonly Dictionary<string, RefCountedLock> _sessionLocks = new(StringComparer.OrdinalIgnoreCase);

    public SyncUploadStore(SyncDirectoryOptions options)
    {
        _options = options;
    }

    public static string ComputeUploadId(string deviceId, string validatedRelativePath)
    {
        var key = $"{deviceId}|{validatedRelativePath.ToLowerInvariant()}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..24];
    }

    private RefCountedLock AcquireSessionLock(string key)
    {
        lock (_locksGuard)
        {
            if (!_sessionLocks.TryGetValue(key, out var entry))
            {
                entry = new RefCountedLock();
                _sessionLocks[key] = entry;
            }
            entry.RefCount++;
            return entry;
        }
    }

    private void ReleaseSessionLock(string key, RefCountedLock entry)
    {
        var shouldDispose = false;
        lock (_locksGuard)
        {
            entry.RefCount--;
            if (entry.RefCount <= 0)
            {
                _sessionLocks.Remove(key);
                shouldDispose = true;
            }
        }
        if (shouldDispose)
            entry.Semaphore.Dispose();
    }

    /// <summary>Queries how many contiguous bytes have already been uploaded for a resumable session.</summary>
    public SyncUploadOffsetResult GetUploadOffset(
        string directory,
        string deviceId,
        string validatedRelativePath,
        long totalSize,
        long? lastModifiedMs)
    {
        var uploadId = ComputeUploadId(deviceId, validatedRelativePath);
        var (tmpPath, metaPath) = GetTempPaths(directory, uploadId);
        PruneStaleUploads(directory);

        if (!File.Exists(tmpPath) || !File.Exists(metaPath))
            return new SyncUploadOffsetResult(uploadId, 0, totalSize, Exists: false);

        try
        {
            var meta = ReadMeta(metaPath);
            if (meta is null
                || !string.Equals(meta.RelativePath, validatedRelativePath, StringComparison.OrdinalIgnoreCase)
                || meta.TotalSize != totalSize
                || !TimestampMatches(meta.LastModifiedMs, lastModifiedMs, _options.TimestampToleranceMs))
            {
                return new SyncUploadOffsetResult(uploadId, 0, totalSize, Exists: false);
            }

            var length = new FileInfo(tmpPath).Length;
            if (length < 0 || length > totalSize)
                return new SyncUploadOffsetResult(uploadId, 0, totalSize, Exists: false);

            return new SyncUploadOffsetResult(uploadId, length, totalSize, Exists: true);
        }
        catch
        {
            return new SyncUploadOffsetResult(uploadId, 0, totalSize, Exists: false);
        }
    }

    /// <summary>
    /// Writes one chunk starting at <paramref name="offset"/>. When the written length reaches
    /// <paramref name="totalSize"/>, invokes <paramref name="commitAsync"/> with the completed temp
    /// file path to atomically move it into place.
    /// </summary>
    public async Task<SyncUploadChunkResult> AppendChunkAsync(
        string directory,
        string deviceId,
        string validatedRelativePath,
        long offset,
        long totalSize,
        long? lastModifiedMs,
        Stream chunkStream,
        Func<string, long, CancellationToken, Task<SyncUploadCommitResult>> commitAsync,
        CancellationToken cancellationToken)
    {
        if (totalSize <= 0)
            throw new ArgumentException("上传文件大小必须大于 0。", nameof(totalSize));
        if (totalSize > _options.MaxUploadBytes)
            throw new SyncPayloadTooLargeException($"文件大小超过上限（{_options.MaxUploadBytes / (1024 * 1024)} MB）。");
        if (offset < 0 || offset > totalSize)
            throw new ArgumentException("无效的上传偏移量。", nameof(offset));

        var uploadId = ComputeUploadId(deviceId, validatedRelativePath);
        var (tmpPath, metaPath) = GetTempPaths(directory, uploadId);
        var lockEntry = AcquireSessionLock(tmpPath);
        var entered = false;
        try
        {
            await lockEntry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            entered = true;
            if (offset == 0)
            {
                DeleteQuietly(tmpPath);
                DeleteQuietly(metaPath);
                WriteMeta(metaPath, new PartialUploadMeta
                {
                    UploadId = uploadId,
                    DeviceId = deviceId,
                    RelativePath = validatedRelativePath,
                    TotalSize = totalSize,
                    LastModifiedMs = lastModifiedMs,
                    UpdatedAtUtc = DateTimeOffset.UtcNow,
                });
            }
            else
            {
                if (!File.Exists(tmpPath) || !File.Exists(metaPath))
                    throw new SyncConflictException("断点续传会话已失效，请重新查询偏移量。");

                var meta = ReadMeta(metaPath);
                if (meta is null
                    || !string.Equals(meta.RelativePath, validatedRelativePath, StringComparison.OrdinalIgnoreCase)
                    || meta.TotalSize != totalSize
                    || !TimestampMatches(meta.LastModifiedMs, lastModifiedMs, _options.TimestampToleranceMs))
                {
                    throw new SyncConflictException("上传文件元信息已变化，请重新开始上传。");
                }

                var currentLen = new FileInfo(tmpPath).Length;
                if (offset > currentLen)
                    throw new SyncConflictException($"偏移量不连续（服务器当前已接收 {currentLen} 字节，请求偏移 {offset}）。");
            }

            long finalLength;
            await using (var output = new FileStream(
                tmpPath,
                offset == 0 ? FileMode.Create : FileMode.OpenOrCreate,
                FileAccess.Write,
                FileShare.None,
                64 * 1024,
                FileOptions.Asynchronous))
            {
                try { File.SetAttributes(tmpPath, FileAttributes.Hidden); }
                catch { /* best effort */ }

                output.Seek(offset, SeekOrigin.Begin);
                var buffer = new byte[64 * 1024];
                long written = 0;
                while (true)
                {
                    var read = await chunkStream.ReadAsync(buffer, cancellationToken);
                    if (read == 0)
                        break;
                    written += read;
                    if (offset + written > totalSize)
                        throw new SyncPayloadTooLargeException("分片数据超出声明的文件总大小。");
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }

                await output.FlushAsync(cancellationToken);
                finalLength = output.Length;
            }

            if (finalLength == totalSize)
            {
                try
                {
                    var committed = await commitAsync(tmpPath, totalSize, cancellationToken);
                    DeleteQuietly(metaPath);
                    return new SyncUploadChunkResult(uploadId, totalSize, totalSize, Completed: true, Committed: committed);
                }
                catch (Exception ex) when (ex is SyncConflictException or InvalidDataException or SyncPayloadTooLargeException)
                {
                    DeleteQuietly(tmpPath);
                    DeleteQuietly(metaPath);
                    throw;
                }
            }

            WriteMeta(metaPath, new PartialUploadMeta
            {
                UploadId = uploadId,
                DeviceId = deviceId,
                RelativePath = validatedRelativePath,
                TotalSize = totalSize,
                LastModifiedMs = lastModifiedMs,
                UpdatedAtUtc = DateTimeOffset.UtcNow,
            });
            return new SyncUploadChunkResult(uploadId, finalLength, totalSize, Completed: false, Committed: null);
        }
        finally
        {
            if (entered)
                lockEntry.Semaphore.Release();
            ReleaseSessionLock(tmpPath, lockEntry);
        }
    }

    public void PruneStaleUploads(string directory)
    {
        if (_options.PartialUploadRetention <= TimeSpan.Zero || !Directory.Exists(directory))
            return;

        var cutoff = DateTime.UtcNow - _options.PartialUploadRetention;
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, ".jeek-sync-up-*"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                        File.Delete(file);
                }
                catch { /* ignore active upload files */ }
            }
        }
        catch { /* best effort */ }
    }

    private static (string TmpPath, string MetaPath) GetTempPaths(string directory, string uploadId) =>
        (Path.Combine(directory, $".jeek-sync-up-{uploadId}.tmp"),
         Path.Combine(directory, $".jeek-sync-up-{uploadId}.meta.json"));

    private static PartialUploadMeta? ReadMeta(string metaPath)
    {
        var obj = JsonNode.Parse(File.ReadAllText(metaPath)) as JsonObject;
        if (obj is null)
            return null;
        return new PartialUploadMeta
        {
            UploadId = obj["uploadId"]?.GetValue<string>() ?? "",
            DeviceId = obj["deviceId"]?.GetValue<string>() ?? "",
            RelativePath = obj["relativePath"]?.GetValue<string>() ?? "",
            TotalSize = obj["totalSize"]?.GetValue<long>() ?? 0,
            LastModifiedMs = obj["lastModifiedMs"] is JsonValue lm ? lm.GetValue<long>() : null,
            UpdatedAtUtc = obj["updatedAtUtc"] is JsonValue u && DateTimeOffset.TryParse(u.GetValue<string>(), out var dto) ? dto : DateTimeOffset.MinValue,
        };
    }

    private static void WriteMeta(string metaPath, PartialUploadMeta meta)
    {
        var obj = new JsonObject
        {
            ["uploadId"] = meta.UploadId,
            ["deviceId"] = meta.DeviceId,
            ["relativePath"] = meta.RelativePath,
            ["totalSize"] = meta.TotalSize,
            ["lastModifiedMs"] = meta.LastModifiedMs,
            ["updatedAtUtc"] = meta.UpdatedAtUtc.ToString("O"),
        };
        var bytes = Encoding.UTF8.GetBytes(obj.ToJsonString());
        using (var fs = new FileStream(metaPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
        {
            fs.SetLength(0);
            fs.Write(bytes);
            fs.Flush();
        }
        try { File.SetAttributes(metaPath, FileAttributes.Hidden); }
        catch { /* best effort */ }
    }

    private static bool TimestampMatches(long? a, long? b, long toleranceMs)
    {
        if (a is null && b is null)
            return true;
        if (a is null || b is null)
            return false;
        return Math.Abs(a.Value - b.Value) <= toleranceMs;
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { /* best effort */ }
    }
}
