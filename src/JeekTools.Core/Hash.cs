using System.Security.Cryptography;

namespace JeekTools;

public static class Hash
{
    public static string GetFileSHA256(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    public static async Task<string> GetFileSHA256Async(
        string filePath,
        CancellationToken cancellationToken = default
    )
    {
        await using var stream = File.OpenRead(filePath);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }
}
