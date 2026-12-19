using System.Runtime.InteropServices;

namespace JeekTools;

public static partial class UserActivityDetector
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetLastInputInfo(ref LASTINPUTINFO plii);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetTickCount();

    /// <summary>
    /// Gets the UTC time of the user's last input (keyboard or mouse).
    /// </summary>
    public static DateTime GetLastInputTime()
    {
        var idleMs = GetIdleTimeMs();
        return DateTime.UtcNow.AddMilliseconds(-idleMs);
    }

    /// <summary>
    /// Gets the user idle time in milliseconds.
    /// </summary>
    public static uint GetIdleTimeMs()
    {
        var lastInputInfo = new LASTINPUTINFO
        {
            cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>(),
        };

        if (GetLastInputInfo(ref lastInputInfo))
        {
            var currentTickCount = GetTickCount();
            return unchecked(currentTickCount - lastInputInfo.dwTime);
        }

        return 0;
    }

    /// <summary>
    /// Gets the user idle time.
    /// </summary>
    public static TimeSpan GetIdleTime() => TimeSpan.FromMilliseconds(GetIdleTimeMs());

    /// <summary>
    /// Checks if the user has been idle for longer than the specified time.
    /// </summary>
    public static bool IsIdleFor(TimeSpan idleThreshold) => GetIdleTime() >= idleThreshold;

    /// <summary>
    /// Checks if the user has been idle for longer than the specified number of seconds.
    /// </summary>
    public static bool IsIdleForSeconds(int seconds) =>
        seconds <= 0 || GetIdleTimeMs() >= (ulong)seconds * 1000UL;

    /// <summary>
    /// Checks if the user has been idle for longer than the specified number of minutes.
    /// </summary>
    public static bool IsIdleForMinutes(int minutes) =>
        minutes <= 0 || GetIdleTimeMs() >= (ulong)minutes * 60_000UL;
}
