using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace JeekTools.Sync;

/// <summary>
/// Certificate DER SHA-256 fingerprint pinning helpers for <see cref="HttpClient"/> and <see cref="System.Net.Security.SslStream"/>.
/// </summary>
public static class TlsPinning
{
    /// <summary>
    /// Constant-time check comparing <paramref name="certificate"/>'s DER SHA-256 fingerprint
    /// against <paramref name="expectedSha256Hex"/> (case-insensitive 64-char hex).
    /// </summary>
    public static bool MatchesFingerprint(X509Certificate? certificate, string? expectedSha256Hex)
    {
        if (certificate is null || !MeshTrust.IsValidHex64(expectedSha256Hex))
            return false;

        var expectedBytes = Convert.FromHexString(expectedSha256Hex!.Trim());
        var actualBytes = SHA256.HashData(certificate.GetRawCertData());
        return CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes);
    }

    /// <summary>
    /// Creates a <see cref="SocketsHttpHandler"/> configured for TLS 1.2/1.3 that trusts only
    /// the server certificate matching <paramref name="expectedSha256Hex"/>.
    /// </summary>
    public static SocketsHttpHandler CreatePinnedHttpHandler(
        string expectedSha256Hex,
        TimeSpan? connectTimeout = null,
        TimeSpan? pooledConnectionLifetime = null)
    {
        if (!MeshTrust.IsValidHex64(expectedSha256Hex))
            throw new ArgumentException("Expected a 64-character hex SHA-256 fingerprint.", nameof(expectedSha256Hex));

        var expectedBytes = Convert.FromHexString(expectedSha256Hex.Trim());
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = connectTimeout ?? TimeSpan.FromSeconds(8),
            PooledConnectionLifetime = pooledConnectionLifetime ?? TimeSpan.FromMinutes(10),
        };
        handler.SslOptions.EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
        handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, _) =>
        {
            if (certificate is null)
                return false;
            var actualBytes = SHA256.HashData(certificate.GetRawCertData());
            return CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes);
        };
        return handler;
    }

    /// <summary>Creates an <see cref="HttpClient"/> pinned to <paramref name="expectedSha256Hex"/>.</summary>
    public static HttpClient CreatePinnedHttpClient(
        string expectedSha256Hex,
        TimeSpan? timeout = null,
        TimeSpan? connectTimeout = null) =>
        new(CreatePinnedHttpHandler(expectedSha256Hex, connectTimeout))
        {
            Timeout = timeout ?? TimeSpan.FromSeconds(30),
        };
}
