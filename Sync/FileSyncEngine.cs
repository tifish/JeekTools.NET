using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekTools.Sync;

/// <summary>
/// Reusable server-side file sync engine shared across applications (e.g. JeekPhoto, JeekMusic).
/// Coordinates watched directories, persistent revision/delta indices, <c>.stfolder</c> safety
/// markers, <c>.stignore</c> rules, single-shot &amp; resumable uploads, fingerprint-verified renames,
/// conflict preservation, and Recycle Bin / <c>.stversions</c> deletions.
/// </summary>
public sealed class FileSyncEngine : IDisposable
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(FileSyncEngine));

    private readonly SyncDirectoryOptions _options;
    private readonly SyncDirectoryPool _pool;
    private readonly SyncUploadStore _uploads;
    private readonly SemaphoreSlim _fileGate = new(1, 1);

    public FileSyncEngine(SyncDirectoryOptions options)
    {
        _options = options;
        _pool = new SyncDirectoryPool(options);
        _uploads = new SyncUploadStore(options);
        _pool.DirectoryChanged += change => DirectoryChanged?.Invoke(change);
    }

    public SyncDirectoryOptions Options => _options;

    /// <summary>Fired whenever FileSystemWatcher or a sync operation changes a watched directory.</summary>
    public event Action<SyncDirectoryChange>? DirectoryChanged;

    public int WatchedDirectoryCount => _pool.WatchedCount;

    public SyncDirectoryWatcher GetOrWatch(string directory) => _pool.GetOrWatch(directory);

    public void EnsureMarkerCreated(string directory)
    {
        if (!Directory.Exists(directory))
            return;
        _pool.GetOrWatch(directory).EnsureMarkerCreated();
    }

    public void PruneUnusedWatchers(IEnumerable<string> activeDirectories) =>
        _pool.PruneUnused(activeDirectories);

    public SyncDirectoryStatus GetDirectoryStatus(string directory)
    {
        if (!Directory.Exists(directory))
            return new SyncDirectoryStatus(false, false, SyncPathGuard.ComputeDirectoryKey(directory), 0, $"同步目录不存在：{directory}");
        return _pool.GetOrWatch(directory).GetStatus();
    }

    public SyncManifestResult GetManifest(string directory, long? sinceRevision = null, bool forceRefresh = false) =>
        _pool.GetOrWatch(directory).GetManifestSince(sinceRevision, forceRefresh);

    /// <summary>Computes (and caches) a fast head+tail content fingerprint for rename detection.</summary>
    public string? GetFingerprint(string directory, string relativePath)
    {
        var watcher = _pool.GetOrWatch(directory);
        watcher.EnsureAccessible();
        var validPath = ValidateAllowedPath(watcher, relativePath);
        var fullPath = SyncPathGuard.ResolveInsideRoot(directory, validPath);
        if (!File.Exists(fullPath))
            return null;

        var info = new FileInfo(fullPath);
        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.Length <= 0)
            return null;

        var mtimeMs = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var fp = SyncFingerprint.Compute(fullPath);
        watcher.CacheFingerprint(validPath, info.Length, mtimeMs, fp);
        return fp;
    }

    /// <summary>Single-shot streaming upload (best for small/medium files).</summary>
    public async Task<SyncUploadCommitResult> SaveUploadAsync(
        string directory,
        string relativePath,
        Stream content,
        long? lastModifiedMs,
        bool overwrite,
        string? originDeviceId,
        CancellationToken cancellationToken)
    {
        var watcher = _pool.GetOrWatch(directory);
        watcher.EnsureAccessible();
        var validPath = ValidateAllowedPath(watcher, relativePath);
        var tempPath = Path.Combine(directory, $".jeek-sync-{Guid.NewGuid():N}.tmp");

        try
        {
            long size = 0;
            await using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous))
            {
                try { File.SetAttributes(tempPath, FileAttributes.Hidden); }
                catch { /* best effort */ }

                var buffer = new byte[64 * 1024];
                while (true)
                {
                    var read = await content.ReadAsync(buffer, cancellationToken);
                    if (read == 0)
                        break;
                    size += read;
                    if (size > _options.MaxUploadBytes)
                        throw new SyncPayloadTooLargeException($"文件大小超过上限（{_options.MaxUploadBytes / (1024 * 1024)} MB）。");
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }

                await output.FlushAsync(cancellationToken);
            }

            if (size == 0)
                throw new ArgumentException("上传的文件为空。");

            return await CommitTempFileAsync(watcher, directory, validPath, tempPath, size, lastModifiedMs, overwrite, originDeviceId, cancellationToken);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); }
                catch { /* best effort */ }
            }
        }
    }

    /// <summary>Queries the already-uploaded byte offset for a resumable large-file upload.</summary>
    public SyncUploadOffsetResult GetUploadOffset(
        string directory,
        string deviceId,
        string relativePath,
        long totalSize,
        long? lastModifiedMs)
    {
        var watcher = _pool.GetOrWatch(directory);
        watcher.EnsureAccessible();
        var validPath = ValidateAllowedPath(watcher, relativePath);
        return _uploads.GetUploadOffset(directory, deviceId, validPath, totalSize, lastModifiedMs);
    }

    /// <summary>Appends one chunk of a resumable upload, atomically committing on the final byte.</summary>
    public async Task<SyncUploadChunkResult> AppendUploadChunkAsync(
        string directory,
        string deviceId,
        string relativePath,
        long offset,
        long totalSize,
        long? lastModifiedMs,
        bool overwrite,
        Stream chunkStream,
        CancellationToken cancellationToken)
    {
        var watcher = _pool.GetOrWatch(directory);
        watcher.EnsureAccessible();
        var validPath = ValidateAllowedPath(watcher, relativePath);
        return await _uploads.AppendChunkAsync(
            directory,
            deviceId,
            validPath,
            offset,
            totalSize,
            lastModifiedMs,
            chunkStream,
            (tempPath, size, ct) => CommitTempFileAsync(watcher, directory, validPath, tempPath, size, lastModifiedMs, overwrite, deviceId, ct),
            cancellationToken);
    }

    public bool TryResolveDownload(
        string directory,
        string relativePath,
        out string fullPath,
        out long size,
        out long lastModifiedMs)
    {
        var watcher = _pool.GetOrWatch(directory);
        watcher.EnsureAccessible();
        var validPath = ValidateAllowedPath(watcher, relativePath);
        var candidate = SyncPathGuard.ResolveInsideRoot(directory, validPath);
        if (!File.Exists(candidate))
        {
            fullPath = "";
            size = 0;
            lastModifiedMs = 0;
            return false;
        }

        var info = new FileInfo(candidate);
        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            fullPath = "";
            size = 0;
            lastModifiedMs = 0;
            return false;
        }

        fullPath = candidate;
        size = info.Length;
        lastModifiedMs = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds();
        return true;
    }

    /// <summary>
    /// Renames a file in-place when its size, modification time, and optional lightweight fingerprint
    /// match the client's expectation — avoiding a delete + re-upload over the network.
    /// </summary>
    public async Task<SyncRenameResult> RenameFileAsync(
        string directory,
        string fromRelativePath,
        string toRelativePath,
        long expectedSize,
        long expectedLastModifiedMs,
        string? expectedFingerprint,
        string? originDeviceId,
        CancellationToken cancellationToken)
    {
        var watcher = _pool.GetOrWatch(directory);
        watcher.EnsureAccessible();
        var validFrom = ValidateAllowedPath(watcher, fromRelativePath);
        var validTo = ValidateAllowedPath(watcher, toRelativePath);
        var fromPath = SyncPathGuard.ResolveInsideRoot(directory, validFrom);
        var toPath = SyncPathGuard.ResolveInsideRoot(directory, validTo);

        await _fileGate.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(fromPath))
                return new SyncRenameResult(Renamed: false, SkippedMismatch: true, validFrom, 0, 0, watcher.GetRevision());

            if (File.Exists(toPath) && !string.Equals(fromPath, toPath, StringComparison.OrdinalIgnoreCase))
                throw new SyncConflictException($"目标文件已存在：{validTo}");

            var info = new FileInfo(fromPath);
            var actualMtimeMs = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds();
            if (!SyncFingerprint.MatchesMeta(info.Length, actualMtimeMs, expectedSize, expectedLastModifiedMs, _options.TimestampToleranceMs))
                return new SyncRenameResult(Renamed: false, SkippedMismatch: true, validFrom, info.Length, actualMtimeMs, watcher.GetRevision());

            string? fp = null;
            if (!string.IsNullOrWhiteSpace(expectedFingerprint))
            {
                fp = SyncFingerprint.Compute(fromPath);
                if (!string.Equals(fp, expectedFingerprint.Trim(), StringComparison.OrdinalIgnoreCase))
                    return new SyncRenameResult(Renamed: false, SkippedMismatch: true, validFrom, info.Length, actualMtimeMs, watcher.GetRevision());
            }

            var targetDir = Path.GetDirectoryName(toPath)!;
            Directory.CreateDirectory(targetDir);
            File.Move(fromPath, toPath, overwrite: false);

            var moved = new FileInfo(toPath);
            var movedMtimeMs = new DateTimeOffset(moved.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds();
            var rev = watcher.RecordRename(validFrom, new SyncedFileInfo(validTo, moved.Length, movedMtimeMs, fp), originDeviceId);
            Log.ZLogInformation($"Renamed synced file {validFrom} -> {validTo}");
            return new SyncRenameResult(Renamed: true, SkippedMismatch: false, validTo, moved.Length, movedMtimeMs, rev);
        }
        finally
        {
            _fileGate.Release();
        }
    }

    /// <summary>Deletes a file only when size and modification time still match the client's baseline.</summary>
    public async Task<SyncDeleteResult> DeleteFileAsync(
        string directory,
        string relativePath,
        long expectedSize,
        long expectedLastModifiedMs,
        string? originDeviceId,
        CancellationToken cancellationToken)
    {
        var watcher = _pool.GetOrWatch(directory);
        watcher.EnsureAccessible();
        var validPath = ValidateAllowedPath(watcher, relativePath);
        var targetPath = SyncPathGuard.ResolveInsideRoot(directory, validPath);

        await _fileGate.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(targetPath))
            {
                var missingRev = watcher.RecordRemove(validPath, originDeviceId);
                return new SyncDeleteResult(Deleted: true, SkippedModified: false, Revision: missingRev);
            }

            var info = new FileInfo(targetPath);
            var actualMtimeMs = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds();
            if (!SyncFingerprint.MatchesMeta(info.Length, actualMtimeMs, expectedSize, expectedLastModifiedMs, _options.TimestampToleranceMs))
            {
                var curRev = watcher.RecordUpsert(new SyncedFileInfo(validPath, info.Length, actualMtimeMs), originDeviceId: null);
                Log.ZLogInformation($"Skipped sync delete of {validPath}: file changed on disk");
                return new SyncDeleteResult(Deleted: false, SkippedModified: true, Revision: curRev);
            }

            SyncFileTrash.Delete(directory, targetPath, validPath, _options.DeleteMode, _options.TrashRetention);
            var rev = watcher.RecordRemove(validPath, originDeviceId);
            Log.ZLogInformation($"Sync deleted {validPath} in {directory}");
            return new SyncDeleteResult(Deleted: true, SkippedModified: false, Revision: rev);
        }
        finally
        {
            _fileGate.Release();
        }
    }

    /// <summary>Preserves a conflicting local file under <c>stem_conflict_N.ext</c> keeping timestamps.</summary>
    public async Task<SyncConflictRenameResult> RenameConflictAsync(
        string directory,
        string relativePath,
        string? originDeviceId,
        CancellationToken cancellationToken)
    {
        var watcher = _pool.GetOrWatch(directory);
        watcher.EnsureAccessible();
        var validPath = ValidateAllowedPath(watcher, relativePath);
        var sourcePath = SyncPathGuard.ResolveInsideRoot(directory, validPath);

        await _fileGate.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(sourcePath))
                throw new FileNotFoundException($"文件不存在：{validPath}");

            var info = new FileInfo(sourcePath);
            var createdUtc = info.CreationTimeUtc;
            var modifiedUtc = info.LastWriteTimeUtc;

            var slash = validPath.LastIndexOf('/');
            var dirPrefix = slash >= 0 ? validPath[..(slash + 1)] : "";
            var fileName = slash >= 0 ? validPath[(slash + 1)..] : validPath;
            var stem = Path.GetFileNameWithoutExtension(fileName);
            var ext = Path.GetExtension(fileName);

            for (var attempt = 1; attempt <= 9999; attempt++)
            {
                var candidateRel = $"{dirPrefix}{stem}_conflict_{attempt}{ext}";
                var candidatePath = SyncPathGuard.ResolveInsideRoot(directory, candidateRel);
                if (File.Exists(candidatePath))
                    continue;

                File.Move(sourcePath, candidatePath, overwrite: false);
                try
                {
                    File.SetCreationTimeUtc(candidatePath, createdUtc);
                    File.SetLastWriteTimeUtc(candidatePath, modifiedUtc);
                }
                catch { /* best effort */ }

                var moved = new FileInfo(candidatePath);
                var mtimeMs = new DateTimeOffset(moved.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds();
                var rev = watcher.RecordRename(validPath, new SyncedFileInfo(candidateRel, moved.Length, mtimeMs), originDeviceId);
                Log.ZLogInformation($"Renamed sync conflict {validPath} -> {candidateRel}");
                return new SyncConflictRenameResult(candidateRel, moved.Length, mtimeMs, rev);
            }

            throw new IOException("冲突副本过多，无法重命名。");
        }
        finally
        {
            _fileGate.Release();
        }
    }

    private async Task<SyncUploadCommitResult> CommitTempFileAsync(
        SyncDirectoryWatcher watcher,
        string directory,
        string validPath,
        string tempPath,
        long size,
        long? lastModifiedMs,
        bool overwrite,
        string? originDeviceId,
        CancellationToken cancellationToken)
    {
        var targetPath = SyncPathGuard.ResolveInsideRoot(directory, validPath);
        SyncPathGuard.ApplyLastModifiedUtc(tempPath, lastModifiedMs);

        await _fileGate.WaitAsync(cancellationToken);
        try
        {
            if (File.Exists(targetPath) && !overwrite)
            {
                var existing = new FileInfo(targetPath);
                var existingMtimeMs = new DateTimeOffset(existing.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds();
                var uploadedMtimeMs = new DateTimeOffset(File.GetLastWriteTimeUtc(tempPath), TimeSpan.Zero).ToUnixTimeMilliseconds();
                if (SyncFingerprint.MatchesMeta(existing.Length, existingMtimeMs, size, uploadedMtimeMs, _options.TimestampToleranceMs))
                {
                    File.Delete(tempPath);
                    var existingRev = watcher.RecordUpsert(
                        new SyncedFileInfo(validPath, existing.Length, existingMtimeMs),
                        originDeviceId);
                    return new SyncUploadCommitResult(validPath, existing.Length, existingMtimeMs, existingRev);
                }

                throw new SyncConflictException($"电脑端已存在不同内容的同名文件：{validPath}");
            }

            var targetDir = Path.GetDirectoryName(targetPath)!;
            Directory.CreateDirectory(targetDir);
            try { File.SetAttributes(tempPath, FileAttributes.Normal); }
            catch { /* best effort */ }

            File.Move(tempPath, targetPath, overwrite: overwrite);
            SyncPathGuard.ApplyLastModifiedUtc(targetPath, lastModifiedMs);
            var committed = new FileInfo(targetPath);
            var actualMtimeMs = new DateTimeOffset(committed.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds();
            var rev = watcher.RecordUpsert(
                new SyncedFileInfo(validPath, committed.Length, actualMtimeMs),
                originDeviceId);
            return new SyncUploadCommitResult(validPath, committed.Length, actualMtimeMs, rev);
        }
        finally
        {
            _fileGate.Release();
        }
    }

    private string ValidateAllowedPath(SyncDirectoryWatcher watcher, string relativePath)
    {
        var valid = SyncPathGuard.ValidateRelativePath(relativePath, _options.IncludeSubdirectories);
        if (watcher.IsIgnored(valid, isDirectory: false))
            throw new ArgumentException($"文件被 .stignore 或系统规则忽略：{valid}", nameof(relativePath));
        if (_options.FileFilter is not null && !_options.FileFilter(valid))
            throw new NotSupportedException($"不支持的文件格式：{Path.GetExtension(valid)}");
        return valid;
    }

    public void FlushPersistence() => _pool.FlushAll();

    public void Dispose()
    {
        _pool.Dispose();
        _fileGate.Dispose();
    }
}
