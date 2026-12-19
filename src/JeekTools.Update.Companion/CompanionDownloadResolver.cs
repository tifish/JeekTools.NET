using System.Diagnostics;
using Net.Codecrete.QrCodeGenerator;

namespace JeekTools.Update;

/// <summary>Real-time probe status for one candidate download mirror.</summary>
public sealed record CompanionSourceProbeStatus(
    string SourceName,
    string State,
    bool Ok,
    double BytesPerSecond,
    long Bytes,
    bool TimedOut,
    string? Error = null);

/// <summary>Progress snapshot emitted while probing CNB and GitHub mirrors.</summary>
public sealed record CompanionDownloadProbeProgress(
    string Phase,
    int CompletedSources,
    int TotalSources,
    IReadOnlyList<CompanionSourceProbeStatus> Sources,
    ReleaseManifest? Manifest);

/// <summary>Final mirror selection and optional manifest metadata for companion/mobile QR downloads.</summary>
public sealed record CompanionDownloadResolution(
    UpdateSource Recommended,
    IReadOnlyList<UpdateSource> Sources,
    IReadOnlyList<CompanionSourceProbeStatus> Probes,
    ReleaseManifest? Manifest,
    bool AnyReachable)
{
    public byte[] EncodeRecommendedQrPng(int scale = 6, int border = 4) =>
        CompanionDownloadResolver.EncodeQrPng(Recommended.PackageUrl, scale, border);
}

/// <summary>
/// Resolves the fastest companion/mobile package mirror (Tencent CNB vs GitHub) with live
/// progress updates and encodes the chosen fixed download URL into a PNG QR code.
/// </summary>
public sealed class CompanionDownloadResolver
{
    private readonly IReadOnlyList<UpdateSource> _sources;
    private readonly Func<HttpClient> _createClient;
    private readonly string _userAgent;
    private readonly TimeSpan _probeTimeout;
    private readonly int _probeBytes;
    private readonly int _minUsefulBytes;

    private static readonly HttpClient SharedClient = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    public CompanionDownloadResolver(
        IReadOnlyList<UpdateSource> sources,
        string userAgent = "JeekTools.Update/1.0",
        TimeSpan? probeTimeout = null,
        int probeBytes = 512 * 1024,
        int minUsefulBytes = 32 * 1024)
        : this(
            sources,
            static () => SharedClient,
            userAgent,
            probeTimeout,
            probeBytes,
            minUsefulBytes)
    {
    }

    public CompanionDownloadResolver(
        IReadOnlyList<UpdateSource> sources,
        Func<HttpClient> createClient,
        string userAgent = "JeekTools.Update/1.0",
        TimeSpan? probeTimeout = null,
        int probeBytes = 512 * 1024,
        int minUsefulBytes = 32 * 1024)
    {
        if (sources.Count == 0)
            throw new ArgumentException("At least one download source is required.", nameof(sources));

        _sources = sources;
        _createClient = createClient;
        _userAgent = userAgent;
        _probeTimeout = probeTimeout ?? TimeSpan.FromMilliseconds(3500);
        _probeBytes = Math.Max(probeBytes, 32 * 1024);
        _minUsefulBytes = Math.Clamp(minUsefulBytes, 1024, _probeBytes);
    }

    public IReadOnlyList<UpdateSource> Sources => _sources;

    public static byte[] EncodeQrPng(string url, int scale = 6, int border = 4) =>
        QrCode.EncodeText(url, QrCode.Ecc.Medium).ToPngBitmap(scale, border);

    public static string SourceDisplayName(string sourceName) => sourceName switch
    {
        UpdateSources.CnbName => "腾讯 CNB",
        UpdateSources.GitHubName => "GitHub",
        _ => sourceName,
    };

