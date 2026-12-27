using System.Security.Principal;
using JeekTools.Agents.Api;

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
    Custom,
    DeepSeekHarness,
}

public static class WindowsAgents
{
    private static readonly AgentRegistryConfig Defaults = AgentRegistryConfig.Defaults;

    public static (AgentRegistryConfig Baseline, IReadOnlySet<string> T3ProviderIds) LoadBaseline(
        bool discoverT3Acp = false, AgentProbeEnvironment? environment = null)
    {
        var baseline = Defaults;
        var t3Ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (discoverT3Acp)
        {
            var locator = environment == null ? AgentCliLocator.Default : new AgentCliLocator(environment);
            var discovered = T3CodeAcpDiscovery.DiscoverProviders(locator);
            if (discovered.Count > 0)
            {
                foreach (var item in discovered)
                    t3Ids.Add(item.Id);
                baseline = AgentRegistryConfig.Merge(baseline, new() { Providers = [.. discovered] });
            }
        }
        return (baseline, t3Ids);
    }

    public static AgentRuntime Create(AgentProbeEnvironment? environment = null,
        string? piExtension = null, Func<bool>? isElevated = null, TimeProvider? clock = null,
        AgentRegistryConfig? config = null, IAgentConfigStore? store = null,
        bool discoverT3Acp = false, IAgentConfigStore? sharedStore = null)
    {
        if (config != null && store != null) throw new ArgumentException("Specify either config or store.");
        var locator = environment == null ? AgentCliLocator.Default : new AgentCliLocator(environment);
        var sharedOverlay = sharedStore?.Load();
        var appOverlay = config ?? store?.Load();
        var effectiveDiscoverT3 = appOverlay?.DiscoverT3Acp ?? sharedOverlay?.DiscoverT3Acp ?? discoverT3Acp;
        var baseline = Defaults;
        if (effectiveDiscoverT3)
        {
            var discovered = T3CodeAcpDiscovery.DiscoverProviders(locator);
            if (discovered.Count > 0)
                baseline = AgentRegistryConfig.Merge(baseline, new() { Providers = [.. discovered] });
        }
        var effective = baseline;
        if (sharedOverlay != null)
            effective = AgentRegistryConfig.Merge(effective, sharedOverlay);
        if (appOverlay != null)
            effective = AgentRegistryConfig.Merge(effective, appOverlay);
        var targets = McpConfigCatalog.FromConfig(effective);
        var patches = effective.ProjectTargets.Where(t => t.Enabled != false && t.Format == McpConfigCatalog.ConfigFormat.CordisPatch)
            .ToDictionary(t => t.Id, t => t.Path!, StringComparer.OrdinalIgnoreCase);
        var providers = effective.Providers.Where(p => p.Enabled != false && p.Surfaces?.Any(s => s.Enabled != false) == true)
            .Select(p => new WindowsAgentProvider(p, locator, patches, piExtension, isElevated ?? IsElevated))
            .ToArray();
        var desktopProfiles = providers
            .Where(p => p.DesktopAppProfile is not null)
            .ToDictionary(p => p.Descriptor.Id, p => p.DesktopAppProfile!, StringComparer.OrdinalIgnoreCase);
        return new(new AgentCatalog(providers, clock), new WindowsAgentLauncher(locator, desktopProfiles),
            targets);
    }

    internal static AgentSurfaceConfig? DefaultSurface(AgentCliKind kind, AgentSurface surface) =>
        Defaults.Providers.FirstOrDefault(p => p.Id == Id(kind))?.Surfaces?.FirstOrDefault(s => s.Surface == surface);

    public static string Id(AgentCliKind kind) =>
        kind switch
        {
            AgentCliKind.T3Code => "t3-code",
            AgentCliKind.DeepSeekHarness => "deepseek-harness",
            _ => kind.ToString().ToLowerInvariant()
        };

    private static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static IReadOnlyList<string> BuildInteractiveArguments(AgentCliKind kind,
        McpServerDefinition? server, string? piExtension, Func<bool>? isElevated = null) =>
        Arguments(DefaultSurface(kind, AgentSurface.Terminal)?.Launch ?? new(),
            new(Id(kind), AgentLaunchMode.EmbeddedTerminal, "", server), piExtension, isElevated ?? IsElevated);

