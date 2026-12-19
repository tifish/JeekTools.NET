using System.Runtime.InteropServices;

namespace JeekTools;

public static partial class EnvironmentHelper
{
    internal const int SM_CLEANBOOT = 67;

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int smIndex);

    public static bool IsSafeMode() => GetSystemMetrics(SM_CLEANBOOT) != 0;

    public static void SetBootToSafeMode()
    {
        using var _ = Admin.StartElevated("bcdedit.exe", "/set {current} safeboot Minimal");
    }

    public static void SetBootToNormalMode()
    {
        using var _ = Admin.StartElevated("bcdedit.exe", "/deletevalue {current} safeboot");
    }

    public static void ShutdownSystem()
    {
        using var _ = Admin.StartElevated("shutdown.exe", "/s /t 0");
    }

    public static void RebootSystem()
    {
        using var _ = Admin.StartElevated("shutdown.exe", "/r /t 0");
    }

    public static void HibernateSystem()
    {
        using var _ = Admin.StartElevated("shutdown.exe", "/h");
    }
}
