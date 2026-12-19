using System.Diagnostics;
using System.Text.Json;

namespace JeekTools.Update;

/// <summary>
/// Orders download sources (CNB vs GitHub) by remembered preference or a short parallel
/// throughput probe, so users automatically download from whichever mirror is faster.
/// </summary>
public sealed class SourceSpeedSelector
{
    private readonly Lock _gate = new();
    private readonly Func<HttpClient> _createClient;
    private readonly string _userAgent;
    private readonly string? _cachePath;
    private readonly TimeSpan _cacheTtl;
    private readonly TimeSpan _probeTimeout;
    private readonly int _probeBytes;
    private readonly int _minUsefulBytes;
    private readonly Action<string>? _logInfo;

    private string? _preferredSourceName;
    private DateTime _preferredExpiresUtc = DateTime.MinValue;

    public SourceSpeedSelector(
        Func<HttpClient> createClient,
        string userAgent,
        string? cachePath = null,
        TimeSpan? cacheTtl = null,
        TimeSpan? probeTimeout = null,
        int probeBytes = 1024 * 1024,
        int minUsefulBytes = 64 * 1024,
        Action<string>? logInfo = null)
    {
        _createClient = createClient;
        _userAgent = userAgent;
        _cachePath = cachePath;
        _cacheTtl = cacheTtl ?? TimeSpan.FromDays(7);
        _probeTimeout = probeTimeout ?? TimeSpan.FromSeconds(3);
        _probeBytes = Math.Max(probeBytes, 64 * 1024);
        _minUsefulBytes = Math.Clamp(minUsefulBytes, 1024, _probeBytes);
        _logInfo = logInfo;
        LoadCache();
    }

    public string? GetPreferredSourceName()
    {
        lock (_gate)
        {
            return DateTime.UtcNow < _preferredExpiresUtc ? _preferredSourceName : null;
        }
    }

    public void RememberPreferred(string sourceName)
    {
        if (string.IsNullOrWhiteSpace(sourceName))
            return;

        var expires = DateTime.UtcNow.Add(_cacheTtl);
        lock (_gate)
        {
            _preferredSourceName = sourceName;
            _preferredExpiresUtc = expires;
        }
        SaveCache(sourceName, expires);
    }

    public void ClearPreferred()
    {
        lock (_gate)
        {
            _preferredSourceName = null;
            _preferredExpiresUtc = DateTime.MinValue;
        }
        if (!string.IsNullOrWhiteSpace(_cachePath))
        {
            try { if (File.Exists(_cachePath)) File.Delete(_cachePath); } catch { }
        }
    }

    /// <summary>
    /// Returns sources ordered with the preferred/fastest mirror first.
    /// When no fresh cached preference exists and more than one source is configured,
    /// runs a short parallel throughput probe against each source's package URL.
    /// </summary>
    public async Task<IReadOnlyList<UpdateSource>> OrderSourcesAsync(
        IReadOnlyList<UpdateSource> sources,
        CancellationToken cancellationToken = default)
    {
        if (sources.Count <= 1)
            return sources;

        var preferred = GetPreferredSourceName();
        if (preferred is not null && sources.Any(s => string.Equals(s.Name, preferred, StringComparison.OrdinalIgnoreCase)))
        {
            _logInfo?.Invoke($"Using cached fastest update source: {preferred}");
            return PutFirst(sources, preferred);
        }

        var results = await ProbeAllAsync(sources, cancellationToken).ConfigureAwait(false);
        foreach (var r in results)
        {
            _logInfo?.Invoke(
                $"Update source probe: {r.Source.Name}, ok={r.Ok}, bytes={r.Bytes}, speed={r.BytesPerSecond / 1024:0} KB/s, timedOut={r.TimedOut}");
        }

        var best = results
            .Where(r => r.Ok)
            .OrderByDescending(r => r.BytesPerSecond)
            .FirstOrDefault();

        if (best is null)
            return sources;

        RememberPreferred(best.Source.Name);
        return PutFirst(sources, best.Source.Name);
    }

    public async Task<SourceProbeResult[]> ProbeAllAsync(
        IReadOnlyList<UpdateSource> sources,
        CancellationToken cancellationToken = default)
    {
        return await Task.WhenAll(sources.Select(s => ProbeOneAsync(s, cancellationToken))).ConfigureAwait(false);
    }

    private async Task<SourceProbeResult> ProbeOneAsync(UpdateSource source, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        long total = 0;
        var timedOut = false;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(_probeTimeout);

        var client = _createClient();
        try
        {
            using var request = UpdateHttp.CreateGetRequest(source.PackageUrl, _userAgent);
            using var response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            var buffer = new byte[Math.Min(64 * 1024, _probeBytes)];
            while (total < _probeBytes)
            {
                var toRead = (int)Math.Min(buffer.Length, _probeBytes - total);
                var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), cts.Token).ConfigureAwait(false);
                if (read <= 0)
                    break;
                total += read;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            timedOut = true;
        }
        catch
        {
            return new SourceProbeResult(source, false, 0, total, false);
        }
        finally
        {
            UpdateHttp.ReleaseClient(client);
        }

        var ok = total >= _minUsefulBytes;
        var speed = ok ? total / Math.Max(stopwatch.Elapsed.TotalSeconds, 0.001) : 0;
        return new SourceProbeResult(source, ok, speed, total, timedOut);
    }

    private static IReadOnlyList<UpdateSource> PutFirst(IReadOnlyList<UpdateSource> sources, string firstName)
    {
        return sources
            .OrderBy(s => string.Equals(s.Name, firstName, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ToArray();
    }

    private void LoadCache()
    {
        if (string.IsNullOrWhiteSpace(_cachePath) || !File.Exists(_cachePath))
            return;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(_cachePath));
            var root = doc.RootElement;
            if (root.TryGetProperty("source", out var src) && src.ValueKind == JsonValueKind.String
                && root.TryGetProperty("expiresUtc", out var exp) && exp.ValueKind == JsonValueKind.String
                && DateTime.TryParse(exp.GetString(), null, System.Globalization.DateTimeStyles.RoundtripKind, out var expiresUtc)
                && DateTime.UtcNow < expiresUtc)
            {
                _preferredSourceName = src.GetString();
                _preferredExpiresUtc = expiresUtc;
            }
        }
        catch
        {
            // Ignore malformed or unreadable cache.
        }
    }

    private void SaveCache(string sourceName, DateTime expiresUtc)
    {
        if (string.IsNullOrWhiteSpace(_cachePath))
            return;

        try
        {
            var dir = Path.GetDirectoryName(_cachePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var tempPath = _cachePath + $".{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            try
            {
                using (var stream = File.Create(tempPath))
                using (var writer = new Utf8JsonWriter(stream))
                {
                    writer.WriteStartObject();
                    writer.WriteString("source", sourceName);
                    writer.WriteString("expiresUtc", expiresUtc.ToString("O"));
                    writer.WriteEndObject();
                }
                File.Move(tempPath, _cachePath, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }
        catch
        {
            // Best-effort cache write.
        }
    }
}
