using System.Text.RegularExpressions;

namespace JeekTools.Agents;

public enum AgentProviderSource
{
    BuiltIn,
    T3Code,
    Custom
}

public sealed record WellKnownEnvVar(string Name, bool IsDirectoryPath = false);

public sealed class EditableEnvironmentEntry
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}

public sealed class EditableApiModel
{
    public AgentApiProtocol Protocol { get; set; } = AgentApiProtocol.OpenAiCompatible;
    public string BaseUrl { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public string ApiKeyEnv { get; set; } = "";
    public string Model { get; set; } = "";
    public List<string> Models { get; set; } = [];
    public string SystemPrompt { get; set; } = "";
    public string MaxTokens { get; set; } = "";
}

public sealed class EditableSurfaceModel
{
    public string Id { get; set; } = "";
    public AgentSurface Surface { get; set; }
    public string DisplayName { get; set; } = "";
    public bool IsBaseline { get; init; }
    public bool Enabled { get; set; } = true;
    public string Command { get; set; } = "";
    public List<string> Arguments { get; set; } = [];
    public List<string> ExtraArguments { get; set; } = [];
    public List<EditableEnvironmentEntry> Environment { get; set; } = [];
    public EditableApiModel? Api { get; set; }
    public AgentSurfaceConfig? BaselineSurface { get; init; }
    public AgentSurfaceConfig? ExistingOverlay { get; init; }

    /// <summary>
    /// True when the user edits the full <see cref="Arguments"/> list (ACP surfaces and custom CLI);
    /// false for built-in CLI/Desktop/IDE surfaces where <see cref="ExtraArguments"/> are appended.
    /// </summary>
    public bool EditsFullArguments => Surface == AgentSurface.Acp || (Surface != AgentSurface.Api && !IsBaseline);
}

public sealed class EditableProviderModel
{
    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public AgentProviderSource Source { get; init; }
    public bool IsNew { get; set; }
    public bool Enabled { get; set; } = true;
    public bool HideWhenUnavailable { get; set; }
    public List<EditableEnvironmentEntry> Environment { get; set; } = [];
    public List<EditableSurfaceModel> Surfaces { get; set; } = [];
    public AgentProviderConfig? BaselineProvider { get; init; }
    public AgentProviderConfig? ExistingOverlay { get; init; }

    public bool IsPureAcp => Surfaces.Count == 1 && Surfaces[0].Surface == AgentSurface.Acp;
    public bool IsPureApi => Surfaces.Count == 1 && Surfaces[0].Surface == AgentSurface.Api;
    public bool HasAcpSurface => Surfaces.Any(s => s.Surface == AgentSurface.Acp);
    public bool HasApiSurface => Surfaces.Any(s => s.Surface == AgentSurface.Api);
    public bool HasTerminalSurface => Surfaces.Any(s => s.Surface == AgentSurface.Terminal);
}

public enum AgentConfigValidationErrorKind
{
    EmptyProviderId,
    InvalidProviderId,
    DuplicateProviderId,
    EmptyDisplayName,
    MissingCustomCommand,
    EmptyEnvironmentKey,
    MissingApiModel,
    InvalidApiBaseUrl,
    MissingApiCredentials,
    InvalidApiMaxTokens
}

public sealed record AgentConfigValidationError(
    AgentConfigValidationErrorKind Kind,
    string ProviderId,
    string? Detail = null);

/// <summary>
/// Pure, UI-agnostic state and minimal-overlay diff builder for editing the shared
/// JeekTools <c>Agents.json</c> configuration across Avalonia or other UI hosts.
/// </summary>
public sealed partial class AgentConfigEditorState
{
    private readonly AgentRegistryConfig _existingOverlay;
    private readonly bool _defaultDiscoverT3Acp;

    public bool DiscoverT3Acp { get; set; }
    public List<EditableProviderModel> Providers { get; }

    private AgentConfigEditorState(
        AgentRegistryConfig existingOverlay,
        bool discoverT3Acp,
        bool defaultDiscoverT3Acp,
        List<EditableProviderModel> providers)
    {
        _existingOverlay = existingOverlay;
        DiscoverT3Acp = discoverT3Acp;
        _defaultDiscoverT3Acp = defaultDiscoverT3Acp;
        Providers = providers;
    }

    public static AgentConfigEditorState Load(
        AgentRegistryConfig baseline,
        AgentRegistryConfig existingOverlay,
        IReadOnlySet<string>? t3ProviderIds = null,
        bool defaultDiscoverT3Acp = true)
    {
        var effective = AgentRegistryConfig.Merge(baseline, existingOverlay);
        var baselineById = baseline.Providers.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        var overlayById = existingOverlay.Providers.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);

