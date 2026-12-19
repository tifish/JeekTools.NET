namespace JeekTools.Update;

/// <summary>
/// Shared long-lived <see cref="HttpClient"/> helper for <c>JeekTools.Update</c>.
/// Sets per-request <c>User-Agent</c> headers on <see cref="HttpRequestMessage"/>
/// so shared clients are never mutated or disposed prematurely.
/// </summary>
internal static class UpdateHttp
{
    internal static readonly HttpClient SharedClient = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        AutomaticDecompression = System.Net.DecompressionMethods.None,
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    internal static HttpClient DefaultClientFactory() => SharedClient;

    internal static HttpRequestMessage CreateGetRequest(string url, string userAgent)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(userAgent))
            request.Headers.UserAgent.ParseAdd(userAgent);
        return request;
    }

    internal static void ReleaseClient(HttpClient client)
    {
        if (!ReferenceEquals(client, SharedClient))
            client.Dispose();
    }
}
