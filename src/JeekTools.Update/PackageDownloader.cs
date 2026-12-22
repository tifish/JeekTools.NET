using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;

namespace JeekTools.Update;

/// <summary>
/// Downloads an update ZIP archive across ordered sources (CNB / GitHub), switching away
/// from stalled, slow, or corrupt mirrors, verifies size and SHA-256, and extracts into staging.
/// </summary>
public sealed class PackageDownloader
{
    private readonly UpdateOptions _options;
    private readonly SourceSpeedSelector _selector;
    private readonly Func<HttpClient> _createClient;

    public PackageDownloader(UpdateOptions options, SourceSpeedSelector selector, Func<HttpClient> createClient)
    {
        _options = options;
        _selector = selector;
        _createClient = createClient;
    }

    public async Task<(string StagedExePath, UpdateSource WinnerSource)> DownloadAndStageAsync(
        ReleaseManifest manifest,
        IReadOnlyList<UpdateSource> sources,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (sources.Count == 0)
            throw new ArgumentException("At least one download source is required.", nameof(sources));

        if (Directory.Exists(_options.StagingRoot))
            Directory.Delete(_options.StagingRoot, recursive: true);
        Directory.CreateDirectory(_options.StagingRoot);

        var zipPath = Path.Combine(_options.StagingRoot, "update.zip");
        var extractDir = Path.Combine(_options.StagingRoot, "new");

        var winner = await DownloadVerifiedFileAsync(manifest, sources, zipPath, progress, cancellationToken)
            .ConfigureAwait(false);

        ZipFile.ExtractToDirectory(zipPath, extractDir, overwriteFiles: true);
        TryDeleteFile(zipPath);

        var exePath = Directory.EnumerateFiles(extractDir, _options.AppExeName, SearchOption.AllDirectories).FirstOrDefault()
            ?? throw new InvalidDataException($"Update archive does not contain {_options.AppExeName}.");

        _options.LogInfo?.Invoke($"Staged update {manifest.DisplayVersion} from {winner.Name}: {exePath}");
        return (exePath, winner);
    }

    /// <summary>
    /// Downloads a single release artifact (ZIP or APK) across ordered sources with idle-timeout
    /// and slow-mirror fallback, verifies expected size and SHA-256, and remembers the fastest source.
    /// </summary>
    public async Task<UpdateSource> DownloadVerifiedFileAsync(
        ReleaseManifest manifest,
        IReadOnlyList<UpdateSource> sources,
        string destinationPath,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (sources.Count == 0)
            throw new ArgumentException("At least one download source is required.", nameof(sources));

        var parentDir = Path.GetDirectoryName(Path.GetFullPath(destinationPath));
        if (!string.IsNullOrEmpty(parentDir))
            Directory.CreateDirectory(parentDir);

        var ordered = await _selector.OrderSourcesAsync(sources, cancellationToken).ConfigureAwait(false);

        UpdateSource? winner = null;
        UpdateSource? fastestSlowSource = null;
        double fastestSlowSpeed = 0;
        var hasVerificationMismatch = false;
        var errors = new List<string>();

        for (var i = 0; i <= ordered.Count; i++)
        {
            var isSlowRetry = i == ordered.Count;
            if (isSlowRetry && fastestSlowSource is null)
                break;

            var source = isSlowRetry ? fastestSlowSource! : ordered[i];
            var sourceIndex = isSlowRetry ? FindIndex(ordered, source) : i;
            var minSpeed = ordered.Count > 1 && !isSlowRetry ? _options.MinimumDownloadBytesPerSecond : 0;

            TryDeleteFile(destinationPath);
            if (isSlowRetry)
            {
                _options.LogInfo?.Invoke(
                    $"All update sources were slow; retrying fastest observed ({source.Name}, {fastestSlowSpeed / 1024:0} KB/s) without speed floor.");
            }

            try
            {
                await DownloadFromSourceAsync(
                    source,
                    destinationPath,
                    manifest.Size,
                    minSpeed,
                    sourceIndex,
                    ordered.Count,
                    progress,
                    cancellationToken).ConfigureAwait(false);

                await VerifyArchiveAsync(destinationPath, manifest, cancellationToken).ConfigureAwait(false);
                winner = source;
                break;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                TryDeleteFile(destinationPath);
                throw;
            }
            catch (Exception ex)
            {
                if (ex is PackageVerificationException)
                    hasVerificationMismatch = true;
                if (ex is SlowDownloadException slow && slow.BytesPerSecond > fastestSlowSpeed)
                {
                    fastestSlowSource = source;
                    fastestSlowSpeed = slow.BytesPerSecond;
                }
                errors.Add($"{source.Name}: {ex.Message}");
                _options.LogWarning?.Invoke($"Update download failed from {source.Name}: {ex.Message}", ex);
            }
        }

        if (winner is null)
        {
            TryDeleteFile(destinationPath);
            throw new PackageDownloadFailedException(
                "Update download failed from all sources (" + string.Join("; ", errors) + ").",
                hasVerificationMismatch);
        }

        _selector.RememberPreferred(winner.Name);
        return winner;
    }

