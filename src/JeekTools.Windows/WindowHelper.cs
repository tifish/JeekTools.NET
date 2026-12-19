using System.Runtime.InteropServices;

namespace JeekTools;

public static unsafe partial class WindowHelper
{
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [LibraryImport("user32.dll")]
    private static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll", EntryPoint = "GetWindowTextLengthW", SetLastError = true)]
    private static partial int GetWindowTextLength(nint hWnd);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowTextW", SetLastError = true)]
    private static partial int GetWindowText(nint hWnd, char* lpString, int nMaxCount);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryFullProcessImageName(nint hProcess, uint dwFlags, char* lpExeName, ref uint lpdwSize);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint hObject);

    public static string? GetActiveWindowTitle()
    {
        var handle = GetForegroundWindow();
        if (handle == 0)
            return null;

        var length = GetWindowTextLength(handle);
        if (length <= 0)
            return null;

        var capacity = length + 1;
        var buffer = new char[capacity];
        fixed (char* ptr = buffer)
        {
            var copied = GetWindowText(handle, ptr, capacity);
            return copied > 0 ? new string(ptr, 0, copied) : null;
        }
    }

    public static string GetActiveProcessPath()
    {
        var hWnd = GetForegroundWindow();
        if (hWnd == 0)
            return "";

        if (GetWindowThreadProcessId(hWnd, out var processId) == 0 || processId == 0)
            return "";

        var hProcess = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
        if (hProcess == 0)
            return "";

        try
        {
            var capacity = 1024u;
            var buffer = new char[capacity];
            fixed (char* ptr = buffer)
            {
                if (QueryFullProcessImageName(hProcess, 0, ptr, ref capacity) && capacity > 0)
                    return new string(ptr, 0, (int)capacity);
            }
            return "";
        }
        finally
        {
            CloseHandle(hProcess);
        }
    }

    public static string GetActiveProcessFileName()
    {
        var filePath = GetActiveProcessPath();
        return filePath.Length == 0 ? "" : Path.GetFileName(filePath);
    }
}
