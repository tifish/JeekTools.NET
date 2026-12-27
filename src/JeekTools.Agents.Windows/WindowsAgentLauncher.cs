using System.Diagnostics;
using JeekTools.Agents.Acp;
using JeekTools.Agents.Api;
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
        if (request.LaunchMode == AgentLaunchMode.Api && plan.ApiConfig is { } apiConfig)
        {
            return await LaunchApiAsync(plan, apiConfig, directory, cancellationToken).ConfigureAwait(false);
        }
        if (plan.Command is not { } command) return new(AgentLaunchStatus.Unsupported);
        if (request.LaunchMode == AgentLaunchMode.EmbeddedTerminal)
        {
            var session = await Task.Run(() => ConPtySession.Start(command.FileName, command.Arguments,
                request.Columns, request.Rows, directory, command.Environment), cancellationToken).ConfigureAwait(false);
            return new(AgentLaunchStatus.TerminalCreated, session);
        }
        if (request.LaunchMode == AgentLaunchMode.Acp)
        {
            return await LaunchAcpAsync(plan, command, directory, cancellationToken).ConfigureAwait(false);
        }

        var start = new ProcessStartInfo(command.FileName) { WorkingDirectory = directory };
        var hasEnv = command.Environment is { Count: > 0 };
        if (request.LaunchMode == AgentLaunchMode.ExternalTerminal)
        {
            if (locator.FindWindowsTerminal() is { } wt)
            {
                start.FileName = wt;
                start.CreateNoWindow = true;
                start.ArgumentList.Add("-d");
                start.ArgumentList.Add(directory);
                start.ArgumentList.Add("--");
                if (hasEnv)
                {
                    // An existing Windows Terminal server does not inherit the transient wt.exe
                    // environment, so set child env vars explicitly inside the spawned shell.
                    start.ArgumentList.Add("powershell.exe");
                    start.ArgumentList.Add("-NoLogo");
                    start.ArgumentList.Add("-NoProfile");
                    start.ArgumentList.Add("-Command");
                    start.ArgumentList.Add(BuildPowerShellEnvCommand(command));
                }
                else
                {
                    start.ArgumentList.Add(command.FileName);
                    foreach (var arg in command.Arguments) start.ArgumentList.Add(arg);
                }
            }
            else if (hasEnv)
            {
                start.UseShellExecute = false;
                ApplyEnvironment(start, command.Environment!);
                foreach (var arg in command.Arguments) start.ArgumentList.Add(arg);
            }
            else
            {
                start.UseShellExecute = true;
                foreach (var arg in command.Arguments) start.ArgumentList.Add(arg);
            }
        }
        else
        {
            if (hasEnv)
                ApplyEnvironment(start, command.Environment!);
            foreach (var arg in command.Arguments) start.ArgumentList.Add(arg);
        }
        cancellationToken.ThrowIfCancellationRequested();
        using var process = Process.Start(start);
        return new(plan.Provider.Availability == AgentAvailability.InstallerAvailable
            ? AgentLaunchStatus.InstallerOpened : AgentLaunchStatus.ExternalOpened);
    }

    private static void ApplyEnvironment(ProcessStartInfo start, IReadOnlyDictionary<string, string> environment)
    {
        foreach (var (key, value) in environment)
        {
            if (string.IsNullOrWhiteSpace(key))
                continue;
            start.Environment[key] = value.Contains('%')
                ? Environment.ExpandEnvironmentVariables(value)
                : value;
        }
    }

    public static string BuildPowerShellEnvCommand(AgentCommand command)
    {
        static string Quote(string s) => "'" + s.Replace("'", "''") + "'";
        var sb = new System.Text.StringBuilder();
        if (command.Environment != null)
        {
            foreach (var (key, value) in command.Environment)
            {
                if (string.IsNullOrWhiteSpace(key))
                    continue;
                var expanded = value.Contains('%') ? Environment.ExpandEnvironmentVariables(value) : value;
                sb.Append("[System.Environment]::SetEnvironmentVariable(")
                  .Append(Quote(key)).Append(", ")
                  .Append(Quote(expanded)).Append(", 'Process'); ");
            }
        }
        sb.Append("& ").Append(Quote(command.FileName));
        foreach (var arg in command.Arguments)
            sb.Append(' ').Append(Quote(arg));
        return sb.ToString();
    }

    private static async Task<AgentLaunchResult> LaunchAcpAsync(
        AgentLaunchPlan plan,
        AgentCommand command,
        string directory,
        CancellationToken cancellationToken)
    {
        var mcpServers = plan.Request.McpServer is { } mcp
            ? (IReadOnlyList<AcpMcpServer>)[new AcpMcpServer(mcp.Name, mcp.Command.Command, mcp.Command.Arguments, mcp.Command.Environment)]
            : [];
        var options = new AcpSessionOptions(
            WorkingDirectory: directory,
            DisplayName: plan.Provider.Provider.DisplayName,
            McpServers: mcpServers,
            AutoApprovePermission: AcpPermissionPolicies.FromMcpServer(plan.Request.McpServer));

        var transport = await Task.Run(
            () => StdioAcpTransport.Start(command.FileName, command.Arguments, directory, command.Environment),
            cancellationToken).ConfigureAwait(false);
        var session = new AcpSession(transport, options);
        try
        {
            await session.StartAsync(cancellationToken).ConfigureAwait(false);
            return new(AgentLaunchStatus.AcpCreated, AcpSession: session);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            var stderr = session.GetRecentStderr(400).Trim();
            await session.DisposeAsync().ConfigureAwait(false);
            var detail = string.IsNullOrEmpty(stderr) ? ex.Message : $"{ex.Message} ({stderr})";
            return new(AgentLaunchStatus.Failed, Message: detail);
        }
    }

    private static async Task<AgentLaunchResult> LaunchApiAsync(
        AgentLaunchPlan plan,
        AgentApiConfig apiConfig,
        string directory,
        CancellationToken cancellationToken)
    {
        var mcpServers = plan.Request.McpServer is { } mcp
            ? (IReadOnlyList<AcpMcpServer>)[new AcpMcpServer(mcp.Name, mcp.Command.Command, mcp.Command.Arguments, mcp.Command.Environment)]
            : [];
        var options = new AcpSessionOptions(
            WorkingDirectory: directory,
            DisplayName: plan.Provider.Provider.DisplayName,
            McpServers: mcpServers,
            AutoApprovePermission: AcpPermissionPolicies.FromMcpServer(plan.Request.McpServer));

        var session = new ApiAgentSession(apiConfig, options);
        try
        {
            await session.StartAsync(cancellationToken).ConfigureAwait(false);
            return new(AgentLaunchStatus.AcpCreated, AcpSession: session);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            await session.DisposeAsync().ConfigureAwait(false);
            return new(AgentLaunchStatus.Failed, Message: ex.Message);
        }
    }
}
