using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace JeekTools.Update;

/// <summary>Metadata for the locally cached Android companion APK served by the PC.</summary>
public sealed record CompanionPackageRelease(
    string ApplicationId,
    long VersionCode,
    string VersionName,
    long Size,
    string Sha256,
    string Notes,
    string ApkPath);

/// <summary>Outcome of syncing the local companion APK against the online CNB/GitHub release channel.</summary>
public sealed record CompanionSyncResult(
    CompanionPackageRelease Release,
    bool Downloaded,
    string? SourceName);

public sealed class CompanionPackageSyncOptions
{
    public required IReadOnlyList<UpdateSource> Sources { get; init; }
    public required string Directory { get; init; }
    public required string ApplicationId { get; init; }
    public required string ApkFileName { get; init; }
    public string UserAgent { get; init; } = "JeekTools.Update/1.0";
    public string? PreferredSourceCachePath { get; init; }
    public TimeSpan PreferredSourceCacheTtl { get; init; } = TimeSpan.FromDays(7);
    public TimeSpan ManifestTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan NewerManifestGraceWindow { get; init; } = TimeSpan.FromMilliseconds(400);
    public TimeSpan ProbeTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public int ProbeBytes { get; init; } = 1024 * 1024;
    public int ProbeMinUsefulBytes { get; init; } = 64 * 1024;
    public TimeSpan DownloadIdleTimeout { get; init; } = TimeSpan.FromSeconds(25);
    public TimeSpan SlowDownloadWindow { get; init; } = TimeSpan.FromSeconds(10);
    public long MinimumDownloadBytesPerSecond { get; init; } = 256 * 1024;
    public Action<string>? LogInfo { get; init; }
    public Action<string, Exception?>? LogWarning { get; init; }
}

/// <summary>
/// Maintains an up-to-date local copy of the Android companion APK and Gradle-compatible
/// <c>output-metadata.json</c> on the PC, automatically downloading newer versions from CNB/GitHub
/// without ever downgrading a newer locally deployed build.
/// </summary>
public sealed class CompanionPackageSync
{
    private readonly CompanionPackageSyncOptions _options;
    private readonly Func<HttpClient> _createClient;
    private readonly PackageDownloader _downloader;
    private readonly Lock _cacheGate = new();
    private readonly Lock _syncGate = new();
    private readonly List<IProgress<UpdateDownloadProgress>> _progressListeners = [];

    private (DateTime MetaStamp, string ApkPath, DateTime ApkStamp, long ApkLength, CompanionPackageRelease Release)? _cached;
    private Task<CompanionSyncResult>? _inFlight;
    private CancellationTokenSource? _inFlightCts;
    private int _activeWaiters;
    private int _isSyncing;

    public CompanionPackageSync(CompanionPackageSyncOptions options)
        : this(options, UpdateHttp.DefaultClientFactory)
    {
    }

    public CompanionPackageSync(CompanionPackageSyncOptions options, Func<HttpClient> createClient)
    {
        if (options.Sources.Count == 0)
            throw new ArgumentException("At least one update source is required.", nameof(options));

        _options = options;
        _createClient = createClient;

        var updateOptions = new UpdateOptions
        {
            Sources = options.Sources,
            AppExeName = "",
            StagingRoot = options.Directory,
            UserAgent = options.UserAgent,
            PreferredSourceCachePath = options.PreferredSourceCachePath,
            PreferredSourceCacheTtl = options.PreferredSourceCacheTtl,
            ManifestTimeout = options.ManifestTimeout,
            NewerManifestGraceWindow = options.NewerManifestGraceWindow,
            ProbeTimeout = options.ProbeTimeout,
            ProbeBytes = options.ProbeBytes,
            ProbeMinUsefulBytes = options.ProbeMinUsefulBytes,
            DownloadIdleTimeout = options.DownloadIdleTimeout,
            SlowDownloadWindow = options.SlowDownloadWindow,
            MinimumDownloadBytesPerSecond = options.MinimumDownloadBytesPerSecond,
            LogInfo = options.LogInfo,
            LogWarning = options.LogWarning,
        };
        var selector = new SourceSpeedSelector(
            createClient,
            options.UserAgent,
            options.PreferredSourceCachePath,
            options.PreferredSourceCacheTtl,
            options.ProbeTimeout,
            options.ProbeBytes,
            options.ProbeMinUsefulBytes,
            options.LogInfo);
        _downloader = new PackageDownloader(updateOptions, selector, createClient);
    }