    public static string? BuildDesktopProtocolUri(AgentCliKind kind, string workspacePath)
    {
        var launch = DefaultSurface(kind, AgentSurface.Desktop)?.Launch;
        if (string.IsNullOrWhiteSpace(workspacePath) || (launch?.DeepLink ?? launch?.WebUrl) is not { } uri)
            return null;
        try { return Expand(uri, new(Id(kind), AgentLaunchMode.Desktop, Path.GetFullPath(workspacePath))); }
        catch (ArgumentException) { return null; }
    }

    public static IReadOnlyList<string> BuildDesktopArguments(AgentCliKind kind, string workspacePath) =>
        string.IsNullOrWhiteSpace(workspacePath) ? [] :
            Arguments(DefaultSurface(kind, AgentSurface.Desktop)?.Launch ?? new(),
                new(Id(kind), AgentLaunchMode.Desktop, workspacePath), null, IsElevated);

    internal static string Expand(string template, AgentLaunchRequest request, string? tool = null,
        string? csv = null, string? scheme = null) =>
        System.Text.RegularExpressions.Regex.Replace(template, @"\{(\w+)\}", match => match.Groups[1].Value switch
        {
            "workspace" => request.WorkspaceDirectory,
            "workspace_uri" => Uri.EscapeDataString(request.WorkspaceDirectory),
            "prompt" => request.InitialPrompt ?? "",
            "resume" => request.ResumeSessionId ?? "",
            "scheme" => scheme ?? "",
            "server" => request.McpServer?.Name ?? "",
            "tool" => tool ?? "",
            "tools_csv" => csv ?? "",
            _ => match.Value
        });

    internal static IReadOnlyList<string> Arguments(AgentLaunchConfig launch, AgentLaunchRequest request,
        string? piExtension, Func<bool> elevated)
    {
        var args = new List<string>();
        var approval = request.McpServer?.Approval;
        var tools = approval?.Tools ?? [];
        var effectiveTools = approval?.Mode == McpApprovalMode.AllowServer && tools.Count == 0
            ? (IReadOnlyList<string>)["*"]
            : tools;
        var csv = approval?.Mode == McpApprovalMode.AllowServer && tools.Count == 0
            ? (launch.ToolTemplate is { } tpl && tpl.Contains("__{tool}")
                ? Expand(tpl.Replace("__{tool}", ""), request)
                : Expand(launch.ToolTemplate ?? "{tool}", request, "*"))
            : string.Join(',', tools.Select(t => Expand(launch.ToolTemplate ?? "{tool}", request, t)));
        void Append(string[]? group)
        {
            if (group == null || (effectiveTools.Count == 0 && group.Any(a => a.Contains("{tools_csv}")))) return;
            if (group.Any(a => a.Contains("{tool}")))
            {
                foreach (var tool in effectiveTools)
                    args.AddRange(group.Select(a => Expand(a, request, tool, csv)));
            }
            else args.AddRange(group.Select(a => Expand(a, request, csv: csv)));
        }
        Append(launch.Arguments);
        if (launch.Strategy == "codex-elevated-no-daemon" && elevated())
            args.AddRange(["-c", "features.daemon_auto_start=false"]);
        if (launch.Strategy == "pi-extension" && !string.IsNullOrWhiteSpace(piExtension))
            args.AddRange(["--extension", piExtension]);
        Append(launch.ExtraArguments);
        Append(approval?.Mode switch
        {
            McpApprovalMode.AllowServer => launch.AllowServer,
            McpApprovalMode.AllowSelectedTools => launch.AllowSelectedTools,
            McpApprovalMode.Ask => launch.Ask,
            McpApprovalMode.ClientDefault => launch.ClientDefault,
            _ => null
        });
        return args;
    }
}

public sealed class WindowsAgentProvider : IAgentProvider
{
    private readonly AgentCliLocator _locator;
    private readonly IReadOnlyDictionary<string, string> _patches;
    private readonly string? _piExtension;
    private readonly Func<bool> _isElevated;
    private readonly Dictionary<string, AgentSurfaceConfig> _surfaces;
    private readonly IReadOnlyDictionary<string, string>? _providerEnvironment;
    public AgentCliKind Kind { get; }
    public AgentDescriptor Descriptor { get; }
    public T3CodeDesktop.DesktopProfile? DesktopAppProfile { get; }

