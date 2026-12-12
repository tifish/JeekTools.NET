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
        : this(options, () => new HttpClient { Timeout = Timeout.InfiniteTimeSpan })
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
    /// </summary>
    public Task<(string StagedExePath, UpdateSource WinnerSource)> DownloadAndStageAsync(
        UpdateCheckResult check,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return _downloader.DownloadAndStageAsync(check.Manifest, check.Sources, progress, cancellationToken);
    }

    public void LaunchApplyUpdate(string stagedExePath, string targetAppDir) =>
        SelfUpdateApplier.LaunchApplyUpdate(stagedExePath, targetAppDir);

    public void CleanUp(string currentAppDir) =>
        SelfUpdateApplier.CleanUpStaging(_options.StagingRoot, currentAppDir);
}
