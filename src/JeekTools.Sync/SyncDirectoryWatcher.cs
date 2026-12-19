using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace JeekTools.Sync;

/// <summary>
/// Watches one local sync directory with:
/// - Syncthing-compatible <c>.stfolder</c> marker circuit breaker (prevents mass deletes on unmounted drives)
/// - Syncthing-compatible <c>.stignore</c> live filtering (reloads automatically on edit)
/// - Persistent monotonic revision and bounded incremental delta history across process restarts
/// - Adaptive FileSystemWatcher debounce and write-stability verification
/// - Inline delta payloads for small changes so push channels (SSE) can skip manifest round-trips
/// </summary>
public sealed class SyncDirectoryWatcher : IDisposable
{
    private sealed record RevisionDelta(long Revision, List<string> UpsertedPaths, List<string> DeletedPaths);

    private sealed record StabilitySample(long Size, long LastWriteTicksUtc, DateTime ObservedUtc);

    private readonly string _directory;
    private readonly Lock _persistWriteGate = new();
    private readonly string _directoryKey;
    private readonly SyncDirectoryOptions _options;
    private readonly Action<SyncDirectoryChange> _onChanged;
    private readonly string? _stateFilePath;
    private readonly object _gate = new();
    private readonly Dictionary<string, SyncedFileInfo> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<RevisionDelta> _deltas = [];
    private readonly HashSet<string> _dirtyPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, StabilitySample> _stabilityWatch = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer _debounceTimer;
    private readonly Timer _persistTimer;

    private FileSystemWatcher? _watcher;
    private StIgnoreMatcher _ignoreMatcher = StIgnoreMatcher.Empty;
    private long _revision;
    private long _earliestDeltaBaseRevision;
    private bool _markerInitialized;
    private bool _markerValid = true;
    private bool _initialized;
    private bool _needsFullRescan;
    private bool _ignoreReloadNeeded;
    private bool _persistenceDirty;
    private DateTime _burstStartedUtc;
    private bool _disposed;