    internal WindowsAgentProvider(AgentProviderConfig config, AgentCliLocator locator,
        IReadOnlyDictionary<string, string> patches, string? piExtension, Func<bool> isElevated)
    {
        Kind = Enum.GetValues<AgentCliKind>().FirstOrDefault(k => WindowsAgents.Id(k) == config.Id, AgentCliKind.Custom);
        _locator = locator;
        _patches = patches;
        _piExtension = piExtension;
        _isElevated = isElevated;
        _providerEnvironment = config.Environment;
        _surfaces = config.Surfaces!.Where(s => s.Enabled != false).ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        var surfaces = _surfaces.Values.Select(Describe).ToArray();
        if (surfaces.DistinctBy(s => s.Surface).Count() != surfaces.Length)
            throw new ArgumentException($"Duplicate surface type for {config.Id}.");
        Descriptor = new(config.Id, config.DisplayName ?? config.Id, surfaces, config.HideWhenUnavailable ?? false);
        DesktopAppProfile = _surfaces.Values.FirstOrDefault(s => s.Launch?.Strategy == "t3-code-app") is { } t3Surface
            ? T3CodeDesktop.FromSurface(Descriptor.DisplayName, t3Surface.Probe)
            : null;
    }

    private static AgentSurfaceDescriptor Describe(AgentSurfaceConfig config)
    {
        var surface = config.Surface ?? (config.Id.Equals("cli", StringComparison.OrdinalIgnoreCase)
            ? AgentSurface.Terminal : Enum.Parse<AgentSurface>(config.Id, true));
        AgentLaunchMode[] supported = surface switch
        {
            AgentSurface.Terminal => [AgentLaunchMode.EmbeddedTerminal, AgentLaunchMode.ExternalTerminal],
            AgentSurface.Desktop => [AgentLaunchMode.Desktop],
            AgentSurface.Ide => [AgentLaunchMode.Ide],
            AgentSurface.Acp => [AgentLaunchMode.Acp],
            AgentSurface.Api => [AgentLaunchMode.Api],
            _ => throw new ArgumentException("Invalid surface.")
        };
        var modes = config.LaunchModes ?? supported;
        if (modes.Length == 0 || modes.Except(supported).Any()) throw new ArgumentException("Invalid launch modes.");
        return new(config.Id, config.DisplayName ?? config.Id, surface, modes,
            new(config.SupportsWorkspace ?? true, config.SupportsInitialPrompt ?? false,
                config.SupportsNewConversation ?? false, config.SupportsResume ?? false));
    }

