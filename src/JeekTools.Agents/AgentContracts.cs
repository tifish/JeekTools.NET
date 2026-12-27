using JeekTools.Agents.Acp;

namespace JeekTools.Agents;

public enum AgentAvailability
{
    Missing, Installed, ProtocolRegistered, WebLauncher, InstallerAvailable, UnsupportedPlatform
}

public enum AgentSurface { Terminal, Desktop, Ide, Acp, Api }
public enum AgentLaunchMode { EmbeddedTerminal, ExternalTerminal, Desktop, Ide, Acp, Api }
public enum AgentInstallKind { Command, DownloadPage, Instructions }
public enum AgentLaunchStatus
{
    Failed, TerminalCreated, AcpCreated, ExternalOpened, InstallerOpened, WorkspaceReady, Unsupported, Cancelled
}

public sealed record AgentCapabilities(
    bool SupportsWorkspace = false, bool SupportsInitialPrompt = false,
    bool SupportsNewConversation = false, bool SupportsResume = false);

public sealed record AgentSurfaceDescriptor(
    string Id, string DisplayName, AgentSurface Surface,
    IReadOnlyList<AgentLaunchMode> LaunchModes, AgentCapabilities Capabilities);

public sealed record AgentDescriptor(
    string Id, string DisplayName, IReadOnlyList<AgentSurfaceDescriptor> Surfaces,
    bool HideWhenUnavailable = false);

public sealed record AgentCommand(string FileName, IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string>? Environment = null);

public sealed record AgentInstallPlan(
    AgentInstallKind Kind, string DisplayText, AgentCommand? Command = null, Uri? DownloadPage = null);

/// <summary>Availability is per surface. A registered URI says nothing about CLI installation.</summary>
public sealed record AgentProviderInfo(
    AgentDescriptor Provider, AgentSurfaceDescriptor Surface, AgentAvailability Availability,
    string? ExecutablePath = null, Uri? LauncherUri = null, AgentInstallPlan? InstallPlan = null)
{
    public bool IsAvailableWithoutExecutable => Availability is AgentAvailability.ProtocolRegistered
        or AgentAvailability.WebLauncher;
    public bool IsAvailable => IsAvailableWithoutExecutable || Availability is AgentAvailability.Installed
        or AgentAvailability.InstallerAvailable;
    public bool CanAutoInstall => InstallPlan?.Kind == AgentInstallKind.Command;
    public string InstallHint => InstallPlan?.DisplayText ?? "";
}

public sealed record AgentLaunchRequest(
    string ProviderId, AgentLaunchMode LaunchMode, string WorkspaceDirectory,
    McpServerDefinition? McpServer = null, string? InitialPrompt = null,
    bool NewConversation = false, string? ResumeSessionId = null, string? SurfaceId = null,
    int Columns = 120, int Rows = 30);

public sealed record AgentLaunchPlan(
    AgentLaunchRequest Request, AgentProviderInfo Provider, AgentCommand? Command = null,
    Uri? LauncherUri = null, string? Instructions = null, AgentApiConfig? ApiConfig = null);

/// <summary>The caller owns the session returned for TerminalCreated or AcpCreated. External windows remain independent.</summary>
public sealed record AgentLaunchResult(
    AgentLaunchStatus Status, IAgentTerminalSession? Session = null, string? Message = null,
    IAgentAcpSession? AcpSession = null);

public interface IAgentProvider
{
    AgentDescriptor Descriptor { get; }
    Task<IReadOnlyList<AgentProviderInfo>> ProbeAsync(CancellationToken cancellationToken = default);
    AgentLaunchPlan Plan(AgentLaunchRequest request, AgentProviderInfo provider);
}

public interface IAgentDiscovery
{
    /// <summary>Returns available and missing surfaces ordered by provider and surface display name.</summary>
    Task<IReadOnlyList<AgentProviderInfo>> DiscoverAsync(
        bool forceRefresh = false, CancellationToken cancellationToken = default);
}

public interface IAgentLauncher
{
    Task<AgentLaunchResult> LaunchAsync(AgentLaunchPlan plan, CancellationToken cancellationToken = default);
}

public interface IAgentTerminalSession : IAsyncDisposable
{
    event Action<byte[]>? DataReceived;
    event Action<int>? Exited;
    void Write(byte[] data);
    void Resize(int columns, int rows);
    /// <summary>Plain text, with terminal control sequences removed, newest characters last.</summary>
    string GetRecentOutput(int maxChars = 1200);
}
