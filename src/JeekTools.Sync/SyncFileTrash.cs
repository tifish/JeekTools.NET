using System.Runtime.InteropServices;

namespace JeekTools.Sync;

/// <summary>
/// Safe file deletion for synced folders:
/// - <see cref="SyncDeleteMode.RecycleBin"/>: moves to Windows Recycle Bin and automatically falls back
///   to Syncthing-compatible <c>.stversions</c> trashcan on drives/shares without Recycle Bin support.
/// - <see cref="SyncDeleteMode.Trashcan"/>: moves directly to <c>.stversions</c> with retention pruning.
/// - <see cref="SyncDeleteMode.Permanent"/>: deletes immediately.
/// </summary>
public static class SyncFileTrash
{
    public const string VersionsFolderName = ".stversions";

    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;

    /// <summary>Moves a file or directory to the Windows Recycle Bin (no-op if missing).</summary>
    public static void SendToRecycleBin(string fullPath)
    {
        var normalized = Path.GetFullPath(fullPath);
        if (!File.Exists(normalized) && !Directory.Exists(normalized))
            return;

        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Recycle Bin is only supported on Windows.");

        var op = new SHFILEOPSTRUCTW
        {
            wFunc = FO_DELETE,
            pFrom = normalized + "\0\0",
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI,
        };
        var result = SHFileOperationW(ref op);
        if (result != 0 || op.fAnyOperationsAborted)
            throw new IOException($"无法将“{Path.GetFileName(normalized)}”移入回收站（错误码 0x{result:X}）。");
    }

    /// <summary>Removes <paramref name="fullPath"/> according to <paramref name="mode"/>.</summary>
    public static void Delete(
        string rootDirectory,
        string fullPath,
        string relativePath,
        SyncDeleteMode mode,
        TimeSpan trashRetention)
    {
        if (!File.Exists(fullPath))
            return;

        switch (mode)
        {
            case SyncDeleteMode.Permanent:
                File.Delete(fullPath);
                return;

            case SyncDeleteMode.Trashcan:
                MoveToStVersions(rootDirectory, fullPath, relativePath, trashRetention);
                return;

            case SyncDeleteMode.RecycleBin:
            default:
                try
                {
                    SendToRecycleBin(fullPath);
                }
                catch
                {
                    // Drives without Recycle Bin (e.g. network shares, some removable drives):
                    // fall back to .stversions trashcan instead of permanently losing user data.
                    MoveToStVersions(rootDirectory, fullPath, relativePath, trashRetention);
                }
                return;
        }
    }

    /// <summary>
    /// Moves a file into Syncthing's <c>.stversions</c> folder preserving relative subdirectories
    /// and appending a UTC timestamp suffix if a version already exists.
    /// </summary>
    public static string MoveToStVersions(
        string rootDirectory,
        string fullPath,
        string relativePath,
        TimeSpan retention)
    {
        var versionsRoot = Path.Combine(rootDirectory, VersionsFolderName);
        if (!Directory.Exists(versionsRoot))
        {
            var info = Directory.CreateDirectory(versionsRoot);
            try { info.Attributes |= FileAttributes.Hidden; }
            catch { /* best effort */ }
        }

        var osRel = relativePath.Replace('/', Path.DirectorySeparatorChar);
        var destPath = Path.Combine(versionsRoot, osRel);
        var destDir = Path.GetDirectoryName(destPath)!;
        Directory.CreateDirectory(destDir);

        if (File.Exists(destPath))
        {
            var stem = Path.GetFileNameWithoutExtension(destPath);
            var ext = Path.GetExtension(destPath);
            var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
            destPath = Path.Combine(destDir, $"{stem}~{stamp}{ext}");
            var seq = 1;
            while (File.Exists(destPath))
            {
                destPath = Path.Combine(destDir, $"{stem}~{stamp}_{seq++}{ext}");
            }
        }

        File.Move(fullPath, destPath, overwrite: false);
        try { File.SetLastWriteTimeUtc(destPath, DateTime.UtcNow); }
        catch { /* best effort for retention clock */ }

        if (retention > TimeSpan.Zero)
            PruneStVersions(versionsRoot, retention);

        return destPath;
    }

    public static void PruneStVersions(string versionsRoot, TimeSpan retention)
    {
        if (!Directory.Exists(versionsRoot) || retention <= TimeSpan.Zero)
            return;

        var cutoff = DateTime.UtcNow - retention;
        try
        {
            foreach (var file in Directory.EnumerateFiles(versionsRoot, "*", SearchOption.AllDirectories))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                        File.Delete(file);
                }
                catch { /* ignore locked files */ }
            }
        }
        catch { /* best effort */ }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCTW
    {
        public nint hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;
        public nint hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCTW lpFileOp);
}
