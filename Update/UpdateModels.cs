namespace JeekTools.Update;

/// <summary>
/// Parsed fixed-URL release manifest (<c>latest.json</c> / <c>desktop-latest.json</c>).
/// Comparison always uses <see cref="Version"/> (a single monotonic integer such as the Git commit count),
/// decoupled from <see cref="DisplayVersion"/> and <see cref="Tag"/>.
/// </summary>
public sealed record ReleaseManifest(
    int Version,
    string DisplayVersion,
    string Tag,
    string FileName,
    long Size,
    string? Sha256,
    string Notes,
    string? Commit = null);

/// <summary>A fixed-URL release download mirror (CNB or GitHub).</summary>
public sealed record UpdateSource(
    string Name,
    string ManifestUrl,
    string PackageUrl);

/// <summary>Result of checking update sources for a newer build.</summary>
public sealed record UpdateCheckResult(
    ReleaseManifest Manifest,
    UpdateSource ManifestSource,
    IReadOnlyList<UpdateSource> Sources);

/// <summary>Progress reported while downloading an update archive.</summary>
public sealed record UpdateDownloadProgress(
    string SourceName,
    int SourceIndex,
    int SourceCount,
    long ReceivedBytes,
    long? TotalBytes,
    double BytesPerSecond);

/// <summary>Outcome of probing one mirror's download throughput.</summary>
public sealed record SourceProbeResult(
    UpdateSource Source,
    bool Ok,
    double BytesPerSecond,
    long Bytes,
    bool TimedOut);

public static class UpdateSources
{
    public const string CnbName = "CNB";
    public const string GitHubName = "GitHub";

    /// <summary>
    /// Builds the fixed-URL CNB + GitHub release source pair for a repository channel.
    /// </summary>
    public static IReadOnlyList<UpdateSource> ForGitHubAndCnb(
        string githubRepo,
        string cnbRepo,
        string releaseTag,
        string manifestFileName,
        string packageFileName)
    {
        var gh = githubRepo.Trim('/');
        var cnb = cnbRepo.Trim('/');
        var tag = Uri.EscapeDataString(releaseTag);
        var manifest = Uri.EscapeDataString(manifestFileName);
        var pkg = Uri.EscapeDataString(packageFileName);

        return
        [
            new UpdateSource(
                CnbName,
                $"https://cnb.cool/{cnb}/-/releases/download/{tag}/{manifest}",
                $"https://cnb.cool/{cnb}/-/releases/download/{tag}/{pkg}"),
            new UpdateSource(
                GitHubName,
                $"https://github.com/{gh}/releases/download/{tag}/{manifest}",
                $"https://github.com/{gh}/releases/download/{tag}/{pkg}"),
        ];
    }

    public static string GitHubReleasesPage(string githubRepo, string releaseTag = "latest")
    {
        var gh = githubRepo.Trim('/');
        return $"https://github.com/{gh}/releases/tag/{Uri.EscapeDataString(releaseTag)}";
    }

    public static string CnbReleasesPage(string cnbRepo, string releaseTag = "latest")
    {
        var cnb = cnbRepo.Trim('/');
        return $"https://cnb.cool/{cnb}/-/releases/tag/{Uri.EscapeDataString(releaseTag)}";
    }
}

public sealed class UpdateOptions
{
    /// <summary>Ordered candidate sources (CNB and GitHub).</summary>
    public required IReadOnlyList<UpdateSource> Sources { get; init; }

    /// <summary>Main executable name inside the update archive (e.g. "JeekMusic.exe").</summary>
    public required string AppExeName { get; init; }

    /// <summary>Directory used to download and extract the staged package.</summary>
    public required string StagingRoot { get; init; }

    public string UserAgent { get; init; } = "JeekTools.Update/1.0";

    /// <summary>
    /// Current build number. Defaults to the entry assembly's Major version.
    /// Values &lt;= 0 indicate a local development build.
    /// </summary>
    public int? CurrentVersion { get; init; }

    /// <summary>Disables update checks and installs when true.</summary>
    public bool Disabled { get; init; }

    /// <summary>Optional path for persisting the fastest download source across launches.</summary>
    public string? PreferredSourceCachePath { get; init; }

    public TimeSpan PreferredSourceCacheTtl { get; init; } = TimeSpan.FromDays(7);

    public TimeSpan ManifestTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Per-source delays before successive retries of transient manifest failures.</summary>
    public IReadOnlyList<TimeSpan> ManifestRetryDelays { get; init; } = [];

    /// <summary>
    /// After the first valid manifest arrives, wait briefly for remaining sources so a
    /// slightly fresher mirror (e.g. during post-release sync) can win without slowing down checks.
    /// </summary>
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
