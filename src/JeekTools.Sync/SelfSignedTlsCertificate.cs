using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace JeekTools.Sync;

/// <summary>
/// Manages a locally generated, self-signed ECDSA P-256 TLS certificate with an anonymous CN
/// (preventing service fingerprinting by public scanners) and 50-year validity.
/// On Windows, the PKCS#12 payload is encrypted at rest via DPAPI (<c>CurrentUser</c>) inside the
/// app's machine-local data directory without polluting the OS certificate store.
/// Automatically upgrades legacy plaintext <c>.pfx</c> files in place without changing the fingerprint.
/// </summary>
public static unsafe partial class SelfSignedTlsCertificate
{
    private const uint CryptProtectUiForbidden = 0x01;
    private static readonly byte[] DpapiMagic = "JKDPAPI1"u8.ToArray();

    /// <summary>
    /// Loads an existing protected (or legacy plaintext) certificate from <paramref name="path"/>,
    /// migrates <paramref name="legacyPlainPfxPath"/> if provided, or generates a new anonymous
    /// ECDSA P-256 certificate protected at rest.
    /// </summary>
    public static X509Certificate2 LoadOrCreate(
        string path,
        int validityYears = 50,
        string? legacyPlainPfxPath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);

        if (File.Exists(fullPath))
        {
            var raw = File.ReadAllBytes(fullPath);
            var (pfx, wasPlaintext) = UnprotectOrReadPlainPfx(raw);
            var cert = X509CertificateLoader.LoadPkcs12(pfx, password: null);
            if (wasPlaintext && OperatingSystem.IsWindows())
                WriteProtectedAtomic(fullPath, pfx);
            return cert;
        }

        if (!string.IsNullOrWhiteSpace(legacyPlainPfxPath) && File.Exists(legacyPlainPfxPath))
        {
            var legacyFull = Path.GetFullPath(legacyPlainPfxPath);
            var legacyBytes = File.ReadAllBytes(legacyFull);
            var (pfx, _) = UnprotectOrReadPlainPfx(legacyBytes);
            var cert = X509CertificateLoader.LoadPkcs12(pfx, password: null);
            WriteProtectedAtomic(fullPath, pfx);
            if (!string.Equals(legacyFull, fullPath, StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(legacyFull); } catch { /* best-effort cleanup of legacy plaintext file */ }
            }
            return cert;
        }

        var createdPfx = CreateSelfSignedPfx(validityYears);
        WriteProtectedAtomic(fullPath, createdPfx);
        // Reload from PKCS#12 so SChannel / Kestrel can serve TLS with the persisted key.
        return X509CertificateLoader.LoadPkcs12(createdPfx, password: null);
    }

    /// <summary>Exports <paramref name="certificate"/> to PKCS#12 and writes it protected at rest.</summary>
    public static void ProtectAndSave(string path, X509Certificate2 certificate)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(certificate);
        var pfx = certificate.Export(X509ContentType.Pfx);
        WriteProtectedAtomic(Path.GetFullPath(path), pfx);
    }

    /// <summary>Lowercase 64-char hex SHA-256 of the DER certificate (matches <see cref="MeshTrust"/>).</summary>
    public static string GetSha256Fingerprint(X509Certificate2 certificate) =>
        Convert.ToHexStringLower(SHA256.HashData(certificate.RawData));

    /// <summary>Uppercase 64-char hex SHA-256 of the DER certificate.</summary>
    public static string GetSha256FingerprintUpper(X509Certificate2 certificate) =>
        Convert.ToHexString(SHA256.HashData(certificate.RawData));

    internal static bool IsProtectedPayload(ReadOnlySpan<byte> data) =>
        data.Length > DpapiMagic.Length && data[..DpapiMagic.Length].SequenceEqual(DpapiMagic);

    private static byte[] CreateSelfSignedPfx(int validityYears)
    {
        var years = Math.Clamp(validityYears, 1, 100);
        // Anonymous random CN so public TLS scanners (e.g. Shodan/Censys) cannot identify the app or host.
        var anonymousCn = "CN=" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(anonymousCn, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));

        var now = DateTimeOffset.UtcNow;
        using var created = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(years));
        return created.Export(X509ContentType.Pfx);
    }

    private static (byte[] Pfx, bool WasPlaintext) UnprotectOrReadPlainPfx(byte[] stored)
    {
        if (IsProtectedPayload(stored))
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("DPAPI-protected certificate files can only be decrypted on Windows.");
            return (UnprotectWindows(stored.AsSpan(DpapiMagic.Length)), false);
        }

        // Support legacy unencrypted PFX files so existing paired clients keep working seamlessly.
        return (stored, true);
    }

    private static void WriteProtectedAtomic(string path, byte[] pfx)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        byte[] output;
        if (OperatingSystem.IsWindows())
        {
            var cipher = ProtectWindows(pfx);
            output = new byte[DpapiMagic.Length + cipher.Length];
            DpapiMagic.CopyTo(output, 0);
            cipher.CopyTo(output, DpapiMagic.Length);
        }
        else
        {
            output = pfx;
        }

        var temp = path + $".{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temp, output);
            if (!OperatingSystem.IsWindows())
            {
                try { File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
            }
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public nint pbData;
    }

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptProtectData(
        ref DataBlob pDataIn,
        nint szDataDescr,
        nint pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptUnprotectData(
        ref DataBlob pDataIn,
        nint ppszDataDescr,
        nint pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint LocalFree(nint hMem);

    private static byte[] ProtectWindows(ReadOnlySpan<byte> plain)
    {
        fixed (byte* ptr = plain)
        {
            var input = new DataBlob { cbData = plain.Length, pbData = (nint)ptr };
            if (!CryptProtectData(ref input, 0, 0, 0, 0, CryptProtectUiForbidden, out var output))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CryptProtectData failed.");

            try
            {
                var result = new byte[output.cbData];
                Marshal.Copy(output.pbData, result, 0, output.cbData);
                return result;
            }
            finally
            {
                if (output.pbData != 0)
                    LocalFree(output.pbData);
            }
        }
    }

    private static byte[] UnprotectWindows(ReadOnlySpan<byte> cipher)
    {
        fixed (byte* ptr = cipher)
        {
            var input = new DataBlob { cbData = cipher.Length, pbData = (nint)ptr };
            if (!CryptUnprotectData(ref input, 0, 0, 0, 0, CryptProtectUiForbidden, out var output))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CryptUnprotectData failed.");

            try
            {
                var result = new byte[output.cbData];
                Marshal.Copy(output.pbData, result, 0, output.cbData);
                return result;
            }
            finally
            {
                if (output.pbData != 0)
                    LocalFree(output.pbData);
            }
        }
    }
}
