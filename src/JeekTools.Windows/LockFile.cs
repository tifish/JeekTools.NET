using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace JeekTools;

public sealed record LockingProcessInfo(
    int ProcessId,
    string ApplicationName,
    string ServiceShortName,
    uint SessionId
);

public static class LockFile
{
    [StructLayout(LayoutKind.Sequential)]
    private struct RM_UNIQUE_PROCESS
    {
        public readonly int dwProcessId;
        public readonly FILETIME ProcessStartTime;
    }

    private const int RmRebootReasonNone = 0;
    private const int CCH_RM_MAX_APP_NAME = 255;
    private const int CCH_RM_MAX_SVC_NAME = 63;

    private enum RM_APP_TYPE
    {
        RmUnknownApp = 0,
        RmMainWindow = 1,
        RmOtherWindow = 2,
        RmService = 3,
        RmExplorer = 4,
        RmConsole = 5,
        RmCritical = 1000,
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RM_PROCESS_INFO
    {
        public readonly RM_UNIQUE_PROCESS Process;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CCH_RM_MAX_APP_NAME + 1)]
        public readonly string strAppName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CCH_RM_MAX_SVC_NAME + 1)]
        public readonly string strServiceShortName;

        public readonly RM_APP_TYPE ApplicationType;
        public readonly uint AppStatus;
        public readonly uint TSSessionId;

        [MarshalAs(UnmanagedType.Bool)]
        public readonly bool bRestartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(
        uint pSessionHandle,
        uint nFiles,
        string[] rgsFilenames,
        uint nApplications,
        [In] RM_UNIQUE_PROCESS[]? rgApplications,
        uint nServices,
        string[]? rgsServiceNames
    );

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(
        out uint pSessionHandle,
        int dwSessionFlags,
        string strSessionKey
    );

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint pSessionHandle);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmGetList(
        uint dwSessionHandle,
        out uint pnProcInfoNeeded,
        ref uint pnProcInfo,
        [In] [Out] RM_PROCESS_INFO[]? rgAffectedApps,
        ref uint lpdwRebootReasons
    );

    /// <summary>
    /// Returns lightweight descriptors for processes locking the specified files without
    /// opening <see cref="Process"/> handles.
    /// </summary>
    public static List<LockingProcessInfo> WhoIsLockingInfo(params string[] paths)
    {
        if (paths.Length == 0)
            return [];

        var key = Guid.NewGuid().ToString("N");
        var res = RmStartSession(out var handle, 0, key);
        if (res != 0)
            throw new Win32Exception(res, "Could not begin Restart Manager session.");

        try
        {
            const int ERROR_MORE_DATA = 234;
            res = RmRegisterResources(handle, (uint)paths.Length, paths, 0, null, 0, null);
            if (res != 0)
                throw new Win32Exception(res, "Could not register file resources.");

            uint pnProcInfoNeeded = 0;
            uint pnProcInfo = 0;
            uint lpdwRebootReasons = RmRebootReasonNone;
            RM_PROCESS_INFO[]? processInfo = null;

            for (var attempt = 0; attempt < 4; attempt++)
            {
                res = RmGetList(
                    handle,
                    out pnProcInfoNeeded,
                    ref pnProcInfo,
                    processInfo,
                    ref lpdwRebootReasons
                );

                if (res == 0)
                    break;

                if (res != ERROR_MORE_DATA)
                    throw new Win32Exception(res, "Could not list processes locking resource.");

                processInfo = new RM_PROCESS_INFO[pnProcInfoNeeded];
                pnProcInfo = pnProcInfoNeeded;
            }

            if (res != 0)
                throw new Win32Exception(res, "Could not list processes locking resource after retries.");

            var result = new List<LockingProcessInfo>((int)pnProcInfo);
            if (processInfo is not null)
            {
                for (var i = 0; i < pnProcInfo; i++)
                {
                    result.Add(
                        new LockingProcessInfo(
                            processInfo[i].Process.dwProcessId,
                            processInfo[i].strAppName ?? "",
                            processInfo[i].strServiceShortName ?? "",
                            processInfo[i].TSSessionId
                        )
                    );
                }
            }

            return result;
        }
        finally
        {
            RmEndSession(handle);
        }
    }

    /// <summary>
    /// Find out what process(es) have a lock on the specified file(s).
    /// Callers are responsible for disposing the returned <see cref="Process"/> instances.
    /// Prefer <see cref="WhoIsLockingInfo"/> when only metadata or PIDs are needed.
    /// </summary>
    public static List<Process> WhoIsLocking(params string[] paths)
    {
        var infos = WhoIsLockingInfo(paths);
        var processes = new List<Process>(infos.Count);
        foreach (var info in infos)
        {
            try
            {
                processes.Add(Process.GetProcessById(info.ProcessId));
            }
            catch (ArgumentException)
            {
                // Process already exited.
            }
        }
        return processes;
    }
}
