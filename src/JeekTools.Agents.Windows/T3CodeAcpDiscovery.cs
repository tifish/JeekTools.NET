using System.Text.Json.Nodes;

namespace JeekTools.Agents.Windows;

/// <summary>
/// Discovers local stdio ACP providers registered in T3 Code's <c>userdata/settings.json</c>
/// (<c>providerInstances</c> with <c>driver == "acpRegistry"</c> and <c>config.source == "local"</c>).
/// </summary>
public static class T3CodeAcpDiscovery
{
    public static IReadOnlyList<AgentProviderConfig> DiscoverProviders(AgentCliLocator? locator = null)
    {
        locator ??= AgentCliLocator.Default;
        var settingsPath = FindSettingsPath(locator);
        if (settingsPath is null)
            return [];

        try
        {
            var json = File.ReadAllText(settingsPath);
            return ParseProviders(json);
        }
        catch
        {
            return [];
        }
    }

    public static (string Path, DateTime ModifiedUtc, long Size) GetSettingsStamp(AgentCliLocator? locator = null)
    {
        locator ??= AgentCliLocator.Default;
        var path = FindSettingsPath(locator);
        if (path is null)
            return ("", DateTime.MinValue, -1L);

        var file = new FileInfo(path);
        return (file.FullName, file.LastWriteTimeUtc, file.Exists ? file.Length : -1L);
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
            if (!string.Equals(entry["driver"]?.GetValue<string>(), "acpRegistry", StringComparison.OrdinalIgnoreCase))
                continue;
            if (entry["enabled"] is JsonValue en && en.TryGetValue<bool>(out var enabled) && !enabled)
                continue;
            if (entry["config"] is not JsonObject cfg)
                continue;
            if (!string.Equals(cfg["source"]?.GetValue<string>(), "local", StringComparison.OrdinalIgnoreCase))
                continue;

            var commandPath = cfg["commandPath"]?.GetValue<string>()?.Trim();
            if (string.IsNullOrWhiteSpace(commandPath))
                continue;

            var displayName = entry["displayName"]?.GetValue<string>()?.Trim();
            if (string.IsNullOrWhiteSpace(displayName))
                displayName = instanceId;

            var args = new List<string>();
            if (cfg["commandArgs"] is JsonArray argArray)
            {
                foreach (var a in argArray)
                {
                    if (a is JsonValue av && av.TryGetValue<string>(out var s))
                        args.Add(s);
                }
            }

            Dictionary<string, string>? env = null;
            if (cfg["env"] is JsonObject envObj)
            {
                env = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (k, v) in envObj)
                {
                    if (v is JsonValue vv && vv.TryGetValue<string>(out var sv))
                        env[k] = sv;
                }
                if (env.Count == 0)
                    env = null;
            }

            var isPath = Path.IsPathRooted(commandPath)
                || commandPath.Contains('\\')
                || commandPath.Contains('/')
                || commandPath.Contains('%');

            string[]? probePaths = isPath ? [commandPath] : null;
            string[]? probeExecutables = isPath ? null : ExpandExecutableCandidates(commandPath);
            var requiredFiles = args
                .Where(a => !string.IsNullOrWhiteSpace(a) && (Path.IsPathRooted(a) || a.StartsWith('%')))
                .ToArray();

            var surface = new AgentSurfaceConfig(
                Id: "acp",
                Surface: AgentSurface.Acp,
                DisplayName: "ACP",
                LaunchModes: [AgentLaunchMode.Acp],
                Probe: new AgentProbeConfig(
                    Executables: probeExecutables,
                    Paths: probePaths,
                    RequiredFiles: requiredFiles.Length > 0 ? requiredFiles : null),
                Launch: new AgentLaunchConfig(
                    Arguments: args.Count > 0 ? [.. args] : null,
                    Environment: env),
                SupportsWorkspace: true,
                SupportsInitialPrompt: true,
                SupportsNewConversation: true);

            providers.Add(new AgentProviderConfig(
                Id: instanceId,
                DisplayName: displayName,
                Surfaces: [surface],
                Enabled: true,
                HideWhenUnavailable: true));
        }

        return providers;
    }

    private static string? FindSettingsPath(AgentCliLocator locator)
    {
        foreach (var home in locator.EnumerateT3CodeHomes())
        {
            var candidate = Path.Combine(home, "userdata", "settings.json");
            if (locator.FileExists(candidate))
                return candidate;
        }
        return null;
    }

    private static string[] ExpandExecutableCandidates(string command)
    {
        if (Path.HasExtension(command))
            return [command];
        return [$"{command}.exe", $"{command}.cmd", command];
    }
}