        var providers = new List<EditableProviderModel>();
        foreach (var eff in effective.Providers)
        {
            baselineById.TryGetValue(eff.Id, out var baseProvider);
            overlayById.TryGetValue(eff.Id, out var overProvider);
            var source = baseProvider == null
                ? AgentProviderSource.Custom
                : t3ProviderIds != null && t3ProviderIds.Contains(eff.Id)
                    ? AgentProviderSource.T3Code
                    : AgentProviderSource.BuiltIn;

            providers.Add(CreateProviderModel(eff, baseProvider, overProvider, source));
        }

        var discoverT3 = existingOverlay.DiscoverT3Acp ?? defaultDiscoverT3Acp;
        return new AgentConfigEditorState(existingOverlay, discoverT3, defaultDiscoverT3Acp, providers);
    }

    private static EditableProviderModel CreateProviderModel(
        AgentProviderConfig eff,
        AgentProviderConfig? baseProvider,
        AgentProviderConfig? overProvider,
        AgentProviderSource source)
    {
        var baseSurfaces = (baseProvider?.Surfaces ?? [])
            .ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        var overSurfaces = (overProvider?.Surfaces ?? [])
            .ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);

        var surfaces = new List<EditableSurfaceModel>();
        foreach (var effSurface in eff.Surfaces ?? [])
        {
            baseSurfaces.TryGetValue(effSurface.Id, out var baseSurface);
            overSurfaces.TryGetValue(effSurface.Id, out var overSurface);

            var surfaceKind = ResolveSurfaceKind(effSurface);
            var command = ExtractCommandForEditor(effSurface, baseSurface, source);

            surfaces.Add(new EditableSurfaceModel
            {
                Id = effSurface.Id,
                Surface = surfaceKind,
                DisplayName = effSurface.DisplayName ?? effSurface.Id,
                IsBaseline = baseSurface != null,
                Enabled = effSurface.Enabled != false,
                Command = command,
                Arguments = [.. effSurface.Launch?.Arguments ?? []],
                ExtraArguments = [.. effSurface.Launch?.ExtraArguments ?? []],
                Environment = ToEnvList(effSurface.Launch?.Environment),
                Api = surfaceKind == AgentSurface.Api ? ToEditableApi(effSurface.Launch?.Api) : null,
                BaselineSurface = baseSurface,
                ExistingOverlay = overSurface
            });
        }

        var providerEnv = ToEnvList(eff.Environment);