    public SyncDirectoryWatcher(
        string normalizedDirectory,
        SyncDirectoryOptions options,
        Action<SyncDirectoryChange> onChanged)
    {
        _directory = SyncPathGuard.NormalizeDirectory(normalizedDirectory);
        _directoryKey = SyncPathGuard.ComputeDirectoryKey(_directory);
        _options = options;
        _onChanged = onChanged;
        if (!string.IsNullOrWhiteSpace(options.IndexStateDirectory))
            _stateFilePath = Path.Combine(options.IndexStateDirectory, $"{_directoryKey}.json");

        _debounceTimer = new Timer(_ => FlushWatcherChanges(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _persistTimer = new Timer(_ => FlushPersistence(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        InitializeLocked();
    }

    public string DirectoryPath => _directory;

    public string DirectoryKey => _directoryKey;

    public bool IsMarkerValid
    {
        get
        {
            lock (_gate)
                return _markerValid;
        }
    }

    public bool IsWatching
    {
        get
        {
            lock (_gate)
                return _watcher is { EnableRaisingEvents: true };
        }
    }

    /// <summary>Returns whether a relative path is currently ignored by built-in rules or <c>.stignore</c>.</summary>
    public bool IsIgnored(string relativePath, bool isDirectory = false)
    {
        lock (_gate)
        {
            if (!_options.RespectStIgnore)
                return StIgnoreMatcher.IsBuiltInIgnoredPath(relativePath);
            return _ignoreMatcher.IsIgnored(relativePath, isDirectory);
        }
    }

    /// <summary>Explicitly initializes <c>.stfolder</c> when the user configures a sync directory.</summary>
    public void EnsureMarkerCreated()
    {
        lock (_gate)
        {
            if (!Directory.Exists(_directory))
                return;
            if (_options.RequireFolderMarker)
            {
                StFolderMarker.EnsureCreated(_directory);
                _markerInitialized = true;
                _markerValid = true;
                SchedulePersistLocked();
            }
        }
    }

    /// <summary>Checks directory existence, <c>.stfolder</c> health, and current revision.</summary>
    public SyncDirectoryStatus GetStatus()
    {
        if (!Directory.Exists(_directory))
        {
            DisposeWatcher();
            return new SyncDirectoryStatus(false, false, _directoryKey, 0, $"同步目录不存在：{_directory}");
        }

        lock (_gate)
        {
            if (!VerifyMarkerLocked(allowAutoCreate: false))
            {
                return new SyncDirectoryStatus(
                    DirectoryExists: true,
                    MarkerValid: false,
                    DirectoryKey: _directoryKey,
                    Revision: _revision,
                    Error: $"同步目录缺少标记文件 {StFolderMarker.MarkerName}：{_directory}。为防止磁盘离线误删文件，已暂停同步。");
            }

            if (!_initialized || _needsFullRescan || _ignoreReloadNeeded || _watcher is null)
            {
                if (_ignoreReloadNeeded)
                    ReloadIgnoreMatcherLocked();
                RescanAllLocked(emitIfChanged: false, originDeviceId: null);
                EnsureWatcherLocked();
            }
            else if (_dirtyPaths.Count > 0)
            {
                ApplyDirtyPathsLocked(emitIfChanged: false, enforceStability: false);
            }

            return new SyncDirectoryStatus(true, true, _directoryKey, _revision);
        }
    }

    public long GetRevision() => GetStatus().Revision;

    /// <summary>Verifies directory and <c>.stfolder</c> marker before any sync operation.</summary>
    public void EnsureAccessible()
    {
        if (!Directory.Exists(_directory))
        {
            DisposeWatcher();
            throw new DirectoryNotFoundException($"电脑端的同步目录不存在：{_directory}。请检查磁盘或重新配置。");
        }

        lock (_gate)
        {
            if (!VerifyMarkerLocked(allowAutoCreate: false))
            {
                throw new SyncFolderMarkerMissingException(
                    _directory,
                    $"同步目录缺少 {StFolderMarker.MarkerName} 标记：{_directory}。为防止磁盘离线导致误删，已停止同步。");
            }
        }
    }

    /// <summary>
    /// Returns an unchanged marker, an incremental delta (when <paramref name="sinceRevision"/> falls
    /// within the delta history window), or a full manifest snapshot.
    /// </summary>
    public SyncManifestResult GetManifestSince(long? sinceRevision = null, bool forceRefresh = false)
    {
        EnsureAccessible();

        lock (_gate)
        {
            if (forceRefresh || _ignoreReloadNeeded)
                ReloadIgnoreMatcherLocked();

            if (!_initialized || _needsFullRescan || forceRefresh || _watcher is null)
            {
                RescanAllLocked(emitIfChanged: false, originDeviceId: null);
                EnsureWatcherLocked();
            }
            else if (_dirtyPaths.Count > 0)
            {
                ApplyDirtyPathsLocked(emitIfChanged: false, enforceStability: false);
            }

            if (!forceRefresh && sinceRevision is { } rev && rev > 0)
            {
                if (rev == _revision)
                    return new SyncManifestResult(_revision, Unchanged: true, IsDelta: false, [], [], BaseRevision: rev);

                if (rev >= _earliestDeltaBaseRevision && rev < _revision)
                {
                    var touchedUpserts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var touchedDeletes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var delta in _deltas)
                    {
                        if (delta.Revision <= rev)
                            continue;
                        foreach (var up in delta.UpsertedPaths)
                            touchedUpserts.Add(up);
                        foreach (var del in delta.DeletedPaths)
                            touchedDeletes.Add(del);
                    }

                    var upserted = new List<SyncedFileInfo>();
                    foreach (var path in touchedUpserts)
                    {
                        if (_entries.TryGetValue(path, out var entry))
                            upserted.Add(entry);
                    }
                    upserted.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.RelativePath, b.RelativePath));

                    var deleted = touchedDeletes
                        .Where(path => !_entries.ContainsKey(path))
                        .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    return new SyncManifestResult(_revision, Unchanged: false, IsDelta: true, upserted, deleted, BaseRevision: rev);
                }
            }

            var all = _entries.Values.OrderBy(e => e.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();
            return new SyncManifestResult(_revision, Unchanged: false, IsDelta: false, all, [], BaseRevision: 0);
        }
    }

    /// <summary>Updates the index directly after a server-side upload or rename.</summary>
    public long RecordUpsert(SyncedFileInfo entry, string? originDeviceId)
    {
        SyncDirectoryChange? change = null;
        lock (_gate)
        {
            if (!_initialized)
            {
                RescanAllLocked(emitIfChanged: false, originDeviceId: null);
                EnsureWatcherLocked();
            }

            _dirtyPaths.Remove(entry.RelativePath);
            _stabilityWatch.Remove(entry.RelativePath);

            var changed = !_entries.TryGetValue(entry.RelativePath, out var existing)
                          || existing.Size != entry.Size
                          || existing.LastModifiedMs != entry.LastModifiedMs
                          || !string.Equals(existing.RelativePath, entry.RelativePath, StringComparison.Ordinal);
            _entries[entry.RelativePath] = entry;
            if (changed)
            {
                var baseRev = _revision;
                _revision++;
                AppendDeltaLocked([entry.RelativePath], []);
                SchedulePersistLocked();
                change = BuildChangeLocked(baseRev, originDeviceId, [entry], []);
            }
        }

        if (change is not null)
            _onChanged(change);
        return change?.Revision ?? GetRevision();
    }

    /// <summary>Updates the index directly after a server-side delete.</summary>
    public long RecordRemove(string relativePath, string? originDeviceId)
    {
        SyncDirectoryChange? change = null;
        lock (_gate)
        {
            if (!_initialized)
            {
                RescanAllLocked(emitIfChanged: false, originDeviceId: null);
                EnsureWatcherLocked();
            }

            _dirtyPaths.Remove(relativePath);
            _stabilityWatch.Remove(relativePath);

            if (_entries.Remove(relativePath))
            {
                var baseRev = _revision;
                _revision++;
                AppendDeltaLocked([], [relativePath]);
                SchedulePersistLocked();
                change = BuildChangeLocked(baseRev, originDeviceId, [], [relativePath]);
            }
        }

        if (change is not null)
            _onChanged(change);
        return change?.Revision ?? GetRevision();
    }

    /// <summary>Atomically records a server-side rename as one revision delta (remove old + upsert new).</summary>
    public long RecordRename(string oldRelativePath, SyncedFileInfo newEntry, string? originDeviceId)
    {
        SyncDirectoryChange? change = null;
        lock (_gate)
        {
            if (!_initialized)
            {
                RescanAllLocked(emitIfChanged: false, originDeviceId: null);
                EnsureWatcherLocked();
            }

            _dirtyPaths.Remove(oldRelativePath);
            _dirtyPaths.Remove(newEntry.RelativePath);
            _stabilityWatch.Remove(oldRelativePath);
            _stabilityWatch.Remove(newEntry.RelativePath);

            var removed = _entries.Remove(oldRelativePath);
            var changed = removed
                          || !_entries.TryGetValue(newEntry.RelativePath, out var existing)
                          || existing.Size != newEntry.Size
                          || existing.LastModifiedMs != newEntry.LastModifiedMs
                          || !string.Equals(existing.RelativePath, newEntry.RelativePath, StringComparison.Ordinal);
            _entries[newEntry.RelativePath] = newEntry;
            if (changed)
            {
                var baseRev = _revision;
                _revision++;
                var deleted = removed && !string.Equals(oldRelativePath, newEntry.RelativePath, StringComparison.OrdinalIgnoreCase)
                    ? new List<string> { oldRelativePath }
                    : new List<string>();
                AppendDeltaLocked([newEntry.RelativePath], deleted);
                SchedulePersistLocked();
                change = BuildChangeLocked(baseRev, originDeviceId, [newEntry], deleted);
            }
        }

        if (change is not null)
            _onChanged(change);
        return change?.Revision ?? GetRevision();
    }

    /// <summary>Caches a computed fingerprint on an existing entry if its size/mtime still match.</summary>
    public void CacheFingerprint(string relativePath, long size, long lastModifiedMs, string fingerprint)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(relativePath, out var existing)
                && existing.Size == size
                && existing.LastModifiedMs == lastModifiedMs
                && existing.Fingerprint != fingerprint)
            {
                _entries[relativePath] = existing with { Fingerprint = fingerprint };
                SchedulePersistLocked();
            }
        }
    }

    /// <summary>Flushes any pending index state to disk immediately.</summary>
    public void FlushPersistence()
    {
        if (_stateFilePath is null)
            return;

        JsonObject? snapshot = null;
        lock (_gate)
        {
            if (!_persistenceDirty || !_initialized)
                return;
            _persistenceDirty = false;
            var entriesArr = new JsonArray();
            foreach (var e in _entries.Values.OrderBy(e => e.RelativePath, StringComparer.OrdinalIgnoreCase))
            {
                var item = new JsonObject
                {
                    ["relativePath"] = e.RelativePath,
                    ["size"] = e.Size,
                    ["lastModifiedMs"] = e.LastModifiedMs,
                };
                if (!string.IsNullOrEmpty(e.Fingerprint))
                    item["fingerprint"] = e.Fingerprint;
                if (e.EditedAtMs != 0)
                    item["editedAtMs"] = e.EditedAtMs;
                entriesArr.Add((JsonNode?)item);
            }

            var deltasArr = new JsonArray();
            foreach (var d in _deltas)
            {
                var up = new JsonArray();
                foreach (var p in d.UpsertedPaths) up.Add((JsonNode?)JsonValue.Create(p));
                var del = new JsonArray();
                foreach (var p in d.DeletedPaths) del.Add((JsonNode?)JsonValue.Create(p));
                deltasArr.Add((JsonNode?)new JsonObject
                {
                    ["revision"] = d.Revision,
                    ["upsertedPaths"] = up,
                    ["deletedPaths"] = del,
                });
            }

            snapshot = new JsonObject
            {
                ["directoryPath"] = _directory,
                ["directoryKey"] = _directoryKey,
                ["markerInitialized"] = _markerInitialized,
                ["revision"] = _revision,
                ["earliestDeltaBaseRevision"] = _earliestDeltaBaseRevision,
                ["entries"] = entriesArr,
                ["deltas"] = deltasArr,
            };
        }

        if (snapshot is null)
            return;

        lock (_persistWriteGate)
        {
            try
            {
                WriteAllTextAtomic(_stateFilePath, snapshot.ToJsonString());
            }
            catch (Exception ex)
            {
                _options.OnWarning?.Invoke($"Could not persist sync index state to {_stateFilePath}", ex);
            }
        }
    }

    private static void WriteAllTextAtomic(string path, string contents)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var temporary = path + $".{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, contents);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch { /* best-effort cleanup */ }
        }
    }

    private void InitializeLocked()
    {
        lock (_gate)
        {
            var hadPersisted = LoadPersistedLocked();
            if (!Directory.Exists(_directory))
                return;

            ReloadIgnoreMatcherLocked();

            // On first initialization of a brand-new folder (no persisted state), auto-create .stfolder if enabled.
            // If persisted state already recorded markerInitialized=true and .stfolder is now missing, trip the breaker!
            if (!VerifyMarkerLocked(allowAutoCreate: !hadPersisted && _options.AutoCreateFolderMarker))
                return;

            RescanAllLocked(emitIfChanged: false, originDeviceId: null);
            EnsureWatcherLocked();
        }
    }

    private bool LoadPersistedLocked()
    {
        if (_stateFilePath is null || !File.Exists(_stateFilePath))
            return false;
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(_stateFilePath)) as JsonObject;
            var key = root?["directoryKey"]?.GetValue<string>();
            if (root is null || !string.Equals(key, _directoryKey, StringComparison.OrdinalIgnoreCase))
                return false;

            _markerInitialized = root["markerInitialized"]?.GetValue<bool>() ?? false;
            _revision = root["revision"]?.GetValue<long>() ?? 0;
            _earliestDeltaBaseRevision = root["earliestDeltaBaseRevision"]?.GetValue<long>() ?? 0;
            _entries.Clear();
            if (root["entries"] is JsonArray entriesArr)
            {
                foreach (var node in entriesArr.OfType<JsonObject>())
                {
                    var rel = node["relativePath"]?.GetValue<string>();
                    if (string.IsNullOrEmpty(rel)) continue;
                    var size = node["size"]?.GetValue<long>() ?? 0;
                    var mtime = node["lastModifiedMs"]?.GetValue<long>() ?? 0;
                    var fp = node["fingerprint"]?.GetValue<string>();
                    var edited = node["editedAtMs"]?.GetValue<long>() ?? 0;
                    _entries[rel] = new SyncedFileInfo(rel, size, mtime, fp, edited);
                }
            }
            _deltas.Clear();
            if (root["deltas"] is JsonArray deltasArr)
            {
                foreach (var node in deltasArr.OfType<JsonObject>())
                {
                    var rev = node["revision"]?.GetValue<long>() ?? 0;
                    var up = new List<string>();
                    if (node["upsertedPaths"] is JsonArray upArr)
                        foreach (var s in upArr) if (s?.GetValue<string>() is { Length: > 0 } p) up.Add(p);
                    var del = new List<string>();
                    if (node["deletedPaths"] is JsonArray delArr)
                        foreach (var s in delArr) if (s?.GetValue<string>() is { Length: > 0 } p) del.Add(p);
                    _deltas.Add(new RevisionDelta(rev, up, del));
                }
            }
            _initialized = _revision > 0;
            return true;
        }
        catch (Exception ex)
        {
            _options.OnWarning?.Invoke($"Could not load persisted sync index state from {_stateFilePath}; rebuilding", ex);
            return false;
        }
    }

    private bool VerifyMarkerLocked(bool allowAutoCreate)
    {
        if (!_options.RequireFolderMarker)
        {
            _markerValid = true;
            return true;
        }

        if (StFolderMarker.Exists(_directory))
        {
            if (!_markerInitialized)
            {
                _markerInitialized = true;
                SchedulePersistLocked();
            }
            _markerValid = true;
            return true;
        }

        if (!_markerInitialized && allowAutoCreate && _options.AutoCreateFolderMarker)
        {
            if (StFolderMarker.EnsureCreated(_directory))
            {
                _markerInitialized = true;
                _markerValid = true;
                SchedulePersistLocked();
                return true;
            }
        }

        _markerValid = false;
        return false;
    }

    private void ReloadIgnoreMatcherLocked()
    {
        _ignoreReloadNeeded = false;
        _ignoreMatcher = _options.RespectStIgnore && Directory.Exists(_directory)
            ? StIgnoreMatcher.LoadFromDirectory(_directory, defaultCaseInsensitive: OperatingSystem.IsWindows())
            : StIgnoreMatcher.Empty;
    }

    private void EnsureWatcherLocked()
    {
        if (_disposed || _watcher is not null || !Directory.Exists(_directory))
            return;
        try
        {
            var watcher = new FileSystemWatcher(_directory)
            {
                IncludeSubdirectories = _options.IncludeSubdirectories,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite,
                InternalBufferSize = 64 * 1024,
            };
            watcher.Created += OnFileEvent;
            watcher.Changed += OnFileEvent;
            watcher.Deleted += OnFileEvent;
            watcher.Renamed += OnRenamedEvent;
            watcher.Error += OnWatcherError;
            watcher.EnableRaisingEvents = true;
            _watcher = watcher;
        }
        catch (Exception ex)
        {
            _options.OnWarning?.Invoke($"Could not start FileSystemWatcher for sync directory {_directory}", ex);
        }
    }

    private void DisposeWatcher()
    {
        lock (_gate)
        {
            if (_watcher is null)
                return;
            try
            {
                _watcher.EnableRaisingEvents = false;
                _watcher.Dispose();
            }
            catch { /* best effort */ }
            _watcher = null;
        }
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(e.Name))
            return;
        HandleWatcherPath(e.Name, e.FullPath);
    }

    private void OnRenamedEvent(object sender, RenamedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(e.OldName))
            HandleWatcherPath(e.OldName, e.OldFullPath);
        if (!string.IsNullOrWhiteSpace(e.Name))
            HandleWatcherPath(e.Name, e.FullPath);
    }

    private void HandleWatcherPath(string rawName, string fullPath)
    {
        var normalized = StIgnoreMatcher.NormalizeRelativePath(rawName);
        if (normalized.Length == 0)
            return;

        // Watch .stfolder changes to trip/recover the circuit breaker immediately.
        if (normalized.Equals(StFolderMarker.MarkerName, StringComparison.OrdinalIgnoreCase))
        {
            lock (_gate)
            {
                if (_disposed)
                    return;
                _needsFullRescan = true;
                ScheduleDebounceLocked();
            }
            return;
        }

        // Watch .stignore and any #included files to reload ignore rules and reconcile.
        lock (_gate)
        {
            if (_disposed)
                return;
            if (_options.RespectStIgnore && _ignoreMatcher.IsIgnoreDefinitionFile(fullPath))
            {
                _ignoreReloadNeeded = true;
                _needsFullRescan = true;
                ScheduleDebounceLocked();
                return;
            }

            if (StIgnoreMatcher.IsBuiltInIgnoredPath(normalized))
                return;
            if (!_options.IncludeSubdirectories && normalized.Contains('/'))
                return;

            var isKnownDirectoryPrefix = _options.IncludeSubdirectories && HasIndexedDescendantLocked(normalized);
            var isExistingDirectory = _options.IncludeSubdirectories && Directory.Exists(fullPath);

            // If a directory itself was created, deleted, or renamed in recursive mode, do a full rescan.
            if (isExistingDirectory || isKnownDirectoryPrefix)
            {
                _needsFullRescan = true;
            }
            else
            {
                if (_options.FileFilter is not null && !_options.FileFilter(normalized))
                    return;
                _dirtyPaths.Add(normalized);
            }

            ScheduleDebounceLocked();
        }
    }

    private bool HasIndexedDescendantLocked(string normalizedDir)
    {
        var prefix = normalizedDir + "/";
        foreach (var key in _entries.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _needsFullRescan = true;
            ScheduleDebounceLocked();
        }
    }

    private void ScheduleDebounceLocked()
    {
        var now = DateTime.UtcNow;
        if (_burstStartedUtc == default)
            _burstStartedUtc = now;

        // Adaptive debounce: stretch slightly during rapid bursts, but never starve beyond MaxDebounceDelay.
        var elapsed = now - _burstStartedUtc;
        var delay = elapsed >= _options.MaxDebounceDelay
            ? TimeSpan.FromMilliseconds(100)
            : _options.DebounceDelay;
        _debounceTimer.Change(delay, Timeout.InfiniteTimeSpan);
    }

    private void SchedulePersistLocked()
    {
        if (_stateFilePath is null || _disposed)
            return;
        _persistenceDirty = true;
        _persistTimer.Change(TimeSpan.FromMilliseconds(500), Timeout.InfiniteTimeSpan);
    }

    private void FlushWatcherChanges()
    {
        SyncDirectoryChange? change = null;
        var retryLater = false;
        lock (_gate)
        {
            if (_disposed)
                return;
            _burstStartedUtc = default;

            if (!Directory.Exists(_directory))
            {
                DisposeWatcher();
                return;
            }

            if (!VerifyMarkerLocked(allowAutoCreate: false))
                return;

            if (_ignoreReloadNeeded)
                ReloadIgnoreMatcherLocked();

            if (_needsFullRescan)
            {
                change = RescanAllLocked(emitIfChanged: true, originDeviceId: null);
            }
            else if (_dirtyPaths.Count > 0)
            {
                (change, retryLater) = ApplyDirtyPathsLocked(emitIfChanged: true, enforceStability: true);
            }

            if (retryLater)
                _debounceTimer.Change(TimeSpan.FromMilliseconds(Math.Max(500, _options.StabilityWindow.TotalMilliseconds)), Timeout.InfiniteTimeSpan);
        }

        if (change is not null)
            _onChanged(change);
    }

    private SyncDirectoryChange? RescanAllLocked(bool emitIfChanged, string? originDeviceId)
    {
        if (!VerifyMarkerLocked(allowAutoCreate: false))
            return null;

        var scanned = new Dictionary<string, SyncedFileInfo>(StringComparer.OrdinalIgnoreCase);
        EnumerateFilesRecursiveLocked(_directory, "", scanned);

        var upsertedPaths = new List<string>();
        var upsertedFiles = new List<SyncedFileInfo>();
        var deletedPaths = new List<string>();

        foreach (var (relPath, entry) in scanned)
        {
            if (!_entries.TryGetValue(relPath, out var prev))
            {
                upsertedPaths.Add(entry.RelativePath);
                upsertedFiles.Add(entry);
            }
            else if (prev.Size != entry.Size
                     || prev.LastModifiedMs != entry.LastModifiedMs
                     || !string.Equals(prev.RelativePath, entry.RelativePath, StringComparison.Ordinal))
            {
                upsertedPaths.Add(entry.RelativePath);
                upsertedFiles.Add(entry);
            }
            else if (prev.Fingerprint is not null)
            {
                // Preserve cached fingerprint when file metadata didn't change.
                scanned[relPath] = entry with { Fingerprint = prev.Fingerprint };
            }
        }

        foreach (var prevPath in _entries.Keys)
        {
            if (!scanned.ContainsKey(prevPath))
                deletedPaths.Add(prevPath);
        }

        var changed = !_initialized || upsertedPaths.Count > 0 || deletedPaths.Count > 0;

        _entries.Clear();
        foreach (var (relPath, entry) in scanned)
            _entries[relPath] = entry;
        _dirtyPaths.Clear();
        _stabilityWatch.Clear();
        _needsFullRescan = false;

        if (!_initialized)
        {
            _initialized = true;
            _revision = Math.Max(1, _revision);
            _deltas.Clear();
            _earliestDeltaBaseRevision = _revision;
            SchedulePersistLocked();
            return null;
        }

        if (changed)
        {
            var baseRev = _revision;
            _revision++;
            AppendDeltaLocked(upsertedPaths, deletedPaths);
            SchedulePersistLocked();
            if (emitIfChanged)
                return BuildChangeLocked(baseRev, originDeviceId, upsertedFiles, deletedPaths);
        }

        return null;
    }

    private void EnumerateFilesRecursiveLocked(
        string currentDir,
        string relativePrefix,
        Dictionary<string, SyncedFileInfo> output)
    {
        DirectoryInfo dirInfo;
        try
        {
            dirInfo = new DirectoryInfo(currentDir);
        }
        catch
        {
            return;
        }

        IEnumerable<FileSystemInfo> children;
        try
        {
            children = dirInfo.EnumerateFileSystemInfos();
        }
        catch
        {
            return;
        }

        foreach (var item in children)
        {
            if (item.Attributes.HasFlag(FileAttributes.ReparsePoint))
                continue;

            var relPath = string.IsNullOrEmpty(relativePrefix)
                ? item.Name
                : $"{relativePrefix}/{item.Name}";

            if (item is DirectoryInfo subDir)
            {
                if (!_options.IncludeSubdirectories)
                    continue;
                if (item.Attributes.HasFlag(FileAttributes.Hidden) || item.Name.StartsWith('.'))
                    continue;
                if (IsIgnoredInternalLocked(relPath, isDirectory: true))
                    continue;
                EnumerateFilesRecursiveLocked(subDir.FullName, relPath, output);
            }
            else if (item is FileInfo file)
            {
                if (TryBuildEntryLocked(file, relPath, out var entry))
                    output[entry.RelativePath] = entry;
            }
        }
    }

    private (SyncDirectoryChange? Change, bool RetryLater) ApplyDirtyPathsLocked(bool emitIfChanged, bool enforceStability)
    {
        var paths = _dirtyPaths.ToList();
        _dirtyPaths.Clear();
        var upsertedPaths = new List<string>();
        var upsertedFiles = new List<SyncedFileInfo>();
        var deletedPaths = new List<string>();
        var retryLater = false;
        var nowUtc = DateTime.UtcNow;

        foreach (var relPath in paths)
        {
            var fullPath = Path.Combine(_directory, relPath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(fullPath))
            {
                _stabilityWatch.Remove(relPath);
                if (_entries.Remove(relPath))
                    deletedPaths.Add(relPath);
                continue;
            }

            if (IsIgnoredInternalLocked(relPath, isDirectory: false))
            {
                _stabilityWatch.Remove(relPath);
                if (_entries.Remove(relPath))
                    deletedPaths.Add(relPath);
                continue;
            }

            try
            {
                // Verify no exclusive writer lock is held.
                using (var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (stream.Length <= 0)
                    {
                        _stabilityWatch.Remove(relPath);
                        if (_entries.Remove(relPath))
                            deletedPaths.Add(relPath);
                        continue;
                    }
                }

                var info = new FileInfo(fullPath);
                if (!TryBuildEntryLocked(info, relPath, out var entry))
                {
                    _stabilityWatch.Remove(relPath);
                    if (_entries.Remove(relPath))
                        deletedPaths.Add(relPath);
                    continue;
                }

                // Write-stability check: if file was just modified and stability window hasn't elapsed,
                // observe it once and wait for size & mtime to settle before advertising to clients.
                if (enforceStability && _options.StabilityWindow > TimeSpan.Zero)
                {
                    var ticks = info.LastWriteTimeUtc.Ticks;
                    var age = nowUtc - info.LastWriteTimeUtc;
                    if (_stabilityWatch.TryGetValue(relPath, out var prevSample))
                    {
                        if (prevSample.Size != info.Length || prevSample.LastWriteTicksUtc != ticks)
                        {
                            _stabilityWatch[relPath] = new StabilitySample(info.Length, ticks, nowUtc);
                            _dirtyPaths.Add(relPath);
                            retryLater = true;
                            continue;
                        }
                        if (nowUtc - prevSample.ObservedUtc < _options.StabilityWindow && age >= TimeSpan.Zero && age < _options.StabilityWindow)
                        {
                            _dirtyPaths.Add(relPath);
                            retryLater = true;
                            continue;
                        }
                        _stabilityWatch.Remove(relPath);
                    }
                    else if (age >= TimeSpan.Zero && age < _options.StabilityWindow)
                    {
                        _stabilityWatch[relPath] = new StabilitySample(info.Length, ticks, nowUtc);
                        _dirtyPaths.Add(relPath);
                        retryLater = true;
                        continue;
                    }
                }

                if (!_entries.TryGetValue(entry.RelativePath, out var prev)
                    || prev.Size != entry.Size
                    || prev.LastModifiedMs != entry.LastModifiedMs
                    || !string.Equals(prev.RelativePath, entry.RelativePath, StringComparison.Ordinal))
                {
                    _entries[entry.RelativePath] = entry;
                    upsertedPaths.Add(entry.RelativePath);
                    upsertedFiles.Add(entry);
                }
            }
            catch (IOException)
            {
                _dirtyPaths.Add(relPath);
                retryLater = true;
            }
            catch (UnauthorizedAccessException)
            {
                _dirtyPaths.Add(relPath);
                retryLater = true;
            }
        }

        if (upsertedPaths.Count > 0 || deletedPaths.Count > 0)
        {
            var baseRev = _revision;
            _revision++;
            AppendDeltaLocked(upsertedPaths, deletedPaths);
            SchedulePersistLocked();
            if (emitIfChanged)
                return (BuildChangeLocked(baseRev, originDeviceId: null, upsertedFiles, deletedPaths), retryLater);
        }

        return (null, retryLater);
    }

    private SyncDirectoryChange BuildChangeLocked(
        long baseRevision,
        string? originDeviceId,
        List<SyncedFileInfo> upsertedFiles,
        List<string> deletedPaths)
    {
        var total = upsertedFiles.Count + deletedPaths.Count;
        var inline = total <= _options.MaxInlineDeltaCount;
        return new SyncDirectoryChange(
            NormalizedDirectory: _directory,
            Revision: _revision,
            BaseRevision: baseRevision,
            OriginDeviceId: originDeviceId,
            HasInlineDelta: inline,
            UpsertedFiles: inline ? upsertedFiles : [],
            DeletedPaths: inline ? deletedPaths : []);
    }

    private void AppendDeltaLocked(List<string> upsertedPaths, List<string> deletedPaths)
    {
        _deltas.Add(new RevisionDelta(_revision, upsertedPaths, deletedPaths));
        var max = Math.Max(1, _options.MaxDeltaHistory);
        if (_deltas.Count > max)
        {
            var drop = _deltas.Count - max;
            _earliestDeltaBaseRevision = _deltas[drop - 1].Revision;
            _deltas.RemoveRange(0, drop);
        }
    }

    private bool IsIgnoredInternalLocked(string relativePath, bool isDirectory)
    {
        if (_options.RespectStIgnore)
            return _ignoreMatcher.IsIgnored(relativePath, isDirectory);
        return StIgnoreMatcher.IsBuiltInIgnoredPath(relativePath);
    }

    private bool TryBuildEntryLocked(FileInfo file, string relativePath, out SyncedFileInfo entry)
    {
        entry = null!;
        if (file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Attributes.HasFlag(FileAttributes.Hidden))
            return false;
        if (file.Name.StartsWith('.'))
            return false;
        if (IsIgnoredInternalLocked(relativePath, isDirectory: false))
            return false;
        if (_options.FileFilter is not null && !_options.FileFilter(relativePath))
            return false;
        if (file.Length <= 0)
            return false;
        var mtimeMs = new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds();
        entry = new SyncedFileInfo(relativePath, file.Length, mtimeMs);
        return true;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _debounceTimer.Dispose();
            _persistTimer.Dispose();
        }

        FlushPersistence();
        DisposeWatcher();
    }
}

