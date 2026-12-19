using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekTools;

public static partial class Executor
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(Executor));

    public static Process? Run(
        string fileName,
        string arguments = "",
        bool useShellExecute = true,
        bool createNoWindow = false
    )
    {
        var startInfo = new ProcessStartInfo(fileName, arguments)
        {
            UseShellExecute = useShellExecute,
            CreateNoWindow = createNoWindow,
        };
        return Run(startInfo);
    }

    public static event UnhandledExceptionEventHandler? OnRunException;

    public static Process? Run(ProcessStartInfo processStartInfo)
    {
        try
        {
            if (
                string.IsNullOrEmpty(processStartInfo.WorkingDirectory)
                && File.Exists(processStartInfo.FileName)
            )
            {
                processStartInfo.WorkingDirectory = Path.GetDirectoryName(
                    processStartInfo.FileName
                );
                if (processStartInfo.UseShellExecute)
                    processStartInfo.FileName = Path.GetFileName(processStartInfo.FileName);
            }

            return Process.Start(processStartInfo);
        }
        catch (Exception ex)
        {
            Log.ZLogError(
                ex,
                $"Failed to start external program: {processStartInfo.FileName} {processStartInfo.Arguments}"
            );
            OnRunException?.Invoke(processStartInfo, new UnhandledExceptionEventArgs(ex, false));
        }

        return null;
    }

    public static Task<bool> RunAndWait(
        string fileName,
        string arguments = "",
        bool useShellExecute = true,
        bool createNoWindow = false,
        CancellationToken cancellationToken = default
    )
    {
        return RunAndWait(
            new ProcessStartInfo(fileName, arguments ?? "")
            {
                UseShellExecute = useShellExecute,
                CreateNoWindow = createNoWindow,
            },
            cancellationToken
        );
    }

    public static async Task<bool> RunAndWait(
        ProcessStartInfo processStartInfo,
        CancellationToken cancellationToken = default
    )
    {
        using var process = Run(processStartInfo);
        if (process is null)
            return false;

        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return process.ExitCode == 0;
    }

    public static async Task<string> RunWithOutput(
        string fileName,
        string arguments,
        Encoding? encoding = null,
        CancellationToken cancellationToken = default
    )
    {
        using var process = Process.Start(
            new ProcessStartInfo(fileName, arguments)
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = encoding ?? Encoding.UTF8,
            }
        );
        if (process is null)
            return "";

        var output = await process.StandardOutput.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return output;
    }

    public static void Open(string fileOrUrl)
    {
        try
        {
            using var _ = Process.Start(
                new ProcessStartInfo
                {
                    FileName = fileOrUrl,
                    UseShellExecute = true,
                }
            );
        }
        catch (Exception ex)
        {
            Log.ZLogError(ex, $"Failed to open file or url: {fileOrUrl}");
        }
    }

    [DllImport("shell32.dll", EntryPoint = "SHOpenWithDialog", CharSet = CharSet.Unicode)]
    private static extern int SHOpenWithDialog(IntPtr hWndParent, ref tagOPENASINFO oOAI);

    private struct tagOPENASINFO
    {
        [MarshalAs(UnmanagedType.LPWStr)]
        public string cszFile;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string cszClass;

        [MarshalAs(UnmanagedType.I4)]
        public tagOPEN_AS_INFO_FLAGS oaifInFlags;
    }

    [Flags]
    private enum tagOPEN_AS_INFO_FLAGS
    {
        OAIF_ALLOW_REGISTRATION = 0x00000001,
        OAIF_REGISTER_EXT = 0x00000002,
        OAIF_EXEC = 0x00000004,
        OAIF_FORCE_REGISTRATION = 0x00000008,
        OAIF_HIDE_REGISTRATION = 0x00000020,
        OAIF_URL_PROTOCOL = 0x00000040,
        OAIF_FILE_IS_URI = 0x00000080,
    }

    public static bool OpenWith(string filePath)
    {
        var openAsInfo = new tagOPENASINFO
        {
            cszFile = filePath,
            cszClass = "",
            oaifInFlags =
                tagOPEN_AS_INFO_FLAGS.OAIF_ALLOW_REGISTRATION | tagOPEN_AS_INFO_FLAGS.OAIF_EXEC,
        };
        var result = SHOpenWithDialog(IntPtr.Zero, ref openAsInfo) == 0;
        if (!result)
            Log.ZLogError($"Failed to open with dialog: {filePath}");
        return result;
    }

    [LibraryImport("shell32.dll", SetLastError = true)]
    private static partial int SHOpenFolderAndSelectItems(
        nint pidlFolder,
        uint cidl,
        [In] nint[] apidl,
        uint dwFlags
    );

    [LibraryImport("shell32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHParseDisplayName(
        string name,
        nint bindingContext,
        out nint pidl,
        uint sfgaoIn,
        out uint psfgaoOut
    );

    public static void OpenExplorerAndSelectItem(string path)
    {
        var folderPath = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(folderPath))
        {
            using var _ = Process.Start("explorer.exe", $"/select, \"{path}\"");
            return;
        }

        var file = Path.GetFileName(path);
        nint nativeFolder = 0;
        nint nativeFile = 0;
        try
        {
            if (SHParseDisplayName(folderPath, 0, out nativeFolder, 0, out _) < 0 || nativeFolder == 0)
                return;

            _ = SHParseDisplayName(Path.Combine(folderPath, file), 0, out nativeFile, 0, out _);

            nint[] fileArray = nativeFile == 0 ? [] : [nativeFile];
            _ = SHOpenFolderAndSelectItems(nativeFolder, (uint)fileArray.Length, fileArray, 0);
        }
        finally
        {
            if (nativeFile != 0)
                Marshal.FreeCoTaskMem(nativeFile);
            if (nativeFolder != 0)
                Marshal.FreeCoTaskMem(nativeFolder);
        }
    }
}
