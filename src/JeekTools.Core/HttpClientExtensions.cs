namespace JeekTools;

public static class HttpClientExtensions
{
    public static async Task DownloadAsync(
        this HttpClient client,
        string requestUri,
        Stream destination,
        IProgress<float>? progress = null,
        CancellationToken cancellationToken = default
    )
    {
        using var response = await client
            .GetAsync(requestUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new IOException($"Failed to download {requestUri} (HTTP {(int)response.StatusCode})");

        var contentLength = response.Content.Headers.ContentLength;

        await using var download = await response.Content
            .ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);

        if (progress is null || contentLength is null or <= 0)
        {
            await download.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
            progress?.Report(1f);
            return;
        }

        var relativeProgress = new RelativeDownloadProgress(progress, contentLength.Value);
        await download
            .CopyToAsync(destination, 81920, relativeProgress, cancellationToken)
            .ConfigureAwait(false);
        progress.Report(1f);
    }

    // 仅转换进度数值，避免每个数据块都额外排队到线程池，造成回调积压和乱序。
    private sealed class RelativeDownloadProgress(IProgress<float> progress, long contentLength)
        : IProgress<long>
    {
        public void Report(long totalBytes) =>
            progress.Report(Math.Clamp((float)totalBytes / contentLength, 0f, 1f));
    }

    public static async Task<bool> TestUrl(
        this HttpClient httpClient,
        string url,
        int timeoutMilliseconds = 3000,
        CancellationToken cancellationToken = default
    )
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(1, timeoutMilliseconds)));

        using var request = new HttpRequestMessage(HttpMethod.Head, url);

        try
        {
            using var response = await httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
