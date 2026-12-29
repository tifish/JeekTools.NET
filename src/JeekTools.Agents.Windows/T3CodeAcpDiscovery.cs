using System.Text.Json.Nodes;

namespace JeekTools.Agents.Windows;

/// <summary>
/// Discovers enabled local ACP providers (<c>driver == "acpRegistry"</c>, <c>config.source == "local"</c>)
/// and custom CLI provider instances (e.g. <c>codex_gamebuddy</c>) registered in T3 Code's
/// <c>userdata/settings.json</c> (<c>providerInstances</c>).
/// </summary>
public static class T3CodeAcpDiscovery
{
    private static readonly HashSet<string> BuiltInSingletonIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "antigravity",
        "claude",
        "claudeAgent",
        "codex",
        "copilot",
        "deepseek-harness",
        "gamebuddy",
        "grok",
        "opencode",
        "pi",
        "t3-code",
    };

    public static IReadOnlyList<AgentProviderConfig> DiscoverProviders(AgentCliLocator? locator = null)
    {
        locator ??= AgentCliLocator.Default;
        var providers = new List<AgentProviderConfig>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var settingsPath in FindSettingsPaths(locator))
        {
            try
            {
                var json = File.ReadAllText(settingsPath);
                foreach (var provider in ParseProviders(json))
                {
                    if (seen.Add(provider.Id))
                        providers.Add(provider);
                }
            }
            catch
            {
                // Ignore unreadable T3 Code settings files and continue probing other homes.
            }
        }

        return providers;
    }

    public static (string Path, DateTime ModifiedUtc, long Size) GetSettingsStamp(AgentCliLocator? locator = null)
    {
        locator ??= AgentCliLocator.Default;
        var paths = FindSettingsPaths(locator).ToList();
        if (paths.Count == 0)
            return ("", DateTime.MinValue, -1L);

        var latestUtc = DateTime.MinValue;
        long totalSize = 0;
        var names = new List<string>(paths.Count);
        foreach (var path in paths)
        {
            var file = new FileInfo(path);
            names.Add(file.FullName);
            if (file.Exists)
            {
                if (file.LastWriteTimeUtc > latestUtc)
                    latestUtc = file.LastWriteTimeUtc;
                totalSize += file.Length;
            }
        }

        return (string.Join('|', names), latestUtc, totalSize);
    }

    public static IReadOnlyList<AgentProviderConfig> ParseProviders(string settingsJson)
    {
        if (string.IsNullOrWhiteSpace(settingsJson))
            return [];

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(settingsJson);
        }
        catch
        {
            return [];
        }

        if (root?["providerInstances"] is not JsonObject instances)
            return [];

        var providers = new List<AgentProviderConfig>();
        foreach (var (instanceId, node) in instances)
        {
            if (string.IsNullOrWhiteSpace(instanceId) || node is not JsonObject entry)
                continue;
            if (entry["enabled"] is JsonValue en && en.TryGetValue<bool>(out var enabled) && !enabled)
                continue;
            if (entry["config"] is not JsonObject cfg)
                continue;

            var driver = entry["driver"]?.GetValue<string>()?.Trim() ?? "";
            var displayName = entry["displayName"]?.GetValue<string>()?.Trim();
            if (string.IsNullOrWhiteSpace(displayName))
                displayName = instanceId;

            if (driver.Equals("acpRegistry", StringComparison.OrdinalIgnoreCase))
            {
                if (TryParseAcpProvider(instanceId, displayName, cfg) is { } acpProvider)
                    providers.Add(acpProvider);
                continue;
            }

            if (TryParseCustomCliProvider(instanceId, driver, displayName, cfg) is { } cliProvider)
                providers.Add(cliProvider);
        }

        return providers;
    }

    private static AgentProviderConfig? TryParseAcpProvider(string instanceId, string displayName, JsonObject cfg)
    {
        if (!string.Equals(cfg["source"]?.GetValue<string>(), "local", StringComparison.OrdinalIgnoreCase))
            return null;

        var rawCommandPath = cfg["commandPath"]?.GetValue<string>()?.Trim();
        if (string.IsNullOrWhiteSpace(rawCommandPath))
            return null;

        var commandPath = NormalizeHomeTemplate(rawCommandPath);
        var args = new List<string>();
        if (cfg["commandArgs"] is JsonArray argArray)
        {
            foreach (var a in argArray)
            {
                if (a is JsonValue av && av.TryGetValue<string>(out var s))
                    args.Add(NormalizeHomeTemplate(s));
            }
        }

        var env = ParseEnvironment(cfg["env"] as JsonObject);
        var isPath = IsPathLike(commandPath);
        var requiredFiles = args
            .Where(a => !string.IsNullOrWhiteSpace(a) && (Path.IsPathRooted(a) || a.StartsWith('%')))
            .ToArray();

        var surface = new AgentSurfaceConfig(
            Id: "acp",
            Surface: AgentSurface.Acp,
            DisplayName: "ACP",
            LaunchModes: [AgentLaunchMode.Acp],
            Probe: new AgentProbeConfig(
                Command: isPath ? null : commandPath,
                Executables: isPath ? null : ExpandExecutableCandidates(commandPath),
                Paths: isPath ? [commandPath] : null,
                RequiredFiles: requiredFiles.Length > 0 ? requiredFiles : null),
            Launch: new AgentLaunchConfig(
                Arguments: args.Count > 0 ? [.. args] : null,
                Environment: env),
            SupportsWorkspace: true,
            SupportsInitialPrompt: true,
            SupportsNewConversation: true);

        return new AgentProviderConfig(
            Id: instanceId,
            DisplayName: displayName,
            Surfaces: [surface],
            Enabled: true,
            HideWhenUnavailable: true);
    }

    private static AgentProviderConfig? TryParseCustomCliProvider(
        string instanceId, string driver, string displayName, JsonObject cfg)
    {
        if (BuiltInSingletonIds.Contains(instanceId))
            return null;

        var builtInKind = driver.ToLowerInvariant() switch
        {
            "codex" => (AgentCliKind?)AgentCliKind.Codex,
            "claudeagent" or "claude" => AgentCliKind.Claude,
            "grok" => AgentCliKind.Grok,
            "antigravity" => AgentCliKind.Antigravity,
            "pi" => AgentCliKind.Pi,
            _ => null,
        };
        if (builtInKind is null)
            return null;

        var rawBinary = cfg["binaryPath"]?.GetValue<string>()?.Trim();
        var rawHome = cfg["homePath"]?.GetValue<string>()?.Trim();
        if (string.IsNullOrWhiteSpace(rawBinary) && string.IsNullOrWhiteSpace(rawHome))
            return null;

        var defaultSurface = WindowsAgents.DefaultSurface(builtInKind.Value, AgentSurface.Terminal);
        var env = ParseEnvironment(cfg["env"] as JsonObject);
        if (!string.IsNullOrWhiteSpace(rawHome))
        {
            var homeVar = builtInKind.Value switch
            {
                AgentCliKind.Codex => "CODEX_HOME",
                AgentCliKind.Claude => "CLAUDE_CONFIG_DIR",
                AgentCliKind.Grok => "GROK_HOME",
                AgentCliKind.Pi => "PI_CODING_AGENT_DIR",
                _ => null,
            };
            if (homeVar is not null)
            {
                env ??= new Dictionary<string, string>(StringComparer.Ordinal);
                env.TryAdd(homeVar, NormalizeHomeTemplate(rawHome));
            }
        }

        AgentProbeConfig probe;
        if (!string.IsNullOrWhiteSpace(rawBinary))
        {
            var binaryPath = NormalizeHomeTemplate(rawBinary);
            var isPath = IsPathLike(binaryPath);
            probe = new AgentProbeConfig(
                Command: isPath ? null : binaryPath,
                Executables: isPath ? null : ExpandExecutableCandidates(binaryPath),
                Paths: isPath ? [binaryPath] : null);
        }
        else
        {
            probe = defaultSurface?.Probe ?? new AgentProbeConfig();
        }

        var defaultLaunch = defaultSurface?.Launch;
        var launch = new AgentLaunchConfig(
            AllowServer: defaultLaunch?.AllowServer,
            AllowSelectedTools: defaultLaunch?.AllowSelectedTools,
            Ask: defaultLaunch?.Ask,
            ClientDefault: defaultLaunch?.ClientDefault,
            ToolTemplate: defaultLaunch?.ToolTemplate);

        var surface = new AgentSurfaceConfig(
            Id: "terminal",
            Surface: AgentSurface.Terminal,
            DisplayName: "CLI",
            LaunchModes: [AgentLaunchMode.EmbeddedTerminal, AgentLaunchMode.ExternalTerminal],
            Probe: probe,
            Launch: launch,
            SupportsWorkspace: true);

        return new AgentProviderConfig(
            Id: instanceId,
            DisplayName: displayName,
            Surfaces: [surface],
            Enabled: true,
            HideWhenUnavailable: true,
            Environment: env);
    }

    private static Dictionary<string, string>? ParseEnvironment(JsonObject? envObj)
    {
        if (envObj is null)
            return null;

        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in envObj)
        {
            if (v is JsonValue vv && vv.TryGetValue<string>(out var sv))
                env[k] = NormalizeHomeTemplate(sv);
        }
        return env.Count > 0 ? env : null;
    }

    private static string NormalizeHomeTemplate(string value)
    {
        if (value == "~")
            return "%USERPROFILE%";
        if (value.StartsWith("~/", StringComparison.Ordinal) || value.StartsWith("~\\", StringComparison.Ordinal))
            return "%USERPROFILE%" + value[1..];
        return value;
    }

    private static bool IsPathLike(string value) =>
        Path.IsPathRooted(value)
        || value.Contains('\\')
        || value.Contains('/')
        || value.Contains('%');

    private static IEnumerable<string> FindSettingsPaths(AgentCliLocator locator)
    {
        foreach (var home in locator.EnumerateT3CodeHomes())
        {
            var candidate = Path.Combine(home, "userdata", "settings.json");
            if (locator.FileExists(candidate))
                yield return candidate;
        }
    }

    private static string[] ExpandExecutableCandidates(string command)
    {
        if (Path.HasExtension(command))
            return [command];
        return [$"{command}.exe", $"{command}.cmd", command];
    }
}