        // For pure single-surface ACP providers (T3 or custom), fold surface env into provider env
        // when editing so the user sees one clean Environment Variables table.
        if (surfaces.Count == 1 && surfaces[0].Surface == AgentSurface.Acp && surfaces[0].Environment.Count > 0)
        {
            foreach (var entry in surfaces[0].Environment)
            {
                var existing = providerEnv.FirstOrDefault(e => e.Key.Equals(entry.Key, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                    existing.Value = entry.Value;
                else
                    providerEnv.Add(new EditableEnvironmentEntry { Key = entry.Key, Value = entry.Value });
            }
            surfaces[0].Environment.Clear();
        }

        return new EditableProviderModel
        {
            Id = eff.Id,
            DisplayName = eff.DisplayName ?? eff.Id,
            Source = source,
            Enabled = eff.Enabled != false,
            HideWhenUnavailable = eff.HideWhenUnavailable ?? false,
            Environment = providerEnv,
            Surfaces = surfaces,
            BaselineProvider = baseProvider,
            ExistingOverlay = overProvider
        };
    }

    public EditableProviderModel AddCustomApi(string displayName = "Custom API", AgentApiProtocol protocol = AgentApiProtocol.OpenAiCompatible)
    {
        var id = GenerateUniqueId("custom-api");
        var model = new EditableProviderModel
        {
            Id = id,
            DisplayName = displayName,
            Source = AgentProviderSource.Custom,
            IsNew = true,
            Enabled = true,
            HideWhenUnavailable = false,
            Surfaces =
            [
                new EditableSurfaceModel
                {
                    Id = "api",
                    Surface = AgentSurface.Api,
                    DisplayName = "API",
                    IsBaseline = false,
                    Enabled = true,
                    Api = new EditableApiModel { Protocol = protocol }
                }
            ]
        };
        Providers.Add(model);
        return model;
    }

    public EditableProviderModel AddCustomAcp(string displayName = "Custom ACP")
    {
        var id = GenerateUniqueId("custom-acp");
        var model = new EditableProviderModel
        {
            Id = id,
            DisplayName = displayName,
            Source = AgentProviderSource.Custom,
            IsNew = true,
            Enabled = true,
            HideWhenUnavailable = false,
            Surfaces =
            [
                new EditableSurfaceModel
                {
                    Id = "acp",
                    Surface = AgentSurface.Acp,
                    DisplayName = "ACP",
                    IsBaseline = false,
                    Enabled = true,
                    Command = "",
                    Arguments = []
                }
            ]
        };
        Providers.Add(model);
        return model;
    }

    public EditableProviderModel AddCustomCli(string displayName = "Custom CLI")
    {
        var id = GenerateUniqueId("custom-cli");
        var model = new EditableProviderModel
        {
            Id = id,
            DisplayName = displayName,
            Source = AgentProviderSource.Custom,
            IsNew = true,
            Enabled = true,
            HideWhenUnavailable = false,
            Surfaces =
            [
                new EditableSurfaceModel
                {
                    Id = "terminal",
                    Surface = AgentSurface.Terminal,
                    DisplayName = "CLI",
                    IsBaseline = false,
                    Enabled = true,
                    Command = "",
                    Arguments = []
                }
            ]
        };
        Providers.Add(model);
        return model;
    }

    public EditableSurfaceModel? AddAcpSurface(EditableProviderModel provider)
    {
        if (provider.HasAcpSurface)
            return provider.Surfaces.First(s => s.Surface == AgentSurface.Acp);

        var surface = new EditableSurfaceModel
        {
            Id = "acp",
            Surface = AgentSurface.Acp,
            DisplayName = "ACP",
            IsBaseline = false,
            Enabled = true,
            Command = "",
            Arguments = []
        };
        provider.Surfaces.Add(surface);
        return surface;
    }

    public EditableSurfaceModel? AddApiSurface(EditableProviderModel provider, AgentApiProtocol protocol = AgentApiProtocol.OpenAiCompatible)
    {
        if (provider.HasApiSurface)
            return provider.Surfaces.First(s => s.Surface == AgentSurface.Api);

        var surface = new EditableSurfaceModel
        {
            Id = "api",
            Surface = AgentSurface.Api,
            DisplayName = "API",
            IsBaseline = false,
            Enabled = true,
            Api = new EditableApiModel { Protocol = protocol }
        };
        provider.Surfaces.Add(surface);
        return surface;
    }

    public bool RemoveSurface(EditableProviderModel provider, EditableSurfaceModel surface)
    {
        if (surface.IsBaseline || provider.Surfaces.Count <= 1)
            return false;
        return provider.Surfaces.Remove(surface);
    }

    public bool RemoveProvider(EditableProviderModel provider)
    {
        if (provider.Source != AgentProviderSource.Custom)
            return false;
        return Providers.Remove(provider);
    }

    public bool ResetProvider(EditableProviderModel provider)
    {
        if (provider.BaselineProvider == null)
            return false;

        var index = Providers.IndexOf(provider);
        if (index < 0)
            return false;

        Providers[index] = CreateProviderModel(provider.BaselineProvider, provider.BaselineProvider, null, provider.Source);
        return true;
    }

    public IReadOnlyList<AgentConfigValidationError> Validate()
    {
        var errors = new List<AgentConfigValidationError>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var provider in Providers)
        {
            var id = provider.Id.Trim();
            if (string.IsNullOrWhiteSpace(id))
            {
                errors.Add(new(AgentConfigValidationErrorKind.EmptyProviderId, provider.DisplayName));
                continue;
            }

            if (provider.Source == AgentProviderSource.Custom && !ValidIdRegex().IsMatch(id))
                errors.Add(new(AgentConfigValidationErrorKind.InvalidProviderId, id));

            if (!seenIds.Add(id))
                errors.Add(new(AgentConfigValidationErrorKind.DuplicateProviderId, id));

            if (string.IsNullOrWhiteSpace(provider.DisplayName))
                errors.Add(new(AgentConfigValidationErrorKind.EmptyDisplayName, id));

            if (provider.Environment.Any(e => string.IsNullOrWhiteSpace(e.Key) && !string.IsNullOrWhiteSpace(e.Value)))
                errors.Add(new(AgentConfigValidationErrorKind.EmptyEnvironmentKey, id));

            foreach (var surface in provider.Surfaces)
            {
                if (surface.Environment.Any(e => string.IsNullOrWhiteSpace(e.Key) && !string.IsNullOrWhiteSpace(e.Value)))
                    errors.Add(new(AgentConfigValidationErrorKind.EmptyEnvironmentKey, id, surface.DisplayName));

                if (surface.Surface == AgentSurface.Api)
                {
                    if (provider.Enabled && surface.Enabled)
                        ValidateApiSurface(id, surface, errors);
                }
                else if (!surface.IsBaseline && provider.Enabled && surface.Enabled && string.IsNullOrWhiteSpace(surface.Command))
                {
                    errors.Add(new(AgentConfigValidationErrorKind.MissingCustomCommand, id, surface.DisplayName));
                }
            }
        }

        return errors;
    }

