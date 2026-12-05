namespace JeekTools.Sync;

/// <summary>Sync direction from a client/device's perspective, matching Syncthing folder types.</summary>
public enum SyncDirection
{
    SendReceive,
    SendOnly,
    ReceiveOnly,
}

/// <summary>How synced deletions are handled on disk.</summary>
public enum SyncDeleteMode
{
    /// <summary>Move deleted files to the Windows Recycle Bin, falling back to .stversions on drives without Recycle Bin.</summary>
    RecycleBin,

    /// <summary>Move deleted files into a Syncthing-compatible .stversions trashcan directory and prune old entries.</summary>
    Trashcan,

    /// <summary>Permanently delete files immediately.</summary>
    Permanent,
}

/// <summary>Metadata for one synced file relative to a sync folder root (forward-slash normalized).</summary>
public sealed record SyncedFileInfo(
    string RelativePath,
    long Size,
    long LastModifiedMs,
    string? Fingerprint = null,
    long EditedAtMs = 0);

/// <summary>Current health and revision state of a configured sync directory.</summary>
public sealed record SyncDirectoryStatus(
    bool DirectoryExists,
    bool MarkerValid,
    string DirectoryKey,
    long Revision,
    string? Error = null);

/// <summary>Result of querying a sync directory manifest (unchanged, incremental delta, or full snapshot).</summary>
public sealed record SyncManifestResult(
    long Revision,
    bool Unchanged,
    bool IsDelta,
    IReadOnlyList<SyncedFileInfo> Files,
    IReadOnlyList<string> DeletedPaths,
    long BaseRevision = 0);

/// <summary>Notification emitted when a watched sync directory changes.</summary>
public sealed record SyncDirectoryChange(
    string NormalizedDirectory,
    long Revision,
    long BaseRevision,
    string? OriginDeviceId,
    bool HasInlineDelta,
    IReadOnlyList<SyncedFileInfo> UpsertedFiles,
    IReadOnlyList<string> DeletedPaths);

/// <summary>Result of committing an uploaded file (single-shot or final resumable chunk).</summary>
public sealed record SyncUploadCommitResult(
    string RelativePath,
    long Size,
    long LastModifiedMs,
    long Revision);

/// <summary>Current received byte offset for a resumable chunked upload session.</summary>
public sealed record SyncUploadOffsetResult(
    string UploadId,
    long ReceivedBytes,
    long TotalSize,
    bool Exists);

/// <summary>Result of uploading a chunk; Committed is non-null once the final byte has been committed.</summary>
public sealed record SyncUploadChunkResult(
    string UploadId,
    long ReceivedBytes,
    long TotalSize,
    bool Completed,
    SyncUploadCommitResult? Committed = null);

/// <summary>Result of a baseline-checked delete request.</summary>
public sealed record SyncDeleteResult(
    bool Deleted,
    bool SkippedModified,
    long Revision);

/// <summary>Result of a fingerprint-verified rename request.</summary>
public sealed record SyncRenameResult(
    bool Renamed,
    bool SkippedMismatch,
    string RelativePath,
    long Size,
    long LastModifiedMs,
    long Revision);

/// <summary>Result of preserving a conflicting file under a _conflict_N name.</summary>
public sealed record SyncConflictRenameResult(
    string NewRelativePath,
    long Size,
    long LastModifiedMs,
    long Revision);

/// <summary>Configuration for a reusable <see cref="FileSyncEngine"/> instance.</summary>
public sealed class SyncDirectoryOptions
{
    /// <summary>Whether subdirectories are synced recursively (false for flat photo albums, true for music libraries).</summary>
    public bool IncludeSubdirectories { get; init; }

    /// <summary>Optional path/filename whitelist filter (receives normalized relative path). Null accepts all non-ignored files.</summary>
    public Func<string, bool>? FileFilter { get; init; }

    /// <summary>Require Syncthing-compatible .stfolder marker to guard against unmounted/empty drives.</summary>
    public bool RequireFolderMarker { get; init; } = true;

    /// <summary>Automatically create hidden .stfolder when a brand-new directory is initialized for the first time.</summary>
    public bool AutoCreateFolderMarker { get; init; } = true;

    /// <summary>Honor Syncthing-compatible .stignore rules in the sync folder root.</summary>
    public bool RespectStIgnore { get; init; } = true;

    /// <summary>Optional directory where per-folder revision &amp; delta caches are persisted across restarts.</summary>
    public string? IndexStateDirectory { get; init; }

    /// <summary>Maximum number of incremental revision deltas retained per watched directory.</summary>
    public int MaxDeltaHistory { get; init; } = 2000;

    /// <summary>Maximum changed items in a single change event to inline directly into push notifications.</summary>
    public int MaxInlineDeltaCount { get; init; } = 20;

    /// <summary>Initial FileSystemWatcher debounce delay before checking dirty files.</summary>
    public TimeSpan DebounceDelay { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Maximum adaptive debounce delay during burst writes.</summary>
    public TimeSpan MaxDebounceDelay { get; init; } = TimeSpan.FromMilliseconds(2000);

    /// <summary>Minimum quiet period after a file's last write before advertising external changes.</summary>
    public TimeSpan StabilityWindow { get; init; } = TimeSpan.FromMilliseconds(1000);

    /// <summary>Timestamp equality tolerance across NTFS, exFAT, and Android MediaStore.</summary>
    public long TimestampToleranceMs { get; init; } = 2_000L;

    /// <summary>Maximum accepted size of one uploaded file (default 20 GiB).</summary>
    public long MaxUploadBytes { get; init; } = 20L * 1024 * 1024 * 1024;

    /// <summary>How remote-initiated deletions are removed on disk.</summary>
    public SyncDeleteMode DeleteMode { get; init; } = SyncDeleteMode.RecycleBin;

    /// <summary>Retention period for .stversions trashcan files when Trashcan mode or fallback is used.</summary>
    public TimeSpan TrashRetention { get; init; } = TimeSpan.FromDays(30);

    /// <summary>Expiration time for abandoned partial chunked upload temp files.</summary>
    public TimeSpan PartialUploadRetention { get; init; } = TimeSpan.FromHours(24);

    /// <summary>Optional warning logger callback so JeekTools.Sync stays zero-dependency and NativeAOT-safe.</summary>
    public Action<string, Exception?>? OnWarning { get; init; }
}

public sealed class SyncConflictException(string message) : IOException(message);

public sealed class SyncFolderMarkerMissingException(string directory, string message) : IOException(message)
{
    public string Directory { get; } = directory;
}

public sealed class SyncPayloadTooLargeException(string message) : IOException(message);