    public async Task<CompanionDownloadResolution> ResolveAsync(
        IProgress<CompanionDownloadProbeProgress>? progress = null,
        bool probe = true,
        CancellationToken cancellationToken = default)
    {
        if (!probe)
        {
            var skipped = _sources
                .Select(s => new CompanionSourceProbeStatus(s.Name, "skipped", false, 0, 0, false))
                .ToArray();
            return new CompanionDownloadResolution(_sources[0], _sources, skipped, Manifest: null, AnyReachable: false);
        }

        var gate = new Lock();
        var statuses = _sources
            .Select(s => new CompanionSourceProbeStatus(s.Name, "probing", false, 0, 0, false))
            .ToArray();
        ReleaseManifest? manifest = null;
        var completed = 0;
        var finished = false;

        void Report(string phase)
        {
            if (progress is null)
                return;

            CompanionSourceProbeStatus[] snapshot;
            ReleaseManifest? currentManifest;
            int doneCount;
            lock (gate)
            {
                if (finished && phase != "ready")
                    return;
                snapshot = statuses.ToArray();
                currentManifest = manifest;
                doneCount = completed;
            }

            progress.Report(new CompanionDownloadProbeProgress(phase, doneCount, _sources.Count, snapshot, currentManifest));
        }

        Report("probing");

        using var manifestCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var manifestTask = Task.Run(async () =>
        {
            try
            {
                var (fetched, _) = await ManifestClient.FetchLatestAsync(
                    _sources,
                    _createClient,
                    _userAgent,
                    TimeSpan.FromSeconds(4),
                    TimeSpan.FromMilliseconds(300),
                    manifestCts.Token).ConfigureAwait(false);
                lock (gate) { manifest = fetched; }
                Report("probing");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Manifest metadata is optional when fixed package URLs are already known.
            }
        }, manifestCts.Token);

        var probeTasks = _sources.Select((source, index) => Task.Run(async () =>
        {
            var result = await ProbeSourceAsync(source, cancellationToken).ConfigureAwait(false);
            lock (gate)
            {
                statuses[index] = result;
                completed++;
            }
            Report(completed < _sources.Count ? "probing" : "selecting");
        }, cancellationToken)).ToArray();

        await Task.WhenAll(probeTasks).ConfigureAwait(false);
        try { await manifestTask.WaitAsync(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false); }
        catch (TimeoutException) { manifestCts.Cancel(); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }

        CompanionSourceProbeStatus[] finalStatuses;
        ReleaseManifest? finalManifest;
        lock (gate)
        {
            finished = true;
            finalStatuses = statuses.ToArray();
            finalManifest = manifest;
        }

        var winnerIndex = SelectWinnerIndex(finalStatuses);
        var anyReachable = finalStatuses.Any(s => s.Ok || s.Bytes > 0);
        Report("ready");

        return new CompanionDownloadResolution(
            Recommended: _sources[winnerIndex],
            Sources: _sources,
            Probes: finalStatuses,
            Manifest: finalManifest,
            AnyReachable: anyReachable);
    }

    private static int SelectWinnerIndex(IReadOnlyList<CompanionSourceProbeStatus> statuses)
    {
        var bestOk = statuses
            .Select((s, index) => (Status: s, Index: index))
            .Where(x => x.Status.Ok)
            .OrderByDescending(x => x.Status.BytesPerSecond)
            .ThenBy(x => x.Index)
            .FirstOrDefault();
        if (bestOk.Status is not null)
            return bestOk.Index;

        var bestPartial = statuses
            .Select((s, index) => (Status: s, Index: index))
            .Where(x => x.Status.Bytes > 0)
            .OrderByDescending(x => x.Status.Bytes)
            .ThenBy(x => x.Index)
            .FirstOrDefault();
        if (bestPartial.Status is not null)
            return bestPartial.Index;

        return 0;
    }

    private async Task<CompanionSourceProbeStatus> ProbeSourceAsync(UpdateSource source, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        long total = 0;
        var timedOut = false;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_probeTimeout);

        var client = _createClient();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, source.PackageUrl);
            if (!string.IsNullOrWhiteSpace(_userAgent))
                request.Headers.UserAgent.ParseAdd(_userAgent);

            using var response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new CompanionSourceProbeStatus(
                    source.Name,
                    "failed",
                    Ok: false,
                    BytesPerSecond: 0,
                    Bytes: 0,
                    TimedOut: false,
                    Error: $"HTTP {(int)response.StatusCode}");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            var buffer = new byte[Math.Min(64 * 1024, _probeBytes)];
            while (total < _probeBytes)
            {
                var toRead = (int)Math.Min(buffer.Length, _probeBytes - total);
                var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), timeoutCts.Token).ConfigureAwait(false);
                if (read <= 0)
                    break;
                total += read;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            timedOut = true;
        }
        catch (Exception ex)
        {
            return new CompanionSourceProbeStatus(
                source.Name,
                "failed",
                Ok: false,
                BytesPerSecond: 0,
                Bytes: total,
                TimedOut: false,
                Error: ex.Message);
        }
        finally
        {
            if (!ReferenceEquals(client, SharedClient))
                client.Dispose();
        }

        var elapsedSec = Math.Max(stopwatch.Elapsed.TotalSeconds, 0.001);
        var ok = total >= _minUsefulBytes;
        var speed = total > 0 ? total / elapsedSec : 0;
        return new CompanionSourceProbeStatus(
            source.Name,
            ok ? "done" : "failed",
            Ok: ok,
            BytesPerSecond: ok ? speed : 0,
            Bytes: total,
            TimedOut: timedOut,
            Error: ok ? null : (timedOut ? "timeout" : "too_slow"));
    }
}