    /// <summary>
    /// Builds the minimal overlay <see cref="AgentRegistryConfig"/> containing only user overrides
    /// and custom providers while preserving untouched non-UI sections (such as MCP targets).
    /// </summary>
    public AgentRegistryConfig BuildOverlay()
    {
        var overlayProviders = new List<AgentProviderConfig>();

        foreach (var provider in Providers)
        {
            var built = provider.Source == AgentProviderSource.Custom
                ? BuildCustomProvider(provider)
                : BuildBaselineOverride(provider);
            if (built != null)
                overlayProviders.Add(built);
        }

        bool? discoverT3 = DiscoverT3Acp == _defaultDiscoverT3Acp && _existingOverlay.DiscoverT3Acp is null
            ? null
            : DiscoverT3Acp;

        return new AgentRegistryConfig
        {
            DiscoverT3Acp = discoverT3,
            Providers = [.. overlayProviders],
            ProjectTargets = _existingOverlay.ProjectTargets,
            GlobalTargets = _existingOverlay.GlobalTargets
        };
    }

    private static AgentProviderConfig BuildCustomProvider(EditableProviderModel provider)
    {
        var id = provider.Id.Trim();
        var displayName = provider.DisplayName.Trim();
        var providerEnv = ToEnvDict(provider.Environment);
        var surfaces = new List<AgentSurfaceConfig>();

        foreach (var surface in provider.Surfaces)
        {
            if (surface.Surface == AgentSurface.Api)
            {
                var apiConfig = BuildApiConfig(surface.Api, surface.ExistingOverlay?.Launch?.Api);
                var apiLaunch = (surface.ExistingOverlay?.Launch ?? new AgentLaunchConfig()) with
                {
                    Api = apiConfig,
                    Environment = ToEnvDict(surface.Environment)
                };
                surfaces.Add(new AgentSurfaceConfig(
                    Id: surface.Id,
                    Surface: AgentSurface.Api,
                    DisplayName: string.IsNullOrWhiteSpace(surface.DisplayName) ? "API" : surface.DisplayName.Trim(),
                    LaunchModes: [AgentLaunchMode.Api],
                    Probe: null,
                    Launch: apiLaunch,
                    Install: null,
                    Enabled: surface.Enabled ? null : false,
                    SupportsWorkspace: true,
                    SupportsInitialPrompt: true,
                    SupportsNewConversation: true));
                continue;
            }

            var command = surface.Command.Trim();
            var args = CleanArgs(surface.Arguments);
            var surfaceEnv = ToEnvDict(surface.Environment);

            // For single-surface custom ACP, keep env on Launch.Environment (matches T3 format);
            // provider-level env stays clean when empty.
            if (provider.IsPureAcp && providerEnv != null)
            {
                surfaceEnv = MergeEnv(providerEnv, surfaceEnv);
                providerEnv = null;
            }

            var probe = BuildCustomProbe(command, args, surface.ExistingOverlay?.Probe);
            var launch = (surface.ExistingOverlay?.Launch ?? new AgentLaunchConfig()) with
            {
                Arguments = args.Length > 0 ? args : null,
                Environment = surfaceEnv
            };

            surfaces.Add(new AgentSurfaceConfig(
                Id: surface.Id,
                Surface: surface.Surface,
                DisplayName: string.IsNullOrWhiteSpace(surface.DisplayName) ? DefaultSurfaceDisplayName(surface.Surface) : surface.DisplayName.Trim(),
                LaunchModes: DefaultLaunchModes(surface.Surface),
                Probe: probe,
                Launch: HasLaunchContent(launch) ? launch : null,
                Install: surface.ExistingOverlay?.Install,
                Enabled: surface.Enabled ? null : false,
                SupportsWorkspace: true,
                SupportsInitialPrompt: surface.Surface == AgentSurface.Acp ? true : surface.ExistingOverlay?.SupportsInitialPrompt,
                SupportsNewConversation: surface.Surface == AgentSurface.Acp ? true : surface.ExistingOverlay?.SupportsNewConversation,
                SupportsResume: surface.ExistingOverlay?.SupportsResume));
        }

        return new AgentProviderConfig(
            Id: id,
            DisplayName: displayName,
            Surfaces: [.. surfaces],
            Enabled: provider.Enabled ? null : false,
            HideWhenUnavailable: provider.HideWhenUnavailable ? true : null,
            Environment: providerEnv);
    }

