using System.Diagnostics;
using JeekTools.Agents.Windows.Terminal;

namespace JeekTools.Agents.Windows;

public sealed class WindowsAgentLauncher(AgentCliLocator locator,
    IReadOnlyDictionary<string, T3CodeDesktop.DesktopProfile>? desktopProfiles = null) : IAgentLauncher
{
    public static string WorkspacePath(string directory) => Path.GetFullPath(directory);

    public static void OpenFolder(string directory)
    {
        var path = Directory.CreateDirectory(WorkspacePath(directory)).FullName;
        using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    public async Task<AgentLaunchResult> LaunchAsync(AgentLaunchPlan plan, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var request = plan.Request;
        var directory = request.WorkspaceDirectory;
        Directory.CreateDirectory(directory);
        if (plan.Instructions == "t3 app")
        {
            var profile = desktopProfiles != null && desktopProfiles.TryGetValue(plan.Provider.Provider.Id, out var configured)
                ? configured
                : T3CodeDesktop.T3CodeProfile;
            var result = await T3CodeDesktop.OpenWorkspaceAsync(directory, cancellationToken, locator, plan.Provider.ExecutablePath, profile).ConfigureAwait(false);
            return new(result.Success ? AgentLaunchStatus.ExternalOpened : AgentLaunchStatus.Failed, Message: result.Detail);
        }
        if (plan.LauncherUri != null)
        {
            var scheme = plan.LauncherUri.Scheme;
            if (string.IsNullOrWhiteSpace(scheme)
                || scheme.Equals("file", StringComparison.OrdinalIgnoreCase)
                || scheme.Equals("javascript", StringComparison.OrdinalIgnoreCase)
                || scheme.Equals("data", StringComparison.OrdinalIgnoreCase)
                || scheme.Equals("ms-msdt", StringComparison.OrdinalIgnoreCase))
            {
                return new(AgentLaunchStatus.Failed, Message: $"Blocked unsafe launcher URI scheme: {scheme}");
            }
            using var shell = Process.Start(new ProcessStartInfo(plan.LauncherUri.AbsoluteUri) { UseShellExecute = true });
            return new(AgentLaunchStatus.ExternalOpened);
        }
        if (plan.Command is not { } command) return new(AgentLaunchStatus.Unsupported);
        if (request.LaunchMode == AgentLaunchMode.EmbeddedTerminal)
        {
            var session = await Task.Run(() => ConPtySession.Start(command.FileName, command.Arguments,
                request.Columns, request.Rows, directory), cancellationToken).ConfigureAwait(false);
            return new(AgentLaunchStatus.TerminalCreated, session);
        }

        var start = new ProcessStartInfo(command.FileName) { WorkingDirectory = directory };
        if (request.LaunchMode == AgentLaunchMode.ExternalTerminal)
        {
            if (locator.FindWindowsTerminal() is { } wt)
            {
                start.FileName = wt;
                start.CreateNoWindow = true;
                start.ArgumentList.Add("-d");
                start.ArgumentList.Add(directory);
                start.ArgumentList.Add("--");
                start.ArgumentList.Add(command.FileName);
            }
            else start.UseShellExecute = true;
        }
        foreach (var arg in command.Arguments) start.ArgumentList.Add(arg);
        cancellationToken.ThrowIfCancellationRequested();
        using var process = Process.Start(start);
        return new(plan.Provider.Availability == AgentAvailability.InstallerAvailable
            ? AgentLaunchStatus.InstallerOpened : AgentLaunchStatus.ExternalOpened);
    }
}