    public string Directory => _options.Directory;

    public string MetadataPath => Path.Combine(_options.Directory, "output-metadata.json");

    public IReadOnlyList<UpdateSource> Sources => _options.Sources;

    public bool IsSyncing => Volatile.Read(ref _isSyncing) != 0;

    public string? LastError { get; private set; }

    public DateTimeOffset? LastCheckedAt { get; private set; }

    public UpdateDownloadProgress? LastProgress { get; private set; }

    public event Action? StateChanged;

    /// <summary>Reads the currently deployed local APK and metadata, or returns null when absent/invalid.</summary>
    public CompanionPackageRelease? Current() => ReadFromDirectory(_options.Directory, _cacheGate, ref _cached);

    /// <summary>Reads an APK release directly from any Gradle-compatible Android output directory.</summary>
    public static CompanionPackageRelease? ReadFromDirectory(string directory)
    {
        var gate = new Lock();
        (DateTime, string, DateTime, long, CompanionPackageRelease)? cache = null;
        return ReadFromDirectory(directory, gate, ref cache);
    }

    private static CompanionPackageRelease? ReadFromDirectory(
        string directory,
        Lock gate,
        ref (DateTime MetaStamp, string ApkPath, DateTime ApkStamp, long ApkLength, CompanionPackageRelease Release)? cached)
    {
        var metadataPath = Path.Combine(directory, "output-metadata.json");
        if (!File.Exists(metadataPath))
            return null;

        try
        {
            var metaStamp = File.GetLastWriteTimeUtc(metadataPath);
            lock (gate)
            {
                if (cached is { } c && c.MetaStamp == metaStamp && File.Exists(c.ApkPath))
                {
                    var info = new FileInfo(c.ApkPath);
                    if (info.LastWriteTimeUtc == c.ApkStamp && info.Length == c.ApkLength)
                        return c.Release;
                }
            }

            using var json = JsonDocument.Parse(File.ReadAllText(metadataPath));
            var root = json.RootElement;
            if (!root.TryGetProperty("elements", out var elements)
                || elements.ValueKind != JsonValueKind.Array
                || elements.GetArrayLength() == 0)
            {
                return null;
            }

            var element = elements[0];
            var outputFile = element.TryGetProperty("outputFile", out var ofEl) ? ofEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(outputFile))
                return null;

            var fullDir = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var apkPath = Path.GetFullPath(Path.Combine(fullDir, outputFile));
            if (!apkPath.StartsWith(fullDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return null;
            if (!File.Exists(apkPath))
                return null;

            var fileInfo = new FileInfo(apkPath);
            var apkStamp = fileInfo.LastWriteTimeUtc;
            var apkLength = fileInfo.Length;

            string sha256;
            using (var stream = File.OpenRead(apkPath))
                sha256 = Convert.ToHexStringLower(SHA256.HashData(stream));

            var appId = root.TryGetProperty("applicationId", out var appEl) ? appEl.GetString() ?? "" : "";
            var versionCode = element.TryGetProperty("versionCode", out var vcEl) ? vcEl.GetInt64() : 0L;
            var versionName = element.TryGetProperty("versionName", out var vnEl) ? vnEl.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(versionName) && versionCode > 0)
                versionName = $"v{versionCode}";
            var notes = element.TryGetProperty("notes", out var notesEl) ? notesEl.GetString() ?? "" : "";

            var release = new CompanionPackageRelease(appId, versionCode, versionName, apkLength, sha256, notes, apkPath);
            lock (gate)
                cached = (metaStamp, apkPath, apkStamp, apkLength, release);
            return release;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or IndexOutOfRangeException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Ensures the local companion APK is at least as new as the latest online release.
    /// Concurrent callers share a single in-flight check/download.
    /// </summary>
    public async Task<CompanionSyncResult> SyncLatestAsync(
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        Task<CompanionSyncResult> task;
        CancellationTokenSource? startedCts = null;
        var startedNew = false;

        lock (_syncGate)
        {
            if (progress is not null)
                _progressListeners.Add(progress);

            _activeWaiters++;
            if (_inFlight is { IsCompleted: false } running)
            {
                task = running;
                startedCts = _inFlightCts;
            }
            else
            {
                Volatile.Write(ref _isSyncing, 1);
                LastError = null;
                LastProgress = null;
                startedCts = new CancellationTokenSource();
                _inFlightCts = startedCts;
                task = _inFlight = RunSyncCoreAsync(startedCts.Token);
                startedNew = true;
            }
        }

        if (startedNew)
            NotifyChanged();

        try
        {
            return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            CancellationTokenSource? ctsToCancel = null;
            lock (_syncGate)
            {
                if (progress is not null)
                    _progressListeners.Remove(progress);

                if (_activeWaiters > 0)
                    _activeWaiters--;

                if (_activeWaiters == 0 && ReferenceEquals(_inFlightCts, startedCts) && !task.IsCompleted)
                    ctsToCancel = startedCts;
            }

            if (ctsToCancel is not null)
            {
                try { ctsToCancel.Cancel(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private async Task<CompanionSyncResult> RunSyncCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            var (manifest, manifestSource) = await ManifestClient.FetchLatestAsync(
                _options.Sources,
                _createClient,
                _options.UserAgent,
                _options.ManifestTimeout,
                _options.NewerManifestGraceWindow,
                cancellationToken).ConfigureAwait(false);

            LastCheckedAt = DateTimeOffset.UtcNow;

            var existing = Current();
            if (existing is not null && existing.VersionCode >= manifest.Version)
            {
                _options.LogInfo?.Invoke(
                    $"Companion APK is up to date (local v{existing.VersionCode} >= remote v{manifest.Version} from {manifestSource.Name}).");
                return new CompanionSyncResult(existing, Downloaded: false, SourceName: null);
            }

            System.IO.Directory.CreateDirectory(_options.Directory);
            var targetApkPath = Path.Combine(_options.Directory, _options.ApkFileName);
            var partApkPath = targetApkPath + ".part";
            var forwardProgress = new Progress<UpdateDownloadProgress>(ReportProgress);

            UpdateSource winner;
            try
            {
                winner = await _downloader.DownloadVerifiedFileAsync(
                    manifest,
                    _options.Sources,
                    partApkPath,
                    forwardProgress,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (PackageDownloadFailedException ex) when (ex.HasVerificationMismatch)
            {
                var (freshManifest, freshSource) = await ManifestClient.FetchLatestAsync(
                    _options.Sources,
                    _createClient,
                    _options.UserAgent,
                    _options.ManifestTimeout,
                    _options.NewerManifestGraceWindow,
                    cancellationToken).ConfigureAwait(false);

                if (freshManifest.Version < manifest.Version
                    || (freshManifest.Version == manifest.Version
                        && freshManifest.Size == manifest.Size
                        && string.Equals(freshManifest.Sha256, manifest.Sha256, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(freshManifest.FileName, manifest.FileName, StringComparison.Ordinal)))
                {
                    throw;
                }

                if (existing is not null && existing.VersionCode >= freshManifest.Version)
                {
                    _options.LogInfo?.Invoke(
                        $"Companion APK is up to date (local v{existing.VersionCode} >= refreshed remote v{freshManifest.Version} from {freshSource.Name}).");
                    return new CompanionSyncResult(existing, Downloaded: false, SourceName: null);
                }

                _options.LogInfo?.Invoke(
                    $"Retrying companion APK download with refreshed manifest: {manifest.DisplayVersion} -> {freshManifest.DisplayVersion} (size {freshManifest.Size}).");
                manifest = freshManifest;
                winner = await _downloader.DownloadVerifiedFileAsync(
                    manifest,
                    _options.Sources,
                    partApkPath,
                    forwardProgress,
                    cancellationToken).ConfigureAwait(false);
            }

            string sha256;
            if (!string.IsNullOrWhiteSpace(manifest.Sha256))
            {
                sha256 = manifest.Sha256.ToLowerInvariant();
            }
            else
            {
                await using var stream = File.OpenRead(partApkPath);
                sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
            }

            File.Move(partApkPath, targetApkPath, overwrite: true);
            WriteOutputMetadataAtomic(MetadataPath, _options.ApplicationId, manifest, _options.ApkFileName, sha256);

            if (existing is not null
                && !string.Equals(Path.GetFullPath(existing.ApkPath), Path.GetFullPath(targetApkPath), StringComparison.OrdinalIgnoreCase))
            {
                try { if (File.Exists(existing.ApkPath)) File.Delete(existing.ApkPath); } catch { }
            }

            lock (_cacheGate)
                _cached = null;

            var updated = Current() ?? throw new IOException("Failed to read updated companion APK metadata after download.");
            _options.LogInfo?.Invoke($"Synced companion APK v{updated.VersionCode} ({updated.Size} bytes) from {winner.Name}.");
            return new CompanionSyncResult(updated, Downloaded: true, SourceName: winner.Name);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            _options.LogWarning?.Invoke($"Companion APK sync failed: {ex.Message}", ex);
            throw;
        }
        finally
        {
            CancellationTokenSource? ctsToDispose;
            lock (_syncGate)
            {
                Volatile.Write(ref _isSyncing, 0);
                LastProgress = null;
                ctsToDispose = _inFlightCts;
                _inFlightCts = null;
                _inFlight = null;
            }
            ctsToDispose?.Dispose();
            NotifyChanged();
        }
    }

    private void ReportProgress(UpdateDownloadProgress progress)
    {
        LastProgress = progress;
        IProgress<UpdateDownloadProgress>[] listeners;
        lock (_syncGate)
            listeners = _progressListeners.ToArray();
        foreach (var listener in listeners)
            listener.Report(progress);
        NotifyChanged();
    }

    private void NotifyChanged() => StateChanged?.Invoke();

    private static void WriteOutputMetadataAtomic(
        string metadataPath,
        string applicationId,
        ReleaseManifest manifest,
        string outputFileName,
        string sha256)
    {
        var tempPath = metadataPath + ".part";
        using (var ms = new MemoryStream())
        {
            using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartObject();
                writer.WriteNumber("version", 3);
                writer.WriteStartObject("artifactType");
                writer.WriteString("type", "APK");
                writer.WriteString("kind", "Directory");
                writer.WriteEndObject();
                writer.WriteString("applicationId", applicationId);
                writer.WriteString("variantName", "release");
                writer.WriteStartArray("elements");
                writer.WriteStartObject();
                writer.WriteString("type", "SINGLE");
                writer.WriteStartArray("filters");
                writer.WriteEndArray();
                writer.WriteStartArray("attributes");
                writer.WriteEndArray();
                writer.WriteNumber("versionCode", manifest.Version);
                writer.WriteString("versionName", string.IsNullOrWhiteSpace(manifest.DisplayVersion) ? $"v{manifest.Version}" : manifest.DisplayVersion);
                writer.WriteString("outputFile", outputFileName);
                writer.WriteString("sha256", sha256);
                if (!string.IsNullOrWhiteSpace(manifest.Notes))
                    writer.WriteString("notes", manifest.Notes);
                writer.WriteEndObject();
                writer.WriteEndArray();
                writer.WriteString("elementType", "File");
                writer.WriteEndObject();
            }

            File.WriteAllBytes(tempPath, ms.ToArray());
        }

        File.Move(tempPath, metadataPath, overwrite: true);
    }
}