    private static AgentProviderConfig? BuildBaselineOverride(EditableProviderModel provider)
    {
        var baseProvider = provider.BaselineProvider!;
        var existing = provider.ExistingOverlay;

        var trimmedName = provider.DisplayName.Trim();
        var baseName = baseProvider.DisplayName ?? baseProvider.Id;
        var displayNameOverride = !string.Equals(trimmedName, baseName, StringComparison.Ordinal) ? trimmedName : null;

        var baseEnabled = baseProvider.Enabled != false;
        bool? enabledOverride = provider.Enabled != baseEnabled ? provider.Enabled : null;

        var baseHide = baseProvider.HideWhenUnavailable ?? false;
        bool? hideOverride = provider.HideWhenUnavailable != baseHide ? provider.HideWhenUnavailable : null;

        var editedProviderEnv = ToEnvDict(provider.Environment);
        Dictionary<string, string>? providerEnvOverride = null;

        var surfaceOverrides = new List<AgentSurfaceConfig>();
        foreach (var surface in provider.Surfaces)
        {
            if (!surface.IsBaseline)
            {
                if (surface.Surface == AgentSurface.Api)
                {
                    var apiConfig = BuildApiConfig(surface.Api, surface.ExistingOverlay?.Launch?.Api);
                    var apiLaunch = (surface.ExistingOverlay?.Launch ?? new AgentLaunchConfig()) with
                    {
                        Api = apiConfig,
                        Environment = ToEnvDict(surface.Environment)
                    };
                    surfaceOverrides.Add(new AgentSurfaceConfig(
                        Id: surface.Id,
                        Surface: AgentSurface.Api,
                        DisplayName: string.IsNullOrWhiteSpace(surface.DisplayName) ? "API" : surface.DisplayName.Trim(),
                        LaunchModes: [AgentLaunchMode.Api],
                        Probe: null,
                        Launch: apiLaunch,
                        Install: null,
                        Enabled: surface.Enabled ? null : false,
                        SupportsWorkspace: true,
                        SupportsInitialPrompt: true,
                        SupportsNewConversation: true));
                    continue;
                }

                var command = surface.Command.Trim();
                var args = CleanArgs(surface.Arguments);
                var surfaceEnv = ToEnvDict(surface.Environment);
                var probe = BuildCustomProbe(command, args, surface.ExistingOverlay?.Probe);
                var launch = (surface.ExistingOverlay?.Launch ?? new AgentLaunchConfig()) with
                {
                    Arguments = args.Length > 0 ? args : null,
                    Environment = surfaceEnv
                };
                surfaceOverrides.Add(new AgentSurfaceConfig(
                    Id: surface.Id,
                    Surface: surface.Surface,
                    DisplayName: string.IsNullOrWhiteSpace(surface.DisplayName) ? DefaultSurfaceDisplayName(surface.Surface) : surface.DisplayName.Trim(),
                    LaunchModes: DefaultLaunchModes(surface.Surface),
                    Probe: probe,
                    Launch: HasLaunchContent(launch) ? launch : null,
                    Install: surface.ExistingOverlay?.Install,
                    Enabled: surface.Enabled ? null : false,
                    SupportsWorkspace: true,
                    SupportsInitialPrompt: surface.Surface == AgentSurface.Acp ? true : null,
                    SupportsNewConversation: surface.Surface == AgentSurface.Acp ? true : null));
                continue;
            }

            var baseSurface = surface.BaselineSurface!;
            var existingSurface = surface.ExistingOverlay;

            var baseSurfEnabled = baseSurface.Enabled != false;
            bool? surfEnabledOverride = surface.Enabled != baseSurfEnabled ? surface.Enabled : null;

            var baseCommand = ExtractCommandFromConfig(baseSurface, provider.Source);
            var editedCommand = surface.Command.Trim();
            string? commandOverride = !string.Equals(editedCommand, baseCommand, StringComparison.Ordinal)
                ? (editedCommand.Length > 0 ? editedCommand : null)
                : null;

            // Preserve any non-Command probe overrides that were hand-edited in the overlay.
            AgentProbeConfig? probeOverride = existingSurface?.Probe is { } ep
                ? ep with { Command = commandOverride }
                : (commandOverride != null ? new AgentProbeConfig(Command: commandOverride) : null);
            if (probeOverride != null && !HasProbeContent(probeOverride))
                probeOverride = null;

            string[]? argsOverride = null;
            string[]? extraArgsOverride = null;
            if (surface.EditsFullArguments)
            {
                var editedArgs = CleanArgs(surface.Arguments);
                var baseArgs = baseSurface.Launch?.Arguments ?? [];
                if (!editedArgs.SequenceEqual(baseArgs, StringComparer.Ordinal))
                    argsOverride = editedArgs;
            }
            else
            {
                var editedExtra = CleanArgs(surface.ExtraArguments);
                var baseExtra = baseSurface.Launch?.ExtraArguments ?? [];
                if (!editedExtra.SequenceEqual(baseExtra, StringComparer.Ordinal))
                    extraArgsOverride = editedExtra.Length > 0 ? editedExtra : null;
            }

            Dictionary<string, string>? surfaceEnvOverride;
            if (provider.IsPureAcp)
            {
                var baseEnv = MergeEnv(baseProvider.Environment, baseSurface.Launch?.Environment);
                surfaceEnvOverride = DiffEnv(baseEnv, editedProviderEnv);
            }
            else
            {
                var editedSurfEnv = ToEnvDict(surface.Environment);
                surfaceEnvOverride = DiffEnv(baseSurface.Launch?.Environment, editedSurfEnv);
            }

            var launchOverride = existingSurface?.Launch is { } el
                ? el with
                {
                    Arguments = argsOverride,
                    ExtraArguments = extraArgsOverride,
                    Environment = surfaceEnvOverride
                }
                : new AgentLaunchConfig(
                    Arguments: argsOverride,
                    ExtraArguments: extraArgsOverride,
                    Environment: surfaceEnvOverride);
            if (!HasLaunchContent(launchOverride))
                launchOverride = null;

            var hasPreservedSurfaceFields = existingSurface?.Install != null
                || existingSurface?.LaunchModes != null
                || existingSurface?.SupportsWorkspace != null
                || existingSurface?.SupportsInitialPrompt != null
                || existingSurface?.SupportsNewConversation != null
                || existingSurface?.SupportsResume != null
                || existingSurface?.DisplayName != null;

            if (surfEnabledOverride != null || probeOverride != null || launchOverride != null || hasPreservedSurfaceFields)
            {
                surfaceOverrides.Add(new AgentSurfaceConfig(
                    Id: surface.Id,
                    Surface: existingSurface?.Surface,
                    DisplayName: existingSurface?.DisplayName,
                    LaunchModes: existingSurface?.LaunchModes,
                    Probe: probeOverride,
                    Launch: launchOverride,
                    Install: existingSurface?.Install,
                    Enabled: surfEnabledOverride,
                    SupportsWorkspace: existingSurface?.SupportsWorkspace,
                    SupportsInitialPrompt: existingSurface?.SupportsInitialPrompt,
                    SupportsNewConversation: existingSurface?.SupportsNewConversation,
                    SupportsResume: existingSurface?.SupportsResume));
            }
        }

        if (!provider.IsPureAcp)
            providerEnvOverride = DiffEnv(baseProvider.Environment, editedProviderEnv);

        if (displayNameOverride == null
            && enabledOverride == null
            && hideOverride == null
            && providerEnvOverride == null
            && surfaceOverrides.Count == 0)
        {
            return null;
        }

        return new AgentProviderConfig(
            Id: provider.Id,
            DisplayName: displayNameOverride,
            Surfaces: surfaceOverrides.Count > 0 ? [.. surfaceOverrides] : null,
            Enabled: enabledOverride,
            HideWhenUnavailable: hideOverride,
            Environment: providerEnvOverride);
    }

