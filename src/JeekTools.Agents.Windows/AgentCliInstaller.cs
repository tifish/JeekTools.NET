using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace JeekTools.Agents.Windows;

/// <summary>
/// Runs the official preferred one-line installers for agent surfaces that publish one on
/// Windows, then re-probes <see cref="AgentCliLocator"/>. Surfaces whose official guidance
/// prefers a graphical installer show the vendor's download page instead.
/// </summary>
public static class AgentCliInstaller
{
    public sealed record InstallResult(bool Success, string Message, string? ExecutablePath);

    public static string GetInstallCommandSummary(AgentCliKind kind, AgentSurface surface) =>
        Plan(kind, surface).DisplayText;

    public static bool IsDownloadPage(string? hint) =>
        Uri.TryCreate(hint, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    /// <summary>Opens an official download page through the user's default browser.</summary>
    public static bool TryOpenDownloadPage(string? url, out string error)
    {
        error = "";
        if (!IsDownloadPage(url))
        {
            error = "The download URL is invalid.";
            return false;
        }

        try
        {
            using var _ = Process.Start(new ProcessStartInfo
            {
                FileName = url!,
                UseShellExecute = true,
            });
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static AgentInstallPlan Plan(AgentCliKind kind, AgentSurface surface) =>
        Plan(WindowsAgents.DefaultSurface(kind, surface)?.Install);

    public static AgentInstallPlan Plan(AgentInstallConfig? install) => install switch
    {
        { Kind: AgentInstallKind.DownloadPage, DownloadUrl: { } url } when IsDownloadPage(url) =>
            new(AgentInstallKind.DownloadPage, install.DisplayText ?? url, DownloadPage: new(url)),
        { Kind: AgentInstallKind.Command, Command: { Length: > 0 } exe } =>
            new(AgentInstallKind.Command, install.DisplayText ?? exe, new(exe, install.Arguments ?? [])),
        _ => new(AgentInstallKind.Instructions, install?.DisplayText ?? "")
    };

    public static async Task<InstallResult> InstallAsync(
        AgentInstallPlan plan, Func<string?> locate,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        progress?.Report($"Running: {plan.DisplayText}");

        try
        {
            var startInfo = CreateInstallProcessStartInfo(plan);
            var output = await RunProcessInExternalConsoleAsync(
                    startInfo,
                    progress,
                    cancellationToken)
                .ConfigureAwait(false);

            // PATH may have changed in the child process only; probe known install locations too.
            var path = locate();
            if (path is not null)
            {
                return new InstallResult(true, $"Installed successfully.\n{path}", path);
            }

            // One more pass after a short delay (some installers finish writing asynchronously).
            await Task.Delay(800, cancellationToken).ConfigureAwait(false);
            path = locate();
            if (path is not null)
                return new InstallResult(true, $"Installed successfully.\n{path}", path);

            var detail = string.IsNullOrWhiteSpace(output)
                ? "Installer finished but the CLI was not found on PATH or in the usual install folders."
                : "Installer finished but the CLI was not found.\n" + Truncate(output, 1500);
            return new InstallResult(false, detail, null);
        }
        catch (OperationCanceledException)
        {
            return new InstallResult(false, "Installation cancelled.", null);
        }
        catch (Exception ex)
        {
            return new InstallResult(false, ex.Message, null);
        }
    }

    /// <summary>
    /// Builds the visible external PowerShell process used for installation. Output remains in
    /// that console instead of being redirected into the app, so users can follow prompts,
    /// progress, and errors directly.
    /// </summary>
    public static ProcessStartInfo CreateInstallProcessStartInfo(
        AgentCliKind kind,
        AgentSurface surface) => CreateInstallProcessStartInfo(Plan(kind, surface));

    public static ProcessStartInfo CreateInstallProcessStartInfo(AgentInstallPlan plan)
    {
        var command = plan.Command ?? throw new InvalidOperationException("No install command.");
        var start = new ProcessStartInfo(command.FileName)
        {
            UseShellExecute = true,
            CreateNoWindow = false,
            WindowStyle = ProcessWindowStyle.Normal,
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        };
        foreach (var argument in command.Arguments) start.ArgumentList.Add(argument);
        return start;
    }

    private static async Task<string> RunProcessInExternalConsoleAsync(
        ProcessStartInfo startInfo,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        using var process = new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true,
        };

        if (!process.Start())
            throw new InvalidOperationException($"Failed to start {startInfo.FileName}.");

        progress?.Report("Installer opened in an external command window.");
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch { /* already exited */ }
            throw;
        }

        return process.ExitCode == 0
            ? ""
            : $"Installer exited with code {process.ExitCode}. See the external command window for details.";
    }

    private static string Truncate(string text, int max)
    {
        text = text.Trim();
        if (text.Length <= max)
            return text;
        return text[..max] + "…";
    }
}
