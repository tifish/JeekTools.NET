namespace JeekTools.Agents;

/// <summary>Explicit registrations only. The cache belongs to this catalog and its probe environment.</summary>
public sealed class AgentCatalog : IAgentDiscovery
{
    private readonly Lock _gate = new();
    private IReadOnlyList<AgentProviderInfo>? _snapshot;
    private long _timestamp;
    private long _version;
    private readonly TimeProvider _clock;
    private readonly Dictionary<string, IAgentProvider> _providers;

    public AgentCatalog(IEnumerable<IAgentProvider> providers, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _providers = providers.OrderBy(p => p.Descriptor.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(p => p.Descriptor.Id, StringComparer.OrdinalIgnoreCase);
    }

    public IEnumerable<IAgentProvider> Providers => _providers.Values;
    public IAgentProvider this[string id] => _providers[id];

    public async Task<IReadOnlyList<AgentProviderInfo>> DiscoverAsync(
        bool forceRefresh = false, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        long version;
        lock (_gate)
        {
            if (!forceRefresh && _snapshot != null && _clock.GetElapsedTime(_timestamp) < TimeSpan.FromSeconds(5))
                return _snapshot;
            version = ++_version;
        }

        var groups = await Task.WhenAll(Providers.Select(async p =>
        {
            try
            {
                return await p.ProbeAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return Array.Empty<AgentProviderInfo>();
            }
        })).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = Array.AsReadOnly(groups.SelectMany(group =>
            group.OrderBy(info => info.Surface.DisplayName, StringComparer.OrdinalIgnoreCase)).ToArray());
        lock (_gate)
        {
            if (version == _version)
            {
                _snapshot = snapshot;
                _timestamp = _clock.GetTimestamp();
            }
        }
        return snapshot;
    }
}

public sealed class AgentRuntime(AgentCatalog catalog, IAgentLauncher launcher,
    McpConfigCatalog.Targets? targets = null) : IAgentDiscovery
{
    public AgentCatalog Catalog => catalog;
    public McpConfigCatalog.Targets Targets => targets ?? McpConfigCatalog.BuiltIn;

    public Task<IReadOnlyList<AgentProviderInfo>> DiscoverAsync(
        bool forceRefresh = false, CancellationToken cancellationToken = default) =>
        catalog.DiscoverAsync(forceRefresh, cancellationToken);

    private async Task<AgentProviderInfo?> ResolveAsync(AgentLaunchRequest request, CancellationToken token) =>
        (await DiscoverAsync(false, token).ConfigureAwait(false)).FirstOrDefault(info =>
            info.Provider.Id.Equals(request.ProviderId, StringComparison.OrdinalIgnoreCase)
            && (request.SurfaceId == null || info.Surface.Id.Equals(request.SurfaceId, StringComparison.OrdinalIgnoreCase))
            && info.Surface.LaunchModes.Contains(request.LaunchMode));

    public async Task<AgentInstallPlan?> GetInstallPlanAsync(AgentLaunchRequest request, CancellationToken token = default) =>
        (await ResolveAsync(request, token).ConfigureAwait(false))?.InstallPlan;

    public async Task<AgentLaunchPlan?> PlanAsync(AgentLaunchRequest request, CancellationToken token = default)
    {
        var info = await ResolveAsync(request, token).ConfigureAwait(false);
        if (info?.IsAvailable != true) return null;
        var caps = info.Surface.Capabilities;
        if ((request.InitialPrompt != null && !caps.SupportsInitialPrompt)
            || (request.ResumeSessionId != null && !caps.SupportsResume)
            || (request.NewConversation && !caps.SupportsNewConversation)) return null;
        return catalog[request.ProviderId].Plan(request, info);
    }

    public async Task<AgentLaunchResult> OpenAsync(AgentLaunchRequest request, CancellationToken token = default)
    {
        var plan = await PlanAsync(request, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return plan == null ? new(AgentLaunchStatus.Unsupported)
            : await launcher.LaunchAsync(plan, token).ConfigureAwait(false);
    }
}