/// <summary>Pool of watched sync directories reused across devices and API requests.</summary>
public sealed class SyncDirectoryPool : IDisposable
{
    private readonly SyncDirectoryOptions _options;
    private readonly Lock _poolGate = new();
    private readonly Dictionary<string, SyncDirectoryWatcher> _watchers = new(StringComparer.OrdinalIgnoreCase);

    public SyncDirectoryPool(SyncDirectoryOptions options)
    {
        _options = options;
    }

    public event Action<SyncDirectoryChange>? DirectoryChanged;

    public SyncDirectoryWatcher GetOrWatch(string directory)
    {
        var normalized = SyncPathGuard.NormalizeDirectory(directory);
        lock (_poolGate)
        {
            if (_watchers.TryGetValue(normalized, out var existing))
                return existing;
            var created = new SyncDirectoryWatcher(normalized, _options, change => DirectoryChanged?.Invoke(change));
            _watchers[normalized] = created;
            return created;
        }
    }

    public void PruneUnused(IEnumerable<string> activeDirectories)
    {
        var keep = new HashSet<string>(activeDirectories.Select(SyncPathGuard.NormalizeDirectory), StringComparer.OrdinalIgnoreCase);
        List<SyncDirectoryWatcher> toDispose = [];
        lock (_poolGate)
        {
            foreach (var dir in _watchers.Keys.ToArray())
            {
                if (!keep.Contains(dir))
                {
                    toDispose.Add(_watchers[dir]);
                    _watchers.Remove(dir);
                }
            }
        }
        foreach (var removed in toDispose)
            removed.Dispose();
    }

    public int WatchedCount
    {
        get { lock (_poolGate) return _watchers.Count; }
    }

    public void FlushAll()
    {
        SyncDirectoryWatcher[] snapshot;
        lock (_poolGate)
            snapshot = [.. _watchers.Values];
        foreach (var watcher in snapshot)
            watcher.FlushPersistence();
    }

    public void Dispose()
    {
        SyncDirectoryWatcher[] snapshot;
        lock (_poolGate)
        {
            snapshot = [.. _watchers.Values];
            _watchers.Clear();
        }
        foreach (var watcher in snapshot)
            watcher.Dispose();
    }
}
