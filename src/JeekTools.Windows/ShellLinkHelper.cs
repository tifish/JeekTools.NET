using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace JeekTools;

public readonly record struct ShellLinkTarget(string? TargetPath, string? Arguments, string? WorkingDirectory);

/// <summary>
/// AOT-safe Windows <c>.lnk</c> shortcut reader/writer built on source-generated COM
/// (<see cref="GeneratedComInterfaceAttribute"/>), requiring no built-in COM or <c>WScript.Shell</c>.
/// </summary>
public static unsafe partial class ShellLinkHelper
{
    private const uint ClsctxInprocServer = 0x1;
    private const uint CoInitMultithreaded = 0x0;
    private const int CoENotInitialized = unchecked((int)0x800401F0);
    private const uint StgmRead = 0x0;
    private const uint SlgpRawPath = 0x4;

    private static readonly Guid ClsidShellLink = new("00021401-0000-0000-C000-000000000046");
    private static readonly Guid IidIShellLinkW = new("000214F9-0000-0000-C000-000000000046");

    private static readonly StrategyBasedComWrappers ComWrappers = new();

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(
        in Guid rclsid,
        nint pUnkOuter,
        uint dwClsContext,
        in Guid riid,
        out nint ppv);

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint pvReserved, uint dwCoInit);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [GeneratedComInterface]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    internal partial interface IShellLinkW
    {
        [PreserveSig]
        int GetPath(char* pszFile, int cch, nint pfd, uint fFlags);
        [PreserveSig]
        int GetIDList(out nint ppidl);
        [PreserveSig]
        int SetIDList(nint pidl);
        [PreserveSig]
        int GetDescription(char* pszName, int cch);
        [PreserveSig]
        int SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        [PreserveSig]
        int GetWorkingDirectory(char* pszDir, int cch);
        [PreserveSig]
        int SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        [PreserveSig]
        int GetArguments(char* pszArgs, int cch);
        [PreserveSig]
        int SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        [PreserveSig]
        int GetHotkey(out short pwHotkey);
        [PreserveSig]
        int SetHotkey(short wHotkey);
        [PreserveSig]
        int GetShowCmd(out int piShowCmd);
        [PreserveSig]
        int SetShowCmd(int iShowCmd);
        [PreserveSig]
        int GetIconLocation(char* pszIconPath, int cch, out int piIcon);
        [PreserveSig]
        int SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        [PreserveSig]
        int SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        [PreserveSig]
        int Resolve(nint hwnd, uint fFlags);
        [PreserveSig]
        int SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [GeneratedComInterface]
    [Guid("0000010b-0000-0000-C000-000000000046")]
    internal partial interface IPersistFile
    {
        [PreserveSig]
        int GetClassID(out Guid pClassID);
        [PreserveSig]
        int IsDirty();
        [PreserveSig]
        int Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        [PreserveSig]
        int Save([MarshalAs(UnmanagedType.LPWStr)] string? pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        [PreserveSig]
        int SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        [PreserveSig]
        int GetCurFile(out nint ppszFileName);
    }

    private static IShellLinkW? CreateShellLink(out bool shouldUninitializeCom)
    {
        shouldUninitializeCom = false;
        var hr = CoCreateInstance(ClsidShellLink, 0, ClsctxInprocServer, IidIShellLinkW, out var ptr);
        if (hr == CoENotInitialized)
        {
            var initHr = CoInitializeEx(0, CoInitMultithreaded);
            shouldUninitializeCom = initHr is 0 or 1;
            hr = CoCreateInstance(ClsidShellLink, 0, ClsctxInprocServer, IidIShellLinkW, out ptr);
        }

        if (hr < 0 || ptr == 0)
        {
            if (shouldUninitializeCom)
            {
                CoUninitialize();
                shouldUninitializeCom = false;
            }
            return null;
        }
        try
        {
            return (IShellLinkW)ComWrappers.GetOrCreateObjectForComInstance(ptr, CreateObjectFlags.UniqueInstance);
        }
        catch
        {
            if (shouldUninitializeCom)
            {
                CoUninitialize();
                shouldUninitializeCom = false;
            }
            throw;
        }
        finally
        {
            Marshal.Release(ptr);
        }
    }

    public static ShellLinkTarget Resolve(string lnkPath)
    {
        var shouldUninitializeCom = false;
        try
        {
            var link = CreateShellLink(out shouldUninitializeCom);
            if (link is not IPersistFile persistFile)
                return default;

            if (persistFile.Load(lnkPath, StgmRead) < 0)
                return default;

            var target = ReadString(1024, (buf, len) => link.GetPath(buf, len, 0, SlgpRawPath));
            var args = ReadString(1024, (buf, len) => link.GetArguments(buf, len));
            if (args.Length >= 1023)
                args = ReadString(32768, (buf, len) => link.GetArguments(buf, len));
            var workDir = ReadString(1024, (buf, len) => link.GetWorkingDirectory(buf, len));

            return new ShellLinkTarget(
                string.IsNullOrWhiteSpace(target) ? null : target,
                string.IsNullOrWhiteSpace(args) ? null : args.Trim(),
                string.IsNullOrWhiteSpace(workDir) ? null : workDir);
        }
        catch
        {
            return default;
        }
        finally
        {
            if (shouldUninitializeCom)
                CoUninitialize();
        }
    }

    public static void Create(
        string lnkPath,
        string targetPath,
        string? arguments = null,
        string? workingDirectory = null,
        string? description = null,
        string? iconLocation = null,
        int iconIndex = 0)
    {
        var dir = Path.GetDirectoryName(lnkPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var link = CreateShellLink(out var shouldUninitializeCom)
            ?? throw new COMException("Failed to create IShellLinkW COM instance.");
        try
        {
            if (link is not IPersistFile persistFile)
                throw new COMException("IShellLinkW instance does not implement IPersistFile.");

            Marshal.ThrowExceptionForHR(link.SetPath(targetPath));
            if (!string.IsNullOrEmpty(arguments))
                Marshal.ThrowExceptionForHR(link.SetArguments(arguments));
            var workDir = workingDirectory ?? Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(workDir))
                Marshal.ThrowExceptionForHR(link.SetWorkingDirectory(workDir));
            if (!string.IsNullOrEmpty(description))
                Marshal.ThrowExceptionForHR(link.SetDescription(description));
            if (!string.IsNullOrEmpty(iconLocation))
                Marshal.ThrowExceptionForHR(link.SetIconLocation(iconLocation, iconIndex));

            Marshal.ThrowExceptionForHR(persistFile.Save(lnkPath, true));
        }
        finally
        {
            if (shouldUninitializeCom)
                CoUninitialize();
        }
    }

    private delegate int ReadBufferFn(char* buffer, int length);

    private static string ReadString(int capacity, ReadBufferFn reader)
    {
        var buf = new char[capacity];
        fixed (char* ptr = buf)
        {
            buf[0] = '\0';
            if (reader(ptr, capacity) < 0)
                return "";
            var len = 0;
            while (len < capacity && buf[len] != '\0')
                len++;
            return new string(buf, 0, len);
        }
    }
}
