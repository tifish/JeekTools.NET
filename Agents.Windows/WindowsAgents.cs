using System.Security.Principal;

namespace JeekTools.Agents.Windows;

/// <summary>Identity of a local agent the AI panel can launch.</summary>
public enum AgentCliKind
{
    /// <summary>
    /// Google's replacement for Gemini CLI. One agent shipping three programs — the
    /// <c>agy</c> terminal agent, the 2.0 desktop app, and the IDE — so it is one provider
    /// whose run mode picks the surface.
    /// </summary>
    Antigravity,

    Claude,
    Codex,
    Copilot,
    Grok,
    OpenCode,
    Pi,

    /// <summary>
    /// T3 Code: a desktop host that runs Claude, Codex, and others on a project folder.
    /// It has no terminal surface of its own, so it is offered in Desktop mode only.
    /// </summary>
    T3Code,
}

public static class WindowsAgents
{
    internal const string CopilotLauncher = "https://github.com/copilot/app/launch?open=ghapp%3A%2F%2F";

    public static AgentRuntime Create(AgentProbeEnvironment? environment = null,
        string? piExtension = null, Func<bool>? isElevated = null, TimeProvider? clock = null)
    {
        var locator = environment == null ? AgentCliLocator.Default : new AgentCliLocator(environment);
        WindowsAgentProvider Provider(AgentCliKind kind, string label, params AgentSurface[] surfaces) =>
            new(kind, label, surfaces, locator, piExtension, isElevated ?? IsElevated);
        return new(new AgentCatalog([
            Provider(AgentCliKind.Antigravity, "Antigravity", AgentSurface.Terminal, AgentSurface.Desktop, AgentSurface.Ide),
            Provider(AgentCliKind.Claude, "Claude", AgentSurface.Terminal, AgentSurface.Desktop),
            Provider(AgentCliKind.Codex, "Codex", AgentSurface.Terminal, AgentSurface.Desktop),
            Provider(AgentCliKind.Copilot, "GitHub Copilot", AgentSurface.Terminal, AgentSurface.Desktop),
            Provider(AgentCliKind.Grok, "Grok", AgentSurface.Terminal, AgentSurface.Desktop),
            Provider(AgentCliKind.OpenCode, "OpenCode", AgentSurface.Terminal),
            Provider(AgentCliKind.Pi, "Pi", AgentSurface.Terminal),
            Provider(AgentCliKind.T3Code, "T3 Code", AgentSurface.Desktop)
        ], clock), new WindowsAgentLauncher(locator));
    }

    public static string Id(AgentCliKind kind) =>
        kind == AgentCliKind.T3Code ? "t3-code" : kind.ToString().ToLowerInvariant();

    private static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static IReadOnlyList<string> BuildInteractiveArguments(AgentCliKind kind,
        McpServerDefinition? server, string? piExtension, Func<bool>? isElevated = null)
    {
        if (kind == AgentCliKind.Codex)
            return (isElevated ?? IsElevated)()
                ? ["--no-alt-screen", "-c", "features.daemon_auto_start=false"]
                : ["--no-alt-screen"];
        if (kind == AgentCliKind.Pi && !string.IsNullOrWhiteSpace(piExtension))
            return ["--extension", piExtension];
        if (server == null) return [];
        var approval = server.Approval;
        if (kind == AgentCliKind.Copilot && approval.Mode == McpApprovalMode.AllowServer)
            return [$"--allow-tool={server.Name}"];
        if (approval.Mode is not (McpApprovalMode.AllowServer or McpApprovalMode.AllowSelectedTools)
            || approval.Tools is not { Count: > 0 } tools) return [];
        return kind switch
        {
            AgentCliKind.Claude => ["--allowedTools", string.Join(',', tools.Select(n => $"mcp__{server.Name}__{n}"))],
            AgentCliKind.Grok => tools.SelectMany(n => new[] { "--allow", $"MCPTool({server.Name}__{n})" }).ToArray(),
            _ => []
        };
    }

    /// <summary>
    /// Builds the registered-protocol URI that opens the workspace in the desktop app.
    /// Claude: <c>claude://code/new?folder=...</c>. Codex: <c>codex://threads/new?path=...</c>,
    /// which starts the app when it is not running and opens a new thread on that folder.
    /// Copilot's documented deep links cannot carry an arbitrary local path, so its official web
    /// launcher opens the app home; the generated workspace is still prepared first.
    /// Returns null when the kind has no desktop protocol.
    /// </summary>
    public static string? BuildDesktopProtocolUri(AgentCliKind kind, string workspacePath)
    {
        if (string.IsNullOrWhiteSpace(workspacePath))
            return null;

        string absolute;
        try
        {
            absolute = Path.GetFullPath(workspacePath);
        }
        catch
        {
            return null;
        }

        var encoded = Uri.EscapeDataString(absolute);
        return kind switch
        {
            AgentCliKind.Claude => $"claude://code/new?folder={encoded}",
            AgentCliKind.Codex => $"codex://threads/new?path={encoded}",
            AgentCliKind.Copilot =>
                CopilotLauncher,
            _ => null,
        };
    }