    private async Task DownloadFromSourceAsync(
        UpdateSource source,
        string destination,
        long expectedSize,
        long minimumBytesPerSecond,
        int sourceIndex,
        int sourceCount,
        IProgress<UpdateDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        var client = _createClient();
        try
        {
            using var request = UpdateHttp.CreateGetRequest(source.PackageUrl, _options.UserAgent);
            using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            headerCts.CancelAfter(_options.DownloadIdleTimeout);

            using var response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerCts.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"HTTP {(int)response.StatusCode} {response.ReasonPhrase}");

            var contentLength = response.Content.Headers.ContentLength;
            if (expectedSize > 0
                && contentLength is > 0
                && response.Content.Headers.ContentEncoding.Count == 0
                && contentLength.Value != expectedSize)
            {
                throw new PackageVerificationException(
                    $"Package size mismatch: expected {expectedSize}, got {contentLength.Value}.");
            }

            var totalBytes = contentLength ?? (expectedSize > 0 ? expectedSize : null);
            await using var input = await response.Content.ReadAsStreamAsync(headerCts.Token).ConfigureAwait(false);
            await using var output = File.Open(destination, FileMode.Create, FileAccess.Write, FileShare.None);

            var buffer = new byte[256 * 1024];
            long received = 0;
            long windowReceived = 0;
            var stopwatch = Stopwatch.StartNew();
            var speedWindow = Stopwatch.StartNew();
            var lastReport = TimeSpan.FromMilliseconds(-200);

            while (true)
            {
                int read;
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                readCts.CancelAfter(_options.DownloadIdleTimeout);
                try
                {
                    read = await input.ReadAsync(buffer.AsMemory(), readCts.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException(
                        $"No download data received for {_options.DownloadIdleTimeout.TotalSeconds:0} seconds.");
                }

                if (read <= 0)
                    break;

                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                received += read;
                windowReceived += read;

                if (minimumBytesPerSecond > 0 && speedWindow.Elapsed >= _options.SlowDownloadWindow)
                {
                    var windowSpeed = windowReceived / Math.Max(speedWindow.Elapsed.TotalSeconds, 0.001);
                    if (windowSpeed < minimumBytesPerSecond)
                    {
                        throw new SlowDownloadException(
                            windowSpeed,
                            $"Download speed stayed below {minimumBytesPerSecond / 1024} KB/s ({windowSpeed / 1024:0} KB/s).");
                    }
                    windowReceived = 0;
                    speedWindow.Restart();
                }

                if (progress is not null && (stopwatch.Elapsed - lastReport).TotalMilliseconds >= 150)
                {
                    lastReport = stopwatch.Elapsed;
                    var speed = received / Math.Max(stopwatch.Elapsed.TotalSeconds, 0.1);
                    progress.Report(new UpdateDownloadProgress(source.Name, sourceIndex, sourceCount, received, totalBytes, speed));
                }
            }

            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            if (totalBytes is > 0 && received < totalBytes)
                throw new IOException($"Download ended early ({received} of {totalBytes} bytes).");

            var finalSpeed = received / Math.Max(stopwatch.Elapsed.TotalSeconds, 0.1);
            progress?.Report(new UpdateDownloadProgress(source.Name, sourceIndex, sourceCount, received, totalBytes, finalSpeed));
        }
        finally
        {
            UpdateHttp.ReleaseClient(client);
        }
    }

    private static int FindIndex(IReadOnlyList<UpdateSource> list, UpdateSource item)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] == item)
                return i;
        }
        return 0;
    }

    private static async Task VerifyArchiveAsync(string zipPath, ReleaseManifest manifest, CancellationToken cancellationToken)
    {
        var actualSize = new FileInfo(zipPath).Length;
        if (manifest.Size > 0 && actualSize != manifest.Size)
            throw new PackageVerificationException($"Package size mismatch: expected {manifest.Size}, got {actualSize}.");

        if (!string.IsNullOrWhiteSpace(manifest.Sha256))
        {
            await using var stream = File.OpenRead(zipPath);
            var actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
            if (!actual.Equals(manifest.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new PackageVerificationException("Package SHA-256 verification failed.");
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private sealed class SlowDownloadException(double bytesPerSecond, string message) : IOException(message)
    {
        public double BytesPerSecond { get; } = bytesPerSecond;
    }
}

/// <summary>Thrown when a downloaded (or announced via Content-Length) package fails size or SHA-256 verification.</summary>
public sealed class PackageVerificationException(string message) : IOException(message);

/// <summary>Thrown when downloading a verified package fails across all configured update sources.</summary>
public sealed class PackageDownloadFailedException(string message, bool hasVerificationMismatch) : IOException(message)
{
    public bool HasVerificationMismatch { get; } = hasVerificationMismatch;
}