    public static IReadOnlyList<WellKnownEnvVar> WellKnownEnvironmentVariables(string providerId) =>
        providerId.ToLowerInvariant() switch
        {
            "codex" => [new("CODEX_HOME", true), new("OPENAI_API_KEY"), new("OPENAI_BASE_URL")],
            "claude" => [new("CLAUDE_CONFIG_DIR", true), new("ANTHROPIC_BASE_URL"), new("ANTHROPIC_API_KEY")],
            "antigravity" => [new("GEMINI_HOME", true), new("HTTPS_PROXY"), new("HTTP_PROXY")],
            "copilot" => [new("COPILOT_HOME", true), new("GITHUB_TOKEN")],
            "deepseek-harness" => [new("DSH_HOME", true), new("DEEPSEEK_API_KEY")],
            "grok" => [new("GROK_HOME", true), new("XAI_API_KEY")],
            "opencode" => [new("OPENCODE_CONFIG_DIR", true), new("HTTPS_PROXY")],
            "pi" => [new("PI_CODING_AGENT_DIR", true)],
            "t3-code" => [new("T3CODE_HOME", true)],
            _ => [new("HTTPS_PROXY"), new("HTTP_PROXY"), new("NO_PROXY")]
        };

    public static bool IsDirectoryEnvVar(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return false;
        var upper = key.Trim().ToUpperInvariant();
        return upper.EndsWith("_HOME", StringComparison.Ordinal)
            || upper.EndsWith("_DIR", StringComparison.Ordinal)
            || upper.EndsWith("_DIRECTORY", StringComparison.Ordinal);
    }

