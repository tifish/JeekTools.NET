using System.Diagnostics;

namespace JeekTools.Update;

/// <summary>
/// Self-update applier executed by the newly extracted executable (<c>--apply-update &lt;appDir&gt; &lt;oldPid&gt;</c>).
/// Waits for the old process to exit, copies payload files into the target app directory,
/// and relaunches the updated app without spawning PowerShell or console windows.
/// </summary>
public static class SelfUpdateApplier
{
    public const string ApplyUpdateArgument = "--apply-update";

    /// <summary>Launches the staged executable in apply-update mode; caller should exit immediately afterward.</summary>
    public static void LaunchApplyUpdate(string newExePath, string targetAppDir, int? currentProcessId = null)
    {
        var pid = currentProcessId ?? Environment.ProcessId;
        Process.Start(new ProcessStartInfo(newExePath)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(newExePath)!,
            ArgumentList = { ApplyUpdateArgument, targetAppDir.TrimEnd('\\', '/'), pid.ToString() },
        });
    }

    /// <summary>
    /// Call at the very top of <c>Program.Main</c> (before single-instance locks or UI init).
    /// Returns true if this invocation handled <c>--apply-update</c> and the process should exit with <paramref name="exitCode"/>.
    /// </summary>
    public static bool TryHandleApplyUpdate(
        string[] args,
        out int exitCode,
        Func<string, bool>? isPayloadFile = null,
        string? targetExeName = null,
        Action<string, Exception?>? onError = null)
    {
        if (args.Length < 3 || !string.Equals(args[0], ApplyUpdateArgument, StringComparison.Ordinal))
        {
            exitCode = 0;
            return false;
        }

        var sourceDir = Path.GetDirectoryName(Environment.ProcessPath);
        if (string.IsNullOrEmpty(sourceDir))
            sourceDir = AppContext.BaseDirectory;
        var exeName = targetExeName ?? Path.GetFileName(Environment.ProcessPath ?? "");
        int? waitPid = int.TryParse(args[2], out var pid) ? pid : null;
        exitCode = ApplyUpdate(sourceDir, args[1], waitPid, isPayloadFile, exeName, onError, launchUpdatedExe: true);
        return true;
    }

    public static int ApplyUpdate(
        string sourceDir,
        string targetAppDir,
        int? waitProcessId = null,
        Func<string, bool>? isPayloadFile = null,
        string? targetExeName = null,
        Action<string, Exception?>? onError = null,
        bool launchUpdatedExe = true)
    {
        try
        {
            if (waitProcessId is > 0)
            {
                try { Process.GetProcessById(waitProcessId.Value).WaitForExit(15_000); }
                catch (ArgumentException) { }
            }

            var filter = isPayloadFile ?? IsDefaultPayloadFile;
            foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(sourceDir, file);
                if (!filter(rel))
                    continue;

                var target = Path.Combine(targetAppDir, rel);
                var parent = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);

                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        File.Copy(file, target, overwrite: true);
                        break;
                    }
                    catch (IOException) when (attempt < 20)
                    {
                        Thread.Sleep(250);
                    }
                }
            }

            if (launchUpdatedExe && !string.IsNullOrWhiteSpace(targetExeName))
            {
                var updatedExe = Path.Combine(targetAppDir, targetExeName);
                if (File.Exists(updatedExe))
                {
                    Process.Start(new ProcessStartInfo(updatedExe)
                    {
                        UseShellExecute = false,
                        WorkingDirectory = targetAppDir,
                    });
                }
            }

            return 0;
        }
        catch (Exception ex)
        {
            onError?.Invoke("Failed to apply update files.", ex);
            return 1;
        }
    }

    /// <summary>Default payload filter: preserves user data under <c>data/</c>.</summary>
    public static bool IsDefaultPayloadFile(string relativePath) =>
        !relativePath.Replace('\\', '/').StartsWith("data/", StringComparison.OrdinalIgnoreCase);

    /// <summary>Checks whether <paramref name="appDir"/> is writable by the current user.</summary>
    public static bool IsDirectoryWritable(string appDir)
    {
        try
        {
            var probe = Path.Combine(appDir, ".update-write-test");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Removes staged update files after the updated app launches from its normal directory.</summary>
    public static void CleanUpStaging(string stagingRoot, string currentAppDir)
    {
        try
        {
            var fullStage = Path.GetFullPath(stagingRoot).TrimEnd('\\', '/');
            var fullApp = Path.GetFullPath(currentAppDir).TrimEnd('\\', '/');
            if (Directory.Exists(fullStage)
                && !fullApp.StartsWith(fullStage, StringComparison.OrdinalIgnoreCase))
            {
                Directory.Delete(fullStage, recursive: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup.
        }
    }
}
