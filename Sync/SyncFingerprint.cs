using System.Buffers.Binary;
using System.Security.Cryptography;

namespace JeekTools.Sync;

/// <summary>
/// Fast, low-I/O file fingerprint for rename detection without reading multi-gigabyte videos or
/// lossless audio files in full. Hashes the first 64 KiB + last 64 KiB + exact byte length (or the
/// entire file when <= 128 KiB), taking under 1 ms per file.
/// </summary>
public static class SyncFingerprint
{
    public const int SampleBytes = 64 * 1024;
    public const long DefaultTimestampToleranceMs = 2_000L;

    /// <summary>Computes a stable fingerprint formatted as <c>{size}:{32-hex-chars}</c>.</summary>
    public static string Compute(string filePath)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, SampleBytes);
        return Compute(stream);
    }

    /// <summary>Computes a stable fingerprint from a seekable stream.</summary>
    public static string Compute(Stream stream)
    {
        var length = stream.Length;
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        if (length <= SampleBytes * 2L)
        {
            stream.Position = 0;
            var buffer = new byte[Math.Min((int)length, SampleBytes)];
            long remaining = length;
            while (remaining > 0)
            {
                var read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                if (read <= 0)
                    break;
                hasher.AppendData(buffer, 0, read);
                remaining -= read;
            }
        }
        else
        {
            var buffer = new byte[SampleBytes];
            stream.Position = 0;
            ReadExact(stream, buffer);
            hasher.AppendData(buffer);

            stream.Position = length - SampleBytes;
            ReadExact(stream, buffer);
            hasher.AppendData(buffer);
        }

        Span<byte> lenBytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(lenBytes, length);
        hasher.AppendData(lenBytes);

        Span<byte> digest = stackalloc byte[32];
        hasher.GetHashAndReset(digest);
        var hex = Convert.ToHexString(digest[..16]).ToLowerInvariant();
        return $"{length}:{hex}";
    }

    /// <summary>Compares file size and modification timestamp within cross-filesystem tolerance.</summary>
    public static bool MatchesMeta(
        long sizeA,
        long mtimeMsA,
        long sizeB,
        long mtimeMsB,
        long toleranceMs = DefaultTimestampToleranceMs) =>
        sizeA == sizeB && Math.Abs(mtimeMsA - mtimeMsB) <= toleranceMs;

    private static void ReadExact(Stream stream, byte[] buffer)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = stream.Read(buffer, offset, buffer.Length - offset);
            if (read <= 0)
                throw new EndOfStreamException("Unexpected end of stream while computing sync fingerprint.");
            offset += read;
        }
    }
}
