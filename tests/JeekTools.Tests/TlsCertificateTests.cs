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
}
