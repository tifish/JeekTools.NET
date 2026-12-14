using System;
using System.IO;
using Microsoft.Win32;

namespace JeekTools.Agents.Windows;

/// <summary>
/// Finds the installed agent executables on Windows — CLIs (<c>claude</c>, <c>codex</c>,
/// <c>grok</c>, <c>agy</c>) and the editors and desktop apps opened on a workspace folder.
/// </summary>
public class AgentProbeEnvironment
{
    /// <summary>
    /// Returns the registered shell command for a URI scheme, or <c>null</c> when Windows has
    /// no handler. Desktop protocol availability must be checked explicitly: ShellExecute can
    /// be invoked for any URI, but an unregistered scheme only fails after the user clicks it.
    /// </summary>
    public virtual string? FindProtocolHandler(string scheme)
    {
        if (!IsWellFormedScheme(scheme))
            return null;

        var subKey = $@"{scheme}\shell\open\command";
        try
        {
            using var currentUser = Registry.CurrentUser.OpenSubKey($@"Software\Classes\{subKey}");
            if (currentUser?.GetValue(null) is string userCommand
                && !string.IsNullOrWhiteSpace(userCommand))
            {
                return userCommand;
            }

            using var classesRoot = Registry.ClassesRoot.OpenSubKey(subKey);
            return classesRoot?.GetValue(null) is string machineCommand
                   && !string.IsNullOrWhiteSpace(machineCommand)
                ? machineCommand
                : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Whether Windows routes <paramref name="scheme"/> to any handler. Packaged apps
    /// (MSIX/Store) register the scheme key with only a <c>URL Protocol</c> value — activation
    /// runs through the package manifest, so there is no <c>shell\open\command</c> and
    /// <see cref="FindProtocolHandler"/> reports nothing even when the app is installed.
    /// Codex Desktop ships that way.
    /// </summary>
    public virtual bool IsUriSchemeRegistered(string scheme)
    {
        if (!IsWellFormedScheme(scheme))
            return false;

        try
        {
            using var currentUser = Registry.CurrentUser.OpenSubKey($@"Software\Classes\{scheme}");
            if (currentUser?.GetValue("URL Protocol") is not null)
                return true;

            using var classesRoot = Registry.ClassesRoot.OpenSubKey(scheme);
            return classesRoot?.GetValue("URL Protocol") is not null;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsWellFormedScheme(string scheme) =>
        !string.IsNullOrWhiteSpace(scheme)
        && scheme.All(ch => char.IsLetterOrDigit(ch) || ch is '+' or '-' or '.');

    public virtual string Folder(Environment.SpecialFolder folder) => Environment.GetFolderPath(folder);
    public virtual string? Variable(string name) => Environment.GetEnvironmentVariable(name);
    public virtual bool Exists(string path) => File.Exists(path);
    public virtual IEnumerable<string> Files(string directory, string pattern) =>
        Directory.Exists(directory) ? Directory.EnumerateFiles(directory, pattern) : [];
    public virtual string? LinkTarget(string path, bool directory) =>
        (directory ? (FileSystemInfo)new DirectoryInfo(path) : new FileInfo(path)).ResolveLinkTarget(true)?.FullName;
}

public sealed class AgentCliLocator(AgentProbeEnvironment environment)
{
    public static AgentCliLocator Default { get; } = new(new());
    public string? FindProtocolHandler(string scheme) => environment.FindProtocolHandler(scheme);
    public bool IsUriSchemeRegistered(string scheme) => environment.IsUriSchemeRegistered(scheme);

    private string? Variable(string name) => name.ToUpperInvariant() switch
    {
        "USERPROFILE" => environment.Folder(Environment.SpecialFolder.UserProfile),
        "LOCALAPPDATA" => environment.Folder(Environment.SpecialFolder.LocalApplicationData),
        "APPDATA" => environment.Folder(Environment.SpecialFolder.ApplicationData),
        "PROGRAMFILES" => environment.Folder(Environment.SpecialFolder.ProgramFiles),
        "PROGRAMFILES(X86)" => environment.Folder(Environment.SpecialFolder.ProgramFilesX86),
        "T3CODE_HOME" => EnumerateT3CodeHomes().First(),
        "GAMEBUDDY_DATA_ROOT" => ResolveGameBuddyDataRoot(),
        _ => environment.Variable(name)
    };

    public string? Locate(AgentProbeConfig? probe)
    {
        if (probe == null) return null;
        string Resolve(string path) => probe.ResolveLinks == false ? path : ResolveRealPath(path, probe.PreserveShims != false);
        foreach (var name in probe.EnvironmentVariables ?? [])
            if (Variable(name) is { Length: > 0 } file && environment.Exists(file)) return Resolve(file);
        foreach (var template in probe.Paths ?? [])
            if (AgentPaths.Expand(template, Variable) is { } path && environment.Exists(path)) return Resolve(path);
        foreach (var name in probe.Executables ?? [])
            if (FindOnPath(name) is { } found) return Resolve(found);
        if (probe.Strategy == "node-global")
        {
            string[] directories = [
                "%APPDATA%/npm", "%PNPM_HOME%", "%LOCALAPPDATA%/pnpm", "%LOCALAPPDATA%/Yarn/bin",
                "%USERPROFILE%/.yarn/bin", "%USERPROFILE%/.bun/bin", "%NVM_SYMLINK%", "%ProgramFiles%/nodejs",
                "%USERPROFILE%/scoop/shims", "%LOCALAPPDATA%/Microsoft/WinGet/Links"
            ];
            foreach (var directory in directories)
                if (AgentPaths.Expand(directory, Variable) is { } root)
                    foreach (var name in probe.Executables ?? [])
                    {
                        var candidate = Path.Combine(root, name);
                        if (environment.Exists(candidate)) return Resolve(candidate);
                    }
        }
        if (probe.Strategy == "t3-code") return FindT3CodeCli() ?? FindT3CodeDesktop();
        if (probe.Strategy == "gamebuddy") return FindGameBuddyCli() ?? FindGameBuddyDesktop();
        if (probe.Strategy is "grok-desktop" or "protocol-only")
            foreach (var scheme in probe.Schemes ?? [])
                if (TryExtractExecutableFromProtocolHandler(scheme) is { } exe) return Resolve(exe);
        return null;
    }

    /// <summary>
    /// Returns the <c>t3.cmd</c> launcher the T3 Code desktop app writes into its home
    /// (<c>%T3CODE_HOME%</c>, default <c>%USERPROFILE%\.t3</c>) on startup, or <c>null</c>.
    /// Only that location is probed: a bare <c>t3</c> on PATH is too generic a name to trust.
    /// </summary>
    public string? FindT3CodeCli()
    {
        foreach (var home in EnumerateT3CodeHomes())
        {
            var candidate = Path.Combine(home, "bin", "t3.cmd");
            if (environment.Exists(candidate))
                return candidate;
        }

        return null;
    }

    /// <summary>
    /// Returns the T3 Code desktop executable, or <c>null</c> if it is not installed. The file
    /// name carries the release channel (<c>T3 Code (Alpha).exe</c>, <c>T3 Code (Beta).exe</c>),
    /// so the per-user install folder is searched; the <c>t3code:</c> handler covers the rest.
    /// </summary>
    public string? FindT3CodeDesktop()
    {
        var localAppData = environment.Folder(Environment.SpecialFolder.LocalApplicationData);
        var installDir = Path.Combine(localAppData, "Programs", "t3code");
        try
        {
            if (environment.Files(installDir, "T3 Code*.exe").FirstOrDefault() is { } file)
                return file;
        }
        catch
        {
            // Fall through to the protocol handler.
        }

        // The handler command is `"<exe>" "%1"`.
        return TryExtractExecutableFromProtocolHandler("t3code");
    }

    /// <summary>
    /// Returns the <c>gamebuddy.cmd</c> launcher the GameBuddy desktop app writes into
    /// <c>%GAMEBUDDY_DATA_ROOT%\t3\bin</c> (default <c>%LOCALAPPDATA%\GameBuddy\data\t3\bin</c>)
    /// on startup, or <c>null</c>.
    /// </summary>
    public string? FindGameBuddyCli()
    {
        var candidate = Path.Combine(ResolveGameBuddyDataRoot(), "t3", "bin", "gamebuddy.cmd");
        return environment.Exists(candidate) ? candidate : null;
    }

    /// <summary>
    /// Returns the GameBuddy desktop executable, or <c>null</c> if it is not installed.
    /// Searches <c>%LOCALAPPDATA%\Programs\GameBuddy</c> first, then falls back to the
    /// <c>gamebuddy:</c> protocol handler.
    /// </summary>
    public string? FindGameBuddyDesktop()
    {
        var localAppData = environment.Folder(Environment.SpecialFolder.LocalApplicationData);
        var installDir = Path.Combine(localAppData, "Programs", "GameBuddy");
        var exact = Path.Combine(installDir, "GameBuddy.exe");
        if (environment.Exists(exact))
            return exact;
        try
        {
            if (environment.Files(installDir, "GameBuddy*.exe").FirstOrDefault() is { } file)
                return file;
        }
        catch
        {
            // Fall through to the protocol handler.
        }

        // The handler command is `"<exe>" "%1"`.
        return TryExtractExecutableFromProtocolHandler("gamebuddy");
    }

    private string ResolveGameBuddyDataRoot()
    {
        if (environment.Variable("GAMEBUDDY_DATA_ROOT") is { Length: > 0 } configured)
            return configured.Trim();

        return Path.Combine(
            environment.Folder(Environment.SpecialFolder.LocalApplicationData),
            "GameBuddy", "data");
    }

    private string? TryExtractExecutableFromProtocolHandler(string scheme)
    {
        if (FindProtocolHandler(scheme) is not { } command)
            return null;

        command = command.Trim();
        if (command.StartsWith('"'))
        {
            var end = command.IndexOf('"', 1);
            if (end > 1 && command[1..end] is var exe && environment.Exists(exe))
                return exe;
            return null;
        }

        // Unquoted command line such as `C:\Tools\Cursor\Cursor.exe %1`.
        var exeEnd = command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeEnd > 0)
        {
            var candidate = command[..(exeEnd + 4)];
            if (environment.Exists(candidate))
                return candidate;
        }

        return null;
    }

    private System.Collections.Generic.IEnumerable<string> EnumerateT3CodeHomes()
    {
        if (environment.Variable("T3CODE_HOME") is { Length: > 0 } configured)
        {
            yield return configured.Trim();
            yield break;
        }

        yield return Path.Combine(
            environment.Folder(Environment.SpecialFolder.UserProfile),
            ".t3");
    }

    /// <summary>
    /// Resolves symlinks and directory junctions so the CLI runs from its real install
    /// directory. The Codex standalone installer exposes codex.exe through a junction
    /// (%LOCALAPPDATA%\Programs\OpenAI\Codex\bin → ~\.codex\packages\standalone\current\bin),
    /// and codex.exe locates its Windows sandbox helpers in a codex-resources directory
    /// relative to its own path — launched through the junction that directory does not
    /// exist and sandboxed commands fail with "program not found".
    /// </summary>
    public string ResolveRealPath(string path, bool preserveShims = true)
    {
        try
        {
            if (environment.LinkTarget(path, false) is { } fileTarget)
            {
                // Keep argv[0]-dispatch shims (e.g. mise's codex.exe → mise.exe) unresolved:
                // the target binary picks its behavior from the invoked file name, so
                // launching the resolved path directly loses the tool identity.
                return !preserveShims || string.Equals(Path.GetFileName(fileTarget), Path.GetFileName(path), StringComparison.OrdinalIgnoreCase)
                    ? fileTarget
                    : path;
            }

            // The file itself is not a link; resolve the nearest ancestor directory that is.
            var suffix = Path.GetFileName(path);
            var dir = Path.GetDirectoryName(Path.GetFullPath(path));
            while (!string.IsNullOrEmpty(dir))
            {
                if (environment.LinkTarget(dir, true) is { } dirTarget)
                {
                    return Path.Combine(dirTarget, suffix);
                }

                suffix = Path.Combine(Path.GetFileName(dir), suffix);
                dir = Path.GetDirectoryName(dir);
            }
        }
        catch
        {
            // Resolution is best-effort; fall back to the discovered path.
        }

        return path;
    }

    public string? FindWindowsTerminal()
    {
        var path = Path.Combine(environment.Folder(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WindowsApps", "wt.exe");
        return environment.Exists(path) ? path : FindOnPath("wt.exe");
    }

    public string? FindOnPath(string fileName)
    {
        var pathVar = environment.Variable("PATH");
        if (string.IsNullOrEmpty(pathVar))
            return null;

        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string full;
            try
            {
                var cleanedDir = dir.Trim().Trim('"');
                if (cleanedDir.Length == 0)
                    continue;
                full = Path.Combine(cleanedDir, fileName);
            }
            catch
            {
                continue;
            }

            if (environment.Exists(full))
                return full;
        }

        return null;
    }
}
