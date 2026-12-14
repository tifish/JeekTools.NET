using System;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace JeekTools.Agents.Windows;

/// <summary>
/// Opens a workspace folder in T3 Code or a T3 Code-compatible desktop host.
/// Their URI links carry only a prompt, repository, or thread — never a local folder — so the
/// <c>app</c> CLI launcher each app ships is the one public way in. That command only talks to a
/// desktop app that is already running (over the app's local control pipe), so a cold start
/// launches the app and retries.
/// </summary>
public partial class T3CodeDesktop
{
    public sealed record OpenResult(bool Success, string? Detail);

    public sealed record DesktopProfile(
        string DisplayName,
        string CommandName,
        Func<AgentCliLocator, string?> FindCli,
        Func<AgentCliLocator, string?> FindDesktop);

    public static DesktopProfile T3CodeProfile { get; } = new(
        "T3 Code",
        "t3 app",
        static locator => locator.FindT3CodeCli(),
        static locator => locator.FindT3CodeDesktop());

    public static DesktopProfile FromSurface(string displayName, AgentProbeConfig? probe)
    {
        if (probe?.Strategy == "t3-code")
            return T3CodeProfile;

        var cliName = probe?.Paths?
            .Where(path => path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
            .Select(Path.GetFileNameWithoutExtension)
            .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)) is { } name
            ? $"{name} app"
            : "t3 app";
        return new(
            displayName,
            cliName,
            locator => locator.FindT3AppCli(probe),
            locator => locator.FindT3AppDesktop(probe));
    }

    private readonly DesktopProfile _profile;

    public T3CodeDesktop() : this(T3CodeProfile) { }

    public T3CodeDesktop(DesktopProfile profile) => _profile = profile;

    /// <summary>
    /// How long a cold-started app gets to bring up its control pipe. A failed attempt returns
    /// in about half a second, so the retries pace themselves.
    /// </summary>
    private static readonly TimeSpan StartupDeadline = TimeSpan.FromSeconds(45);

    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Upper bound for one <c>app</c> CLI run. The command waits up to 17 s for the app to
    /// answer, which includes creating the project and opening its thread.
    /// </summary>
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(30);

    public static Task<OpenResult> OpenWorkspaceAsync(
        string workspace,
        CancellationToken cancellationToken,
        AgentCliLocator? locator = null,
        string? executable = null,
        DesktopProfile? profile = null) =>
        new T3CodeDesktop(profile ?? T3CodeProfile).OpenAsync(workspace, locator ?? AgentCliLocator.Default, cancellationToken, executable);

    public async Task<OpenResult> OpenAsync(string workspace, AgentCliLocator locator, CancellationToken cancellationToken,
        string? executable = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var isCli = string.Equals(Path.GetExtension(executable), ".cmd", StringComparison.OrdinalIgnoreCase);
        var cli = isCli ? executable : _profile.FindCli(locator);
        string? lastError = null;
        if (cli is not null)
        {
            var first = await RunAppCommandAsync(cli, workspace, cancellationToken).ConfigureAwait(false);
            if (first.Success)
                return first;
            lastError = first.Detail;
        }

        // Unreachable is by far the common failure, but the CLI's wording is not a contract, so
        // any failure gets the app started. A second instance only reveals the running window.
        var app = !isCli && executable != null ? executable : _profile.FindDesktop(locator);
        if (app is null)
            return new OpenResult(false, lastError);

        cancellationToken.ThrowIfCancellationRequested();
        if (!TryStartApp(app, out var startError))
            return new OpenResult(false, startError);

        using var coldStart = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        coldStart.CancelAfter(StartupDeadline);
        try
        {
            while (true)
            {
                await Task.Delay(RetryInterval, coldStart.Token).ConfigureAwait(false);

                // The app writes its launcher on startup, so an install never opened before gains
                // one now.
                cli ??= _profile.FindCli(locator);
                if (cli is not null)
                {
                    var attempt = await RunAppCommandAsync(cli, workspace, coldStart.Token)
                        .ConfigureAwait(false);
                    if (attempt.Success)
                        return attempt;
                    lastError = attempt.Detail;
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new OpenResult(false, lastError ?? $"{_profile.DisplayName} startup timed out.");
        }
    }

    protected virtual bool TryStartApp(string exePath, out string? error)
    {
        error = null;
        try
        {
            var start = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = false,
                // Not the workspace: a long-lived process's current directory would keep the
                // folder from being renamed or deleted.
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? "",
            };
            start.Environment.Remove("ELECTRON_RUN_AS_NODE");
            Process.Start(start)?.Dispose();
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Runs <c>t3 app</c> with the workspace as its current directory, which the command opens
    /// when given no path. That keeps the folder out of the batch launcher's argument parsing,
    /// where characters such as <c>&amp;</c> or <c>%</c> in a connection name would not survive.
    /// </summary>
    protected virtual async Task<OpenResult> RunAppCommandAsync(
        string cliPath,
        string workspace,
        CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = cliPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = workspace,
        };
        psi.ArgumentList.Add("app");
        // The command refuses to run when it believes it is inside an SSH session.
        psi.Environment.Remove("SSH_CONNECTION");
        psi.Environment.Remove("SSH_TTY");
        psi.Environment.Remove("SSH_CLIENT");

        using var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start())
                return new OpenResult(false, $"Failed to start {cliPath}.");
        }
        catch (Exception ex)
        {
            return new OpenResult(false, ex.Message);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(AttemptTimeout);

        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Already gone.
            }

            await ObserveCancelledReadsAsync(stdout, stderr).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return new OpenResult(false, $"{_profile.CommandName} did not finish in time.");
        }

        string stdoutText;
        string stderrText;
        try
        {
            stdoutText = await stdout.ConfigureAwait(false);
            stderrText = await stderr.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await ObserveCancelledReadsAsync(stdout, stderr).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return new OpenResult(false, $"{_profile.CommandName} did not finish in time.");
        }

        var output = stdoutText + "\n" + stderrText;
        return process.ExitCode == 0
            ? new OpenResult(true, null)
            : new OpenResult(false, SummarizeError(output) ?? $"{_profile.CommandName} exited with code {process.ExitCode}.");
    }

    private static async Task ObserveCancelledReadsAsync(Task<string> stdout, Task<string> stderr)
    {
        try
        {
            await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
        catch
        {
            // Faults and cancellations are expected once the timeout fires or the process is killed.
        }
        finally
        {
            _ = stdout.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            _ = stderr.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
    }

    /// <summary>
    /// The first message line of the CLI's error log, without its timestamp, log level, and
    /// error class name — the stack trace that follows it is no use in a status bar.
    /// </summary>
    public static string? SummarizeError(string output)
    {
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
                continue;

            line = LogPrefix().Replace(line, "");
            line = ErrorClassPrefix().Replace(line, "");
            return line.Length > 0 ? line : null;
        }

        return null;
    }

    // "[11:52:50.223] ERROR (#11): "
    [GeneratedRegex(@"^\[[\d:.]+\]\s+[A-Z]+\s+(\(#\d+\):\s*)?")]
    private static partial Regex LogPrefix();

    // "DesktopAppUnreachableError: "
    [GeneratedRegex(@"^[A-Za-z]+Error:\s*")]
    private static partial Regex ErrorClassPrefix();
}
