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

    private static readonly string[] ObsoleteRuntimeDirectories = ["Runtime", "lib", "runtimes", "ref"];

    public static int ApplyUpdate(
        string sourceDir,
        string targetAppDir,
        int? waitProcessId = null,
        Func<string, bool>? isPayloadFile = null,
        string? targetExeName = null,
        Action<string, Exception?>? onError = null,
        bool launchUpdatedExe = true,
        bool cleanObsoleteRuntimeFiles = true)
    {
        try
        {
            if (waitProcessId is > 0)
            {
                try
                {
                    using var oldProcess = Process.GetProcessById(waitProcessId.Value);
                    oldProcess.WaitForExit(15_000);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }

            var filter = isPayloadFile ?? IsDefaultPayloadFile;
            var copiedRelativePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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

                copiedRelativePaths.Add(NormalizeRelativePath(rel));
            }

            if (cleanObsoleteRuntimeFiles && copiedRelativePaths.Count > 0)
                CleanObsoleteRuntimeArtifacts(targetAppDir, copiedRelativePaths, filter);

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

    internal static void CleanObsoleteRuntimeArtifacts(
        string targetAppDir,
        HashSet<string> copiedRelativePaths,
        Func<string, bool> isPayloadFile)
    {
        if (!Directory.Exists(targetAppDir))
            return;

        // 1. Remove obsolete managed runtime folders (Runtime/, lib/, runtimes/, ref/)
        //    when the new release no longer ships anything inside them.
        foreach (var dirName in ObsoleteRuntimeDirectories)
        {
            var prefix = dirName + "/";
            if (!isPayloadFile(prefix) || HasPrefix(copiedRelativePaths, prefix))
                continue;

            var dirPath = Path.Combine(targetAppDir, dirName);
            if (Directory.Exists(dirPath))
                TryDeleteDirectoryBestEffort(dirPath);
        }

        // 2. Remove obsolete top-level managed/updater artifacts not present in the new release.
        try
        {
            foreach (var file in Directory.EnumerateFiles(targetAppDir, "*", SearchOption.TopDirectoryOnly))
            {
                var fileName = Path.GetFileName(file);
                if (copiedRelativePaths.Contains(fileName)
                    || !isPayloadFile(fileName)
                    || !IsObsoleteRootArtifact(fileName))
                {
                    continue;
                }

                TryDeleteFileBestEffort(file);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup.
        }

        // 3. Remove legacy Scripts/AutoUpdate.ps1 (used by pre-JeekTools.Update JeekLauncher).
        const string legacyScriptsUpdater = "Scripts/AutoUpdate.ps1";
        if (!copiedRelativePaths.Contains(legacyScriptsUpdater) && isPayloadFile(legacyScriptsUpdater))
        {
            var scriptsDir = Path.Combine(targetAppDir, "Scripts");
            var scriptPath = Path.Combine(scriptsDir, "AutoUpdate.ps1");
            if (File.Exists(scriptPath))
            {
                TryDeleteFileBestEffort(scriptPath);
                TryDeleteEmptyDirectoryBestEffort(scriptsDir);
            }
        }

        // 4. Remove obsolete satellite resource DLLs (*.resources.dll) in culture folders
        //    (e.g. zh-Hans/, ja/, fr/) and prune emptied culture folders.
        try
        {
            foreach (var subDir in Directory.EnumerateDirectories(targetAppDir, "*", SearchOption.TopDirectoryOnly))
            {
                var dirName = Path.GetFileName(subDir);
                if (string.IsNullOrEmpty(dirName) || !isPayloadFile(dirName + "/"))
                    continue;

                if (Directory.EnumerateDirectories(subDir).Any())
                    continue;

                var files = Directory.GetFiles(subDir);
                if (files.Length == 0
                    || !files.All(f => f.EndsWith(".resources.dll", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                foreach (var file in files)
                {
                    var rel = NormalizeRelativePath(Path.GetRelativePath(targetAppDir, file));
                    if (!copiedRelativePaths.Contains(rel) && isPayloadFile(rel))
                        TryDeleteFileBestEffort(file);
                }

                TryDeleteEmptyDirectoryBestEffort(subDir);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup.
        }
    }

    private static string NormalizeRelativePath(string relativePath) =>
        relativePath.Replace('\\', '/').TrimStart('/');

    private static bool HasPrefix(HashSet<string> paths, string prefix)
    {
        foreach (var path in paths)
        {
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsObsoleteRootArtifact(string fileName) =>
        fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
        || fileName.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)
        || fileName.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase)
        || fileName.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase)
        || fileName.EndsWith(".runtimeconfig.dev.json", StringComparison.OrdinalIgnoreCase)
        || fileName.Equals("AutoUpdate.ps1", StringComparison.OrdinalIgnoreCase)
        || fileName.Equals("version.txt", StringComparison.OrdinalIgnoreCase);

    private static void TryDeleteFileBestEffort(string path)
    {
        try
        {
            File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup; never fail the update on a locked legacy file.
        }
    }

    private static void TryDeleteEmptyDirectoryBestEffort(string path)
    {
        try
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
                Directory.Delete(path, recursive: false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup.
        }
    }

    private static void TryDeleteDirectoryBestEffort(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
            return;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Fall through to per-file best-effort cleanup when a single file inside is locked.
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                TryDeleteFileBestEffort(file);

            foreach (var dir in Directory.EnumerateDirectories(path, "*", SearchOption.AllDirectories)
                         .OrderByDescending(static d => d.Length))
            {
                TryDeleteEmptyDirectoryBestEffort(dir);
            }

            TryDeleteEmptyDirectoryBestEffort(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup.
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
            var insideStaging = string.Equals(fullApp, fullStage, StringComparison.OrdinalIgnoreCase)
                || fullApp.StartsWith(fullStage + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            if (Directory.Exists(fullStage) && !insideStaging)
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