    /// <summary>Arguments for executable-backed desktop surfaces.</summary>
    public static IReadOnlyList<string> BuildDesktopArguments(
        AgentCliKind kind,
        string workspacePath)
    {
        if (string.IsNullOrWhiteSpace(workspacePath))
            return Array.Empty<string>();

        return kind switch
        {
            // Only reached when Codex Desktop is not installed: `codex app` then opens the
            // app installer. An installed app is opened through its deep link instead.
            AgentCliKind.Codex => ["app", workspacePath],
            AgentCliKind.Antigravity or AgentCliKind.Grok => [workspacePath],
            _ => Array.Empty<string>(),
        };
    }
}

public sealed class WindowsAgentProvider : IAgentProvider
{
    private readonly AgentCliLocator _locator;
    private readonly string? _piExtension;
    private readonly Func<bool> _isElevated;
    public AgentCliKind Kind { get; }
    public AgentDescriptor Descriptor { get; }

    internal WindowsAgentProvider(AgentCliKind kind, string label, AgentSurface[] surfaces,
        AgentCliLocator locator, string? piExtension, Func<bool> isElevated)
    {
        Kind = kind;
        _locator = locator;
        _piExtension = piExtension;
        _isElevated = isElevated;
        Descriptor = new(WindowsAgents.Id(kind), label, surfaces.Select(surface =>
            new AgentSurfaceDescriptor(surface.ToString().ToLowerInvariant(),
                surface == AgentSurface.Terminal ? "CLI" : surface == AgentSurface.Ide ? "IDE" : "Desktop",
                surface, surface switch
                {
                    AgentSurface.Terminal => [AgentLaunchMode.EmbeddedTerminal, AgentLaunchMode.ExternalTerminal],
                    AgentSurface.Ide => [AgentLaunchMode.Ide],
                    _ => [AgentLaunchMode.Desktop]
                }, new(SupportsWorkspace: surface != AgentSurface.Desktop || kind != AgentCliKind.Copilot,
                    SupportsNewConversation: surface == AgentSurface.Desktop && kind is AgentCliKind.Claude or AgentCliKind.Codex)))
            .ToArray());
    }

    public Task<IReadOnlyList<AgentProviderInfo>> ProbeAsync(CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<AgentProviderInfo>>(() => Descriptor.Surfaces.Select(Probe).ToArray(), cancellationToken);

    private AgentProviderInfo Probe(AgentSurfaceDescriptor surface)
    {
        var path = _locator.Locate(Kind, surface.Surface);
        var availability = path == null ? AgentAvailability.Missing : AgentAvailability.Installed;
        Uri? uri = null;
        if (surface.Surface == AgentSurface.Desktop)
        {
            if (Kind == AgentCliKind.Copilot)
            {
                availability = AgentAvailability.WebLauncher;
                uri = new(WindowsAgents.CopilotLauncher);
            }
            else if (Kind is AgentCliKind.Claude or AgentCliKind.Codex)
            {
                if (_locator.IsUriSchemeRegistered(Descriptor.Id))
                {
                    availability = AgentAvailability.ProtocolRegistered;
                    uri = new(Descriptor.Id + ":");
                }
                else if (Kind == AgentCliKind.Codex && path != null)
                    availability = AgentAvailability.InstallerAvailable;
                else availability = AgentAvailability.Missing;
            }
        }
        return new(Descriptor, surface, availability, path, uri, AgentCliInstaller.Plan(Kind, surface.Surface));
    }

    public AgentLaunchPlan Plan(AgentLaunchRequest request, AgentProviderInfo provider)
    {
        if (provider.Provider != Descriptor || !provider.IsAvailable
            || !provider.Surface.LaunchModes.Contains(request.LaunchMode))
            throw new ArgumentException("The selected surface cannot launch this request.", nameof(provider));
        var workspace = Path.GetFullPath(request.WorkspaceDirectory);
        request = request with { WorkspaceDirectory = workspace };
        if (provider.IsAvailableWithoutExecutable)
            return new(request, provider, LauncherUri: new(WindowsAgents.BuildDesktopProtocolUri(Kind, workspace)!));
        if (Kind == AgentCliKind.T3Code)
            return new(request, provider, Instructions: "t3 app");
        var args = provider.Surface.Surface switch
        {
            AgentSurface.Terminal => WindowsAgents.BuildInteractiveArguments(Kind, request.McpServer, _piExtension, _isElevated),
            AgentSurface.Ide => [workspace],
            _ => WindowsAgents.BuildDesktopArguments(Kind, workspace)
        };
        return new(request, provider, new(provider.ExecutablePath!, args));
    }
}
