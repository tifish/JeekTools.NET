using System.Security.Cryptography;
using System.Text;

namespace JeekTools.Sync;

/// <summary>
/// Path normalization, root confinement, and filename validation shared by sync directories
/// (supporting both flat albums and recursive folder trees).
/// </summary>
public static class SyncPathGuard
{
    private const int MaxSegmentLength = 200;
    private static readonly char[] InvalidNameChars =
        Path.GetInvalidFileNameChars()
            .Concat(['<', '>', ':', '"', '/', '\\', '|', '?', '*'])
            .Distinct()
            .ToArray();
    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    public static string NormalizeDirectory(string directory) =>
        Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    public static string ComputeDirectoryKey(string fullPath)
    {
        var normalized = NormalizeDirectory(fullPath).ToLowerInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..16];
    }

    /// <summary>
    /// Validates and normalizes a relative path (using <c>/</c> separators). Rejects traversal,
    /// empty/reserved segments, hidden dot-leading segments, and built-in ignored names.
    /// </summary>
    public static string ValidateRelativePath(string? relativePath, bool allowSubdirectories)
    {
        var trimmed = (relativePath ?? "").Trim().Replace('\\', '/');
        if (trimmed.Length == 0)
            throw new ArgumentException("文件名不能为空。", nameof(relativePath));
        if (trimmed.StartsWith('/') || trimmed.EndsWith('/'))
            throw new ArgumentException("路径不能以斜杠开头或结尾。", nameof(relativePath));

        var segments = trimmed.Split('/');
        if (!allowSubdirectories && segments.Length > 1)
            throw new ArgumentException("不允许子目录路径。", nameof(relativePath));

        for (var i = 0; i < segments.Length; i++)
        {
            var seg = segments[i];
            if (seg.Length == 0 || seg.Length > MaxSegmentLength)
                throw new ArgumentException($"路径段长度无效：{seg}", nameof(relativePath));
            if (seg is "." or "..")
                throw new ArgumentException("路径不能包含相对跳转。", nameof(relativePath));
            if (seg.EndsWith('.') || seg.EndsWith(' '))
                throw new ArgumentException("名称不能以空格或句点结尾。", nameof(relativePath));
            if (seg.IndexOfAny(InvalidNameChars) >= 0 || seg.Any(char.IsControl))
                throw new ArgumentException("名称包含非法字符。", nameof(relativePath));
            if (seg.StartsWith('.'))
                throw new ArgumentException("名称不能以 . 开头。", nameof(relativePath));
            if (StIgnoreMatcher.IsBuiltInIgnoredSegment(seg))
                throw new ArgumentException($"名称被同步系统保留或忽略：{seg}", nameof(relativePath));

            var baseName = Path.GetFileNameWithoutExtension(seg);
            if (ReservedWindowsNames.Contains(seg) || ReservedWindowsNames.Contains(baseName))
                throw new ArgumentException("名称不能使用系统保留名称。", nameof(relativePath));
        }

        return string.Join('/', segments);
    }

    /// <summary>Resolves a validated relative path inside <paramref name="rootDirectory"/> and verifies confinement,
    /// including checking intermediate directories for symlinks/junctions.</summary>
    public static string ResolveInsideRoot(string rootDirectory, string validatedRelativePath)
    {
        var normalizedRoot = NormalizeDirectory(rootDirectory);
        var osRel = validatedRelativePath.Replace('/', Path.DirectorySeparatorChar);
        var full = Path.GetFullPath(Path.Combine(normalizedRoot, osRel));
        var rootPrefix = normalizedRoot + Path.DirectorySeparatorChar;
        if (!full.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("目标路径超出了同步目录范围。", nameof(validatedRelativePath));

        // Guard against symlink/junction traversal on existing intermediate directories.
        var segments = validatedRelativePath.Split('/');
        var cursor = normalizedRoot;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            cursor = Path.Combine(cursor, segments[i]);
            if (Directory.Exists(cursor))
            {
                var attrs = File.GetAttributes(cursor);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    throw new UnauthorizedAccessException($"同步路径包含符号链接或目录联接：{segments[i]}");
            }
        }

        return full;
    }

    public static void ApplyLastModifiedUtc(string path, long? lastModifiedMs)
    {
        if (lastModifiedMs is not { } ms)
            return;
        var minMs = DateTimeOffset.UnixEpoch.ToUnixTimeMilliseconds();
        var maxMs = DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeMilliseconds();
        if (ms > minMs && ms <= maxMs)
            File.SetLastWriteTimeUtc(path, DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime);
    }
}