    private string GenerateUniqueId(string prefix)
    {
        var existing = Providers.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!existing.Contains(prefix))
            return prefix;
        for (var i = 2; ; i++)
        {
            var candidate = $"{prefix}-{i}";
            if (!existing.Contains(candidate))
                return candidate;
        }
    }

    private static AgentSurface ResolveSurfaceKind(AgentSurfaceConfig config) =>
        config.Surface ?? (config.Id.Equals("cli", StringComparison.OrdinalIgnoreCase)
            ? AgentSurface.Terminal
            : Enum.TryParse<AgentSurface>(config.Id, true, out var parsed) ? parsed : AgentSurface.Terminal);

    private static string DefaultSurfaceDisplayName(AgentSurface surface) => surface switch
    {
        AgentSurface.Acp => "ACP",
        AgentSurface.Api => "API",
        AgentSurface.Terminal => "CLI",
        AgentSurface.Desktop => "Desktop",
        AgentSurface.Ide => "IDE",
        _ => surface.ToString()
    };

    private static AgentLaunchMode[] DefaultLaunchModes(AgentSurface surface) => surface switch
    {
        AgentSurface.Acp => [AgentLaunchMode.Acp],
        AgentSurface.Api => [AgentLaunchMode.Api],
        AgentSurface.Terminal => [AgentLaunchMode.EmbeddedTerminal, AgentLaunchMode.ExternalTerminal],
        AgentSurface.Desktop => [AgentLaunchMode.Desktop],
        AgentSurface.Ide => [AgentLaunchMode.Ide],
        _ => [AgentLaunchMode.EmbeddedTerminal]
    };

    private static EditableApiModel ToEditableApi(AgentApiConfig? config) => new()
    {
        Protocol = config?.Protocol ?? AgentApiProtocol.OpenAiCompatible,
        BaseUrl = config?.BaseUrl ?? "",
        ApiKey = config?.ApiKey ?? "",
        ApiKeyEnv = config?.ApiKeyEnv ?? "",
        Model = config?.Model ?? "",
        Models = [.. config?.Models ?? []],
        SystemPrompt = config?.SystemPrompt ?? "",
        MaxTokens = config?.MaxTokens is > 0 ? config.MaxTokens.Value.ToString() : ""
    };

    private static AgentApiConfig BuildApiConfig(EditableApiModel? api, AgentApiConfig? existing)
    {
        api ??= new EditableApiModel();
        var models = CleanArgs(api.Models);
        int? maxTokens = int.TryParse(api.MaxTokens.Trim(), out var parsed) && parsed > 0 ? parsed : null;
        return new AgentApiConfig(
            Protocol: api.Protocol,
            BaseUrl: NullIfBlank(api.BaseUrl),
            ApiKey: NullIfBlank(api.ApiKey),
            ApiKeyEnv: NullIfBlank(api.ApiKeyEnv),
            Model: NullIfBlank(api.Model),
            Models: models.Length > 0 ? models : null,
            SystemPrompt: NullIfBlank(api.SystemPrompt),
            MaxTokens: maxTokens,
            Headers: existing?.Headers);
    }

    private static void ValidateApiSurface(string providerId, EditableSurfaceModel surface, List<AgentConfigValidationError> errors)
    {
        var api = surface.Api ?? new EditableApiModel();
        var hasModel = !string.IsNullOrWhiteSpace(api.Model) || api.Models.Any(m => !string.IsNullOrWhiteSpace(m));
        if (!hasModel)
            errors.Add(new(AgentConfigValidationErrorKind.MissingApiModel, providerId, surface.DisplayName));

        var baseUrl = api.BaseUrl.Trim();
        var isLoopback = false;
        if (baseUrl.Length > 0)
        {
            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                errors.Add(new(AgentConfigValidationErrorKind.InvalidApiBaseUrl, providerId, baseUrl));
            }
            else
            {
                isLoopback = uri.IsLoopback;
            }
        }

        if (string.IsNullOrWhiteSpace(api.ApiKey) && string.IsNullOrWhiteSpace(api.ApiKeyEnv) && !isLoopback)
            errors.Add(new(AgentConfigValidationErrorKind.MissingApiCredentials, providerId, surface.DisplayName));

        var maxTokensText = api.MaxTokens.Trim();
        if (maxTokensText.Length > 0 && (!int.TryParse(maxTokensText, out var n) || n <= 0))
            errors.Add(new(AgentConfigValidationErrorKind.InvalidApiMaxTokens, providerId, maxTokensText));
    }

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string ExtractCommandForEditor(
        AgentSurfaceConfig effective,
        AgentSurfaceConfig? baseline,
        AgentProviderSource source)
    {
        if (!string.IsNullOrWhiteSpace(effective.Probe?.Command))
            return effective.Probe.Command.Trim();
        if (source == AgentProviderSource.BuiltIn && baseline != null)
            return "";
        return ExtractCommandFromConfig(effective, source);
    }

    private static string ExtractCommandFromConfig(AgentSurfaceConfig config, AgentProviderSource source)
    {
        if (!string.IsNullOrWhiteSpace(config.Probe?.Command))
            return config.Probe.Command.Trim();
        if (source == AgentProviderSource.BuiltIn)
            return "";
        if (config.Probe?.Paths is { Length: > 0 } paths && !string.IsNullOrWhiteSpace(paths[0]))
            return paths[0].Trim();
        if (config.Probe?.Executables is { Length: > 0 } exes && !string.IsNullOrWhiteSpace(exes[0]))
            return exes[0].Trim();
        return "";
    }

    private static AgentProbeConfig BuildCustomProbe(string command, string[] args, AgentProbeConfig? existing)
    {
        var required = args
            .Where(a => !string.IsNullOrWhiteSpace(a) && (Path.IsPathRooted(a) || a.StartsWith('%')))
            .ToArray();

        return new AgentProbeConfig(
            Executables: null,
            Paths: null,
            EnvironmentVariables: existing?.EnvironmentVariables,
            Schemes: existing?.Schemes,
            Strategy: existing?.Strategy,
            ResolveLinks: existing?.ResolveLinks,
            PreserveShims: existing?.PreserveShims,
            RequiredFiles: required.Length > 0 ? required : null,
            Command: string.IsNullOrWhiteSpace(command) ? null : command);
    }

    private static string[] CleanArgs(IEnumerable<string> args) =>
        args.Select(a => a.Trim()).Where(a => a.Length > 0).ToArray();

    private static List<EditableEnvironmentEntry> ToEnvList(IReadOnlyDictionary<string, string>? dict) =>
        dict == null
            ? []
            : dict.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => new EditableEnvironmentEntry { Key = kv.Key, Value = kv.Value })
                .ToList();

    private static Dictionary<string, string>? ToEnvDict(IEnumerable<EditableEnvironmentEntry> entries)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var key = entry.Key.Trim();
            if (key.Length == 0)
                continue;
            dict[key] = entry.Value;
        }
        return dict.Count > 0 ? dict : null;
    }

    private static Dictionary<string, string>? MergeEnv(
        IReadOnlyDictionary<string, string>? first,
        IReadOnlyDictionary<string, string>? second)
    {
        if ((first == null || first.Count == 0) && (second == null || second.Count == 0))
            return null;
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (first != null)
            foreach (var (k, v) in first)
                result[k] = v;
        if (second != null)
            foreach (var (k, v) in second)
                result[k] = v;
        return result;
    }

    private static Dictionary<string, string>? DiffEnv(
        IReadOnlyDictionary<string, string>? baseline,
        IReadOnlyDictionary<string, string>? edited)
    {
        if (edited == null || edited.Count == 0)
            return null;

        var diff = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in edited)
        {
            if (baseline == null || !baseline.TryGetValue(key, out var baseVal) || !string.Equals(baseVal, value, StringComparison.Ordinal))
                diff[key] = value;
        }
        return diff.Count > 0 ? diff : null;
    }

    private static bool HasProbeContent(AgentProbeConfig probe) =>
        probe.Executables != null
        || probe.Paths != null
        || probe.EnvironmentVariables != null
        || probe.Schemes != null
        || probe.Strategy != null
        || probe.ResolveLinks != null
        || probe.PreserveShims != null
        || probe.RequiredFiles != null
        || !string.IsNullOrWhiteSpace(probe.Command);

    private static bool HasLaunchContent(AgentLaunchConfig launch) =>
        launch.Arguments != null
        || launch.ExtraArguments != null
        || launch.DeepLink != null
        || launch.WebUrl != null
        || launch.Strategy != null
        || launch.InstallerFallback != null
        || launch.AllowServer != null
        || launch.AllowSelectedTools != null
        || launch.Ask != null
        || launch.ClientDefault != null
        || launch.ToolTemplate != null
        || launch.CordisPatchTarget != null
        || (launch.Environment != null && launch.Environment.Count > 0)
        || launch.Api != null;

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]*$")]
    private static partial Regex ValidIdRegex();
}
