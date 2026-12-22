namespace JeekTools.Update;

/// <summary>
/// High-level auto-update client combining fixed-URL JSON manifest checks, CNB/GitHub speed selection,
/// verified package download/staging, and EXE self-replacement.
/// </summary>
public sealed class AppUpdateClient
{
    private readonly UpdateOptions _options;
    private readonly Func<HttpClient> _createClient;
    private readonly SourceSpeedSelector _selector;
    private readonly PackageDownloader _downloader;

    public AppUpdateClient(UpdateOptions options)
        : this(options, UpdateHttp.DefaultClientFactory)
    {
    }

    public AppUpdateClient(UpdateOptions options, Func<HttpClient> createClient)
    {
        _options = options;
        _createClient = createClient;
        _selector = new SourceSpeedSelector(
            createClient,
            options.UserAgent,
            options.PreferredSourceCachePath,
            options.PreferredSourceCacheTtl,
            options.ProbeTimeout,
            options.ProbeBytes,
            options.ProbeMinUsefulBytes,
            options.LogInfo);
        _downloader = new PackageDownloader(options, _selector, createClient);
    }

    public int CurrentVersion => _options.CurrentVersion ?? UpdateVersion.ReadEntryAssemblyMajor();

    public bool IsDevVersion => UpdateVersion.IsDevVersion(CurrentVersion);

    public IReadOnlyList<UpdateSource> Sources => _options.Sources;

    public string? PreferredSourceName => _selector.GetPreferredSourceName();

    /// <summary>
    /// Checks configured sources in parallel for a newer release manifest.
    /// Returns null when disabled, up to date, or (unless <paramref name="allowDevCheck"/> is true) running a dev build.
    /// Network or parse failures across all sources throw <see cref="HttpRequestException"/>.
    /// </summary>
    public async Task<UpdateCheckResult?> CheckAsync(bool allowDevCheck = false, CancellationToken cancellationToken = default)
    {
        if (_options.Disabled)
            return null;

        var localVersion = CurrentVersion;
        if (!allowDevCheck && UpdateVersion.IsDevVersion(localVersion))
            return null;

        var (manifest, manifestSource) = await FetchManifestAsync(cancellationToken).ConfigureAwait(false);

        if (manifest.Version <= localVersion)
            return null;

        return new UpdateCheckResult(manifest, manifestSource, _options.Sources);
    }

    /// <summary>Read-only connectivity probe, independent of local version and install eligibility.</summary>
    public Task<(ReleaseManifest Manifest, UpdateSource Source)> FetchManifestAsync(CancellationToken cancellationToken = default)
        => ManifestClient.FetchLatestAsync(
            _options.Sources,
            _createClient,
            _options.UserAgent,
            _options.ManifestTimeout,
            _options.NewerManifestGraceWindow,
            cancellationToken,
            _options.ManifestRetryDelays);

    /// <summary>
    /// Downloads the update package using the fastest source (with automatic fallback),
    /// verifies size and SHA-256, extracts to staging, and returns the path to the new executable.
    /// Automatically refreshes a stale cached manifest before downloading and retries once on
    /// verification mismatch if a newer release overwrote the fixed channel mid-download.
    /// </summary>
    public Task<(string StagedExePath, UpdateSource WinnerSource)> DownloadAndStageAsync(
        UpdateCheckResult check,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        DownloadAndStageAsync(check, progress, onManifestRefreshed: null, cancellationToken);

    /// <summary>
    /// Downloads the update package using the fastest source (with automatic fallback),
    /// invoking <paramref name="onManifestRefreshed"/> whenever a newer manifest replaces a stale one.
    /// </summary>
    public async Task<(string StagedExePath, UpdateSource WinnerSource)> DownloadAndStageAsync(
        UpdateCheckResult check,
        IProgress<UpdateDownloadProgress>? progress,
        Action<UpdateCheckResult>? onManifestRefreshed,
        CancellationToken cancellationToken = default)
    {
        var active = check;
        var refreshed = await TryRefreshCheckAsync(active, cancellationToken).ConfigureAwait(false);
        if (refreshed is not null)
        {
            _options.LogInfo?.Invoke(
                $"Refreshed update manifest before download: {active.Manifest.DisplayVersion} -> {refreshed.Manifest.DisplayVersion} (size {refreshed.Manifest.Size}).");
            active = refreshed;
            onManifestRefreshed?.Invoke(active);
        }

        try
        {
            return await _downloader.DownloadAndStageAsync(active.Manifest, active.Sources, progress, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (PackageDownloadFailedException ex) when (ex.HasVerificationMismatch)
        {
            var latest = await TryRefreshCheckAsync(active, cancellationToken).ConfigureAwait(false);
            if (latest is null)
                throw;

            _options.LogInfo?.Invoke(
                $"Retrying update download with refreshed manifest: {active.Manifest.DisplayVersion} -> {latest.Manifest.DisplayVersion} (size {latest.Manifest.Size}).");
            active = latest;
            onManifestRefreshed?.Invoke(active);
            return await _downloader.DownloadAndStageAsync(active.Manifest, active.Sources, progress, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task<UpdateCheckResult?> TryRefreshCheckAsync(UpdateCheckResult current, CancellationToken cancellationToken)
    {
        if (current.Sources.Count == 0)
            return null;

        try
        {
            var (manifest, source) = await ManifestClient.FetchLatestAsync(
                current.Sources,
                _createClient,
                _options.UserAgent,
                _options.ManifestTimeout,
                _options.NewerManifestGraceWindow,
                cancellationToken,
                _options.ManifestRetryDelays).ConfigureAwait(false);

            if (!IsUpdatedManifest(current.Manifest, manifest))
                return null;

            return new UpdateCheckResult(manifest, source, current.Sources);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _options.LogWarning?.Invoke($"Failed to refresh update manifest before download: {ex.Message}", ex);
            return null;
        }
    }

    internal static bool IsUpdatedManifest(ReleaseManifest current, ReleaseManifest candidate)
    {
        if (candidate.Version > current.Version)
            return true;
        if (candidate.Version < current.Version)
            return false;
        return candidate.Size != current.Size
            || !string.Equals(candidate.Sha256, current.Sha256, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(candidate.FileName, current.FileName, StringComparison.Ordinal);
    }

    public void LaunchApplyUpdate(string stagedExePath, string targetAppDir) =>
        SelfUpdateApplier.LaunchApplyUpdate(stagedExePath, targetAppDir);

    public void CleanUp(string currentAppDir) =>
        SelfUpdateApplier.CleanUpStaging(_options.StagingRoot, currentAppDir);
}
