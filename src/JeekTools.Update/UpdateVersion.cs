using System.Globalization;
using System.Reflection;

namespace JeekTools.Update;

/// <summary>
/// Single-integer versioning convention: build number (= Git commit count) lives in AssemblyVersion.Major.
/// Local development builds use 0 and can embed UTC build timestamps via <see cref="BuildTimeMetadataKey"/>.
/// </summary>
public static class UpdateVersion
{
    public const string BuildTimeMetadataKey = "BuildTimeUtc";

    public static int ReadMajor(Assembly? assembly)
    {
        var major = assembly?.GetName().Version?.Major ?? 0;
        return major > 0 ? major : 0;
    }

    public static int ReadEntryAssemblyMajor() => ReadMajor(Assembly.GetEntryAssembly());

    public static bool IsDevVersion(int version) => version <= 0;

    /// <summary>
    /// Reads the build timestamp from <c>[AssemblyMetadata("BuildTimeUtc", "...")]</c>,
    /// falling back to the current process executable's last-write time when absent.
    /// Returns local time for display.
    /// </summary>
    public static DateTimeOffset? ReadBuildTime(Assembly? assembly)
    {
        if (assembly is not null)
        {
            foreach (var attr in assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
            {
                if (string.Equals(attr.Key, BuildTimeMetadataKey, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(attr.Value)
                    && DateTimeOffset.TryParse(
                        attr.Value,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                        out var parsed))
                {
                    return parsed.ToLocalTime();
                }
            }
        }

        try
        {
            var processPath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(processPath) && File.Exists(processPath))
                return new DateTimeOffset(File.GetLastWriteTime(processPath));
        }
        catch
        {
            // Ignore inaccessible process path.
        }

        return null;
    }

    public static string? FormatBuildTime(DateTimeOffset? buildTime) =>
        buildTime?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    public static string FormatVersionDisplay(int version, DateTimeOffset? buildTime)
    {
        if (version > 0)
            return $"v{version}";

        var time = FormatBuildTime(buildTime);
        return string.IsNullOrEmpty(time) ? "dev" : $"dev ({time})";
    }
}
