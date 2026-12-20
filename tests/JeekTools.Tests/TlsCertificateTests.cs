using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using JeekTools.Sync;
using Xunit;

namespace JeekTools.Tests;

public sealed class TlsCertificateTests
{
    [Fact]
    public void LoadOrCreate_GeneratesAnonymousEcdsaP256ProtectedByDpapi()
    {
        var dir = Path.Combine(Path.GetTempPath(), "JeekTlsTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var certPath = Path.Combine(dir, "tls.pfx.dpapi");
        try
        {
            using var first = SelfSignedTlsCertificate.LoadOrCreate(certPath);
            var fp1 = SelfSignedTlsCertificate.GetSha256Fingerprint(first);

            Assert.True(MeshTrust.IsValidHex64(fp1));
            Assert.True(first.HasPrivateKey);
            Assert.NotNull(first.GetECDsaPrivateKey());
            Assert.True((first.NotAfter - first.NotBefore).TotalDays > 365 * 49);
            Assert.DoesNotContain(Environment.MachineName, first.Subject, StringComparison.OrdinalIgnoreCase);

            var diskBytes = File.ReadAllBytes(certPath);
            Assert.True(SelfSignedTlsCertificate.IsProtectedPayload(diskBytes));

            using var second = SelfSignedTlsCertificate.LoadOrCreate(certPath);
            Assert.Equal(fp1, SelfSignedTlsCertificate.GetSha256Fingerprint(second));
            Assert.True(TlsPinning.MatchesFingerprint(second, fp1));
            Assert.True(TlsPinning.MatchesFingerprint(second, fp1.ToUpperInvariant()));
            Assert.False(TlsPinning.MatchesFingerprint(second, new string('0', 64)));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void LoadOrCreate_UpgradesLegacyPlaintextPfxInPlaceWithoutChangingFingerprint()
    {
        var dir = Path.Combine(Path.GetTempPath(), "JeekTlsUpgrade_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var certPath = Path.Combine(dir, "cert.pfx");
        try
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var req = new CertificateRequest("CN=LegacyApp", key, HashAlgorithmName.SHA256);
            using var legacy = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
            var expectedFp = SelfSignedTlsCertificate.GetSha256Fingerprint(legacy);
            File.WriteAllBytes(certPath, legacy.Export(X509ContentType.Pfx));

            Assert.False(SelfSignedTlsCertificate.IsProtectedPayload(File.ReadAllBytes(certPath)));

            using var upgraded = SelfSignedTlsCertificate.LoadOrCreate(certPath);
            Assert.Equal(expectedFp, SelfSignedTlsCertificate.GetSha256Fingerprint(upgraded));
            Assert.True(SelfSignedTlsCertificate.IsProtectedPayload(File.ReadAllBytes(certPath)));

            using var reloaded = SelfSignedTlsCertificate.LoadOrCreate(certPath);
            Assert.Equal(expectedFp, SelfSignedTlsCertificate.GetSha256Fingerprint(reloaded));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task LoadOrCreate_CompletesRealTlsHandshakeWithPinnedClient()
    {
        var dir = Path.Combine(Path.GetTempPath(), "JeekTlsHandshake_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var certPath = Path.Combine(dir, "server.pfx.dpapi");
        try
        {
            using var serverCert = SelfSignedTlsCertificate.LoadOrCreate(certPath);
            var fingerprint = SelfSignedTlsCertificate.GetSha256Fingerprint(serverCert);

            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;

            // Matching pin succeeds
            var serverTask = Task.Run(async () =>
            {
                using var serverTcp = await listener.AcceptTcpClientAsync();
                await using var serverSsl = new SslStream(serverTcp.GetStream(), false);
                await serverSsl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = serverCert,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                });
            });

            using (var clientTcp = new TcpClient())
            {
                await clientTcp.ConnectAsync(IPAddress.Loopback, port);
                await using var clientSsl = new SslStream(clientTcp.GetStream(), false,
                    (_, cert, _, _) => TlsPinning.MatchesFingerprint(cert, fingerprint));
                await clientSsl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "127.0.0.1",
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                });
            }
            await serverTask;

            // Wrong pin is rejected
            var serverTask2 = Task.Run(async () =>
            {
                using var serverTcp = await listener.AcceptTcpClientAsync();
                await using var serverSsl = new SslStream(serverTcp.GetStream(), false);
                try
                {
                    await serverSsl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = serverCert,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    });
                }
                catch { /* expected client abort */ }
            });

            using (var clientTcp = new TcpClient())
            {
                await clientTcp.ConnectAsync(IPAddress.Loopback, port);
                await using var clientSsl = new SslStream(clientTcp.GetStream(), false,
                    (_, cert, _, _) => TlsPinning.MatchesFingerprint(cert, new string('a', 64)));
                await Assert.ThrowsAsync<AuthenticationException>(() =>
                    clientSsl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                    {
                        TargetHost = "127.0.0.1",
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    }));
            }
            await serverTask2;
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