    public Task<IReadOnlyList<AgentProviderInfo>> ProbeAsync(CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<AgentProviderInfo>>(() => Descriptor.Surfaces.Select(Probe).ToArray(), cancellationToken);

    private AgentProviderInfo Probe(AgentSurfaceDescriptor surface)
    {
        var config = _surfaces[surface.Id];
        if (surface.Surface == AgentSurface.Api)
        {
            var api = config.Launch?.Api;
            var hasModel = api != null
                && (!string.IsNullOrWhiteSpace(api.Model) || api.Models?.Any(m => !string.IsNullOrWhiteSpace(m)) == true);
            var env = MergeEnvironment(_providerEnvironment, config.Launch?.Environment);
            var resolvedKey = api != null ? ResolveApiKey(api, env) : null;
            var keyOk = !string.IsNullOrWhiteSpace(resolvedKey) || (api != null && LlmApiClient.IsLoopbackBaseUrl(api.BaseUrl));
            var apiAvailable = hasModel && keyOk;
            AgentInstallPlan? apiHint = null;
            if (!apiAvailable)
            {
                var detail = !hasModel
                    ? "Configure a model in AI Agent settings."
                    : !string.IsNullOrWhiteSpace(api?.ApiKeyEnv)
                        ? $"Set environment variable {api.ApiKeyEnv} or configure an API key."
                        : "Configure an API key in AI Agent settings.";
                apiHint = new AgentInstallPlan(AgentInstallKind.Instructions, detail);
            }
            return new(Descriptor, surface, apiAvailable ? AgentAvailability.Installed : AgentAvailability.Missing, InstallPlan: apiHint);
        }
        var requiredOk = _locator.AllRequiredFilesExist(config.Probe?.RequiredFiles);
        var path = requiredOk ? _locator.Locate(config.Probe) : null;
        var availability = path == null || config.Probe?.Strategy == "protocol-only" ? AgentAvailability.Missing
            : config.Launch?.InstallerFallback == true ? AgentAvailability.InstallerAvailable : AgentAvailability.Installed;
        Uri? uri = null;
        if (config.Launch?.DeepLink is { Length: > 0 }
            && config.Probe?.Schemes?.FirstOrDefault(_locator.IsUriSchemeRegistered) is { } scheme)
        {
            availability = AgentAvailability.ProtocolRegistered;
            uri = new(scheme + ":");
        }
        else if (config.Launch?.WebUrl is { Length: > 0 } web)
        {
            availability = AgentAvailability.WebLauncher;
            uri = new(web);
        }
        return new(Descriptor, surface, availability, path, uri, AgentCliInstaller.Plan(config.Install));
    }

    public AgentLaunchPlan Plan(AgentLaunchRequest request, AgentProviderInfo provider)
    {
        if (provider.Provider != Descriptor || !provider.IsAvailable
            || !provider.Surface.LaunchModes.Contains(request.LaunchMode))
            throw new ArgumentException("The selected surface cannot launch this request.", nameof(provider));
        request = request with { WorkspaceDirectory = Path.GetFullPath(request.WorkspaceDirectory) };
        var launch = _surfaces[provider.Surface.Id].Launch ?? new();
        if (provider.IsAvailableWithoutExecutable)
        {
            var uri = provider.Availability == AgentAvailability.WebLauncher ? launch.WebUrl : launch.DeepLink;
            return new(request, provider, LauncherUri: new(WindowsAgents.Expand(uri!, request, scheme: provider.LauncherUri!.Scheme)));
        }
        if (launch.Strategy == "t3-code-app") return new(request, provider, Instructions: "t3 app");
        if (request.LaunchMode == AgentLaunchMode.Api)
        {
            var api = launch.Api ?? throw new InvalidOperationException("Missing API configuration.");
            var env = MergeEnvironment(_providerEnvironment, launch.Environment);
            var resolvedKey = ResolveApiKey(api, env);
            var effectiveApi = string.IsNullOrWhiteSpace(api.ApiKey) && !string.IsNullOrWhiteSpace(resolvedKey)
                ? api with { ApiKey = resolvedKey }
                : api;
            return new(request, provider, ApiConfig: effectiveApi);
        }
        var args = WindowsAgents.Arguments(launch, request, _piExtension, _isElevated);
        if (launch.CordisPatchTarget is { } id && _patches.TryGetValue(id, out var relative))
        {
            var path = Path.GetFullPath(relative, request.WorkspaceDirectory);
            if (CordisPatch.ContainsManagedServer(path, request.McpServer?.Name))
                args = [.. args, "--patch", path];
        }
        return new(request, provider, new(provider.ExecutablePath!, args, MergeEnvironment(_providerEnvironment, launch.Environment)));
    }

    private static IReadOnlyDictionary<string, string>? MergeEnvironment(
        IReadOnlyDictionary<string, string>? providerEnv,
        IReadOnlyDictionary<string, string>? surfaceEnv)
    {
        if (providerEnv == null || providerEnv.Count == 0)
            return surfaceEnv;
        if (surfaceEnv == null || surfaceEnv.Count == 0)
            return providerEnv;
        var merged = new Dictionary<string, string>(providerEnv, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in surfaceEnv)
            merged[key] = value;
        return merged;
    }

    private string? ResolveApiKey(AgentApiConfig api, IReadOnlyDictionary<string, string>? env) =>
        LlmApiClient.ResolveApiKey(api, name =>
            env != null && env.TryGetValue(name, out var configured) && !string.IsNullOrWhiteSpace(configured)
                ? configured
                : _locator.Variable(name));
}
