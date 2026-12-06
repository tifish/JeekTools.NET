using System.Text.Json;

namespace JeekTools.Update;

/// <summary>
/// Fetches and parses fixed-URL release manifests in parallel across CNB and GitHub.
/// Uses <see cref="JsonDocument"/> so it stays 100% Native AOT compatible.
/// </summary>
public static class ManifestClient
{
    public static ReleaseManifest Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new JsonException("Release manifest root must be a JSON object.");

        if (!root.TryGetProperty("version", out var versionProp) || !versionProp.TryGetInt32(out var version) || version <= 0)
            throw new JsonException("Release manifest is missing a positive integer 'version'.");

        var fileName = TryGetString(root, "file");
        if (string.IsNullOrWhiteSpace(fileName))
            throw new JsonException("Release manifest is missing a non-empty 'file'.");

        var displayVersion = TryGetString(root, "displayVersion");
        if (string.IsNullOrWhiteSpace(displayVersion))
            displayVersion = version.ToString();

        var tag = TryGetString(root, "tag");
        if (string.IsNullOrWhiteSpace(tag))
            tag = "latest";

        long size = 0;
        if (root.TryGetProperty("size", out var sizeProp) && sizeProp.ValueKind == JsonValueKind.Number)
            sizeProp.TryGetInt64(out size);

        var rawSha256 = TryGetString(root, "sha256")?.Trim();
        if (rawSha256 is not null && rawSha256.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            rawSha256 = rawSha256[7..].Trim();
        var sha256 = string.IsNullOrWhiteSpace(rawSha256) ? null : rawSha256;

        var notes = TryGetString(root, "notes") ?? "";
        var commit = TryGetString(root, "commit");

        return new ReleaseManifest(version, displayVersion, tag, fileName, size, sha256, notes, commit);
    }

    public static async Task<(ReleaseManifest Manifest, UpdateSource Source)> FetchLatestAsync(
        IReadOnlyList<UpdateSource> sources,
        Func<HttpClient> createClient,
        string userAgent,
        TimeSpan timeout,
        TimeSpan newerGraceWindow,
        CancellationToken cancellationToken = default)
    {
        if (sources.Count == 0)
            throw new ArgumentException("At least one update source is required.", nameof(sources));

        using var overallCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pending = sources
            .Select(source => FetchOneAsync(source, createClient, userAgent, timeout, overallCts.Token))
            .ToList();

        (ReleaseManifest Manifest, UpdateSource Source)? best = null;
        var errors = new List<string>();
        Task? graceTimer = null;

        try
        {
            while (pending.Count > 0)
            {
                var waitTasks = graceTimer is null
                    ? pending.Cast<Task>().ToArray()
                    : [.. pending.Cast<Task>(), graceTimer];

                var finished = await Task.WhenAny(waitTasks).ConfigureAwait(false);
                if (finished == graceTimer)
                    break;

                var fetchTask = (Task<FetchOutcome>)finished;
                pending.Remove(fetchTask);
                var outcome = await fetchTask.ConfigureAwait(false);

                if (outcome.Manifest is not null)
                {
                    if (best is null || outcome.Manifest.Version > best.Value.Manifest.Version)
                        best = (outcome.Manifest, outcome.Source);

                    if (graceTimer is null && pending.Count > 0)
                    {
                        if (newerGraceWindow <= TimeSpan.Zero)
                            break;
                        graceTimer = Task.Delay(newerGraceWindow, overallCts.Token);
                    }
                }
                else if (outcome.Error is not null)
                {
                    errors.Add($"{outcome.Source.Name}: {outcome.Error}");
                }
            }
        }
        finally
        {
            overallCts.Cancel();
        }

        if (best is not null)
            return best.Value;

        cancellationToken.ThrowIfCancellationRequested();
        throw new HttpRequestException(
            errors.Count > 0
                ? "Failed to fetch release manifest from all sources (" + string.Join("; ", errors) + ")."
                : "Failed to fetch release manifest from all sources.");
    }

    private sealed record FetchOutcome(UpdateSource Source, ReleaseManifest? Manifest, string? Error);

    private static async Task<FetchOutcome> FetchOneAsync(
        UpdateSource source,
        Func<HttpClient> createClient,
        string userAgent,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        try
        {
            using var client = createClient();
            client.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);

            using var response = await client.GetAsync(source.ManifestUrl, cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return new FetchOutcome(source, null, $"HTTP {(int)response.StatusCode}");

            var json = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            return new FetchOutcome(source, Parse(json), null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new FetchOutcome(source, null, null);
        }
        catch (OperationCanceledException)
        {
            return new FetchOutcome(source, null, "timeout");
        }
        catch (Exception ex)
        {
            return new FetchOutcome(source, null, ex.Message);
        }
    }

    private static string? TryGetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
}
