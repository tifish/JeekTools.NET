namespace JeekTools.Sync;

/// <summary>
/// Syncthing-compatible folder root marker (<c>.stfolder</c>).
/// Syncthing creates an empty hidden <c>.stfolder</c> directory and treats either a directory or a
/// file named <c>.stfolder</c> as a valid marker. If the marker disappears from a previously
/// initialized sync folder (for example, an unmounted external drive leaving an empty mount point),
/// sync halts instead of propagating mass deletions.
/// </summary>
public static class StFolderMarker
{
    public const string MarkerName = ".stfolder";

    public static string GetPath(string directory) => Path.Combine(directory, MarkerName);

    /// <summary>Returns true if <c>.stfolder</c> exists as either a directory or a file.</summary>
    public static bool Exists(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return false;
        var markerPath = GetPath(directory);
        return Directory.Exists(markerPath) || File.Exists(markerPath);
    }

    /// <summary>
    /// Ensures <c>.stfolder</c> exists as a hidden directory (matching Syncthing). If a file or
    /// directory named <c>.stfolder</c> already exists, it is left untouched.
    /// </summary>
    public static bool EnsureCreated(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return false;
        var markerPath = GetPath(directory);
        if (Directory.Exists(markerPath) || File.Exists(markerPath))
            return true;

        var info = Directory.CreateDirectory(markerPath);
        try
        {
            info.Attributes |= FileAttributes.Hidden;
        }
        catch
        {
            // Hidden attribute is best-effort on filesystems that don't support it.
        }

        return true;
    }
}
