using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace JeekTools.Agents;

public static class McpConfigCatalog
{
    public enum ConfigFormat
    {
        /// <summary>JSON object of server name → entry, under <see cref="Target.JsonRootKey"/>.</summary>
        Json,
        /// <summary>TOML <c>[mcp_servers.&lt;name&gt;]</c> table.</summary>
        Toml,
        CordisPatch,
    }

    public enum JsonEntryStyle
    {
        /// <summary><c>{ type: "stdio", command, args }</c>.</summary>
        Stdio,
        /// <summary>OpenCode's <c>{ type: "local", command: [exe, ...args] }</c>.</summary>
        OpenCodeLocal,
    }

    /// <param name="Label">Agent names shown in the generated AGENTS.md table.</param>
    /// <param name="RelativePath">Config path relative to the project/workspace root, forward-slashed.</param>
    /// <param name="JsonRootKey">
    /// Root key holding the server map, for <see cref="ConfigFormat.Json"/> only. Antigravity,
    /// Claude, Copilot CLI and Grok Desktop read <c>mcpServers</c>; OpenCode reads <c>mcp</c>.
    /// </param>
    /// <param name="SupportsApprovalMode">
    /// Codex only: <c>default_tools_approval_mode</c> must live in this file rather than a
    /// <c>codex -c</c> override, because a partial <c>mcp_servers.*</c> patch without
    /// <c>url</c>/<c>command</c> fails to load with "invalid transport".
    /// </param>
    public sealed record Target(
        string Label,
        string RelativePath,
        ConfigFormat Format,
        string? JsonRootKey = null,
        bool SupportsApprovalMode = false,
        JsonEntryStyle JsonStyle = JsonEntryStyle.Stdio,
        bool IncludeAllTools = false)
    {
        /// <summary>True when the config sits in a dedicated folder we may tidy up when empty.</summary>
        public bool HasOwnFolder => RelativePath.Contains('/');

        /// <summary>Absolute path of this config under <paramref name="root"/>.</summary>
        public string ResolvePath(string root) =>
            Path.Combine(root, RelativePath.Replace('/', Path.DirectorySeparatorChar));
    }

    /// <summary>
    /// Paths and environment variables used to locate user-level global MCP configs.
    /// Tests pass <see cref="Isolated"/> so probes never touch the user's real configs.
    /// </summary>
    public sealed record GlobalConfigEnvironment(
        string UserProfile,
        string AppData,
        string LocalAppData,
        Func<string, string?> GetEnvironmentVariable)
    {
        public static GlobalConfigEnvironment Current { get; } = new(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetEnvironmentVariable);

        /// <summary>Isolated environment rooted under one temporary folder for tests.</summary>
        public static GlobalConfigEnvironment Isolated(
            string rootDirectory,
            IReadOnlyDictionary<string, string?>? environmentVariables = null)
        {
            var full = Path.GetFullPath(rootDirectory);
            return new(
                UserProfile: full,
                AppData: Path.Combine(full, "AppData", "Roaming"),
                LocalAppData: Path.Combine(full, "AppData", "Local"),
                GetEnvironmentVariable: name =>
                    environmentVariables is not null
                    && environmentVariables.TryGetValue(name, out var value)
                        ? value
                        : null);
        }
    }

    /// <summary>
    /// One user-level global MCP config written so an agent can reach a server from any
    /// session without linking individual project folders.
    /// </summary>
    public sealed record GlobalTarget(
        string Id,
        string Label,
        ConfigFormat Format,
        Func<GlobalConfigEnvironment, IReadOnlyList<string>> ResolvePathsFunc,
        string? JsonRootKey = null,
        bool SupportsApprovalMode = false,
        JsonEntryStyle JsonStyle = JsonEntryStyle.Stdio,
        bool IncludeAllTools = false,
        string? RequiresProvider = null)
    {
        public GlobalTarget(
            string id,
            string label,
            ConfigFormat format,
            Func<GlobalConfigEnvironment, string> resolvePathFunc,
            string? jsonRootKey = null,
            bool supportsApprovalMode = false,
            JsonEntryStyle jsonStyle = JsonEntryStyle.Stdio,
            bool includeAllTools = false,
            string? requiresProvider = null)
            : this(
                id,
                label,
                format,
                env => [resolvePathFunc(env)],
                jsonRootKey,
                supportsApprovalMode,
                jsonStyle,
                includeAllTools,
                requiresProvider)
        {
        }

        /// <summary>Primary absolute path of this global config in <paramref name="environment"/>.</summary>
        public string ResolvePath(GlobalConfigEnvironment? environment = null) =>
            ResolvePaths(environment)[0];

        /// <summary>
        /// All absolute config paths for this target in <paramref name="environment"/>. Most
        /// agents use one file; hosts that isolate per-instance homes (such as T3 Code's
        /// Antigravity provider) can resolve multiple config files.
        /// </summary>
        public IReadOnlyList<string> ResolvePaths(GlobalConfigEnvironment? environment = null) =>
            ResolvePathsFunc(environment ?? GlobalConfigEnvironment.Current)
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(Path.GetFullPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

        /// <summary>
        /// Projects this global target onto <see cref="Target"/> so entry builders and
        /// root-setting helpers stay shared with project configs.
        /// </summary>
        internal Target AsTarget() => new(
            Label,
            Id,
            Format,
            JsonRootKey,
            SupportsApprovalMode,
            JsonStyle,
            IncludeAllTools);
    }

    public sealed record Targets(IReadOnlyList<Target> Projects, IReadOnlyList<GlobalTarget> Globals);

    public static Targets BuiltIn { get; } = FromConfig(AgentRegistryConfig.Defaults);
    public static IReadOnlyList<Target> All => BuiltIn.Projects;
    public static IReadOnlyList<GlobalTarget> GlobalAll => BuiltIn.Globals;

    public static Targets FromConfig(AgentRegistryConfig effective)
    {
        static Target Project(McpTargetConfig item)
        {
            var path = item.Path?.Replace('\\', '/');
            if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path)
                || path.Split('/').Any(s => s.Trim() is "" or "." or ".." || s.Contains(':'))
                || path.Equals("AGENTS.md", StringComparison.OrdinalIgnoreCase)
                || path.Equals("CLAUDE.md", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Invalid project target path for {item.Id}.");
            return new(item.Label ?? item.Id, path, item.Format ?? ConfigFormat.Json,
                RootKey(item), item.SupportsApprovalMode ?? false, item.JsonEntryStyle ?? JsonEntryStyle.Stdio,
                item.IncludeAllTools ?? false);
        }

        static string? RootKey(McpTargetConfig item) =>
            item.Format is ConfigFormat.Toml or ConfigFormat.CordisPatch ? null : item.JsonRootKey ?? "mcpServers";

        var configuredEnv = CollectConfiguredEnvironment(effective);

        GlobalTarget Global(McpTargetConfig item)
        {
            Func<GlobalConfigEnvironment, IReadOnlyList<string>> resolve = item switch
            {
                { Path: { Length: > 0 } path } => env => [ExpandGlobalPath(env, path, configuredEnv)],
                { Strategy: "dsh-home" } => env => [ExpandGlobalPath(env, "%DSH_HOME%/cordis.patch.yml", configuredEnv)],
                { Strategy: "claude-desktop-msix" } => env => [ResolveClaudeDesktopConfigPath(env)],
                { Strategy: "t3-code-antigravity" } => ResolveT3AntigravityConfigPaths,
                _ => throw new ArgumentException($"Missing global path or strategy for {item.Id}.")
            };
            return new(item.Id, item.Label ?? item.Id, item.Format ?? ConfigFormat.Json, resolve,
                RootKey(item), item.SupportsApprovalMode ?? false, item.JsonEntryStyle ?? JsonEntryStyle.Stdio,
                item.IncludeAllTools ?? false, item.RequiresProvider);
        }

        var projects = effective.ProjectTargets.Where(t => t.Enabled != false).Select(Project).ToArray();
        if (projects.DistinctBy(t => t.RelativePath, StringComparer.OrdinalIgnoreCase).Count() != projects.Length)
            throw new ArgumentException("Duplicate MCP project path.");
        return new(projects.OrderBy(t => t.Label, StringComparer.OrdinalIgnoreCase).ToArray(),
            effective.GlobalTargets.Where(t => t.Enabled != false).Select(Global)
                .OrderBy(t => t.Label, StringComparer.OrdinalIgnoreCase).ToArray());
    }

    private static Dictionary<string, string> CollectConfiguredEnvironment(AgentRegistryConfig effective)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in effective.Providers)
        {
            if (provider.Enabled == false)
                continue;
            if (provider.Environment != null)
            {
                foreach (var (k, v) in provider.Environment)
                    if (!string.IsNullOrWhiteSpace(k) && !string.IsNullOrWhiteSpace(v))
                        env[k] = v;
            }
            if (provider.Surfaces == null)
                continue;
            foreach (var surface in provider.Surfaces)
            {
                if (surface.Enabled == false || surface.Launch?.Environment == null)
                    continue;
                foreach (var (k, v) in surface.Launch.Environment)
                    if (!string.IsNullOrWhiteSpace(k) && !string.IsNullOrWhiteSpace(v))
                        env[k] = v;
            }
        }
        return env;
    }

    private static string ExpandGlobalPath(
        GlobalConfigEnvironment env,
        string template,
        IReadOnlyDictionary<string, string>? configuredEnv = null)
    {
        var path = AgentPaths.Expand(template, name => name.ToUpperInvariant() switch
        {
            "USERPROFILE" => env.UserProfile,
            "APPDATA" => env.AppData,
            "LOCALAPPDATA" => env.LocalAppData,
            "CODEX_HOME" => ResolveEnvHome(env, "CODEX_HOME", Path.Combine(env.UserProfile, ".codex"), configuredEnv),
            "DSH_HOME" => ResolveEnvHome(env, "DSH_HOME", Path.Combine(env.UserProfile, ".dsh"), configuredEnv),
            "GROK_HOME" => ResolveEnvHome(env, "GROK_HOME", Path.Combine(env.UserProfile, ".grok"), configuredEnv),
            "COPILOT_HOME" => ResolveEnvHome(env, "COPILOT_HOME", Path.Combine(env.UserProfile, ".copilot"), configuredEnv),
            "PI_CODING_AGENT_DIR" => ResolveEnvHome(env, "PI_CODING_AGENT_DIR", Path.Combine(env.UserProfile, ".pi", "agent"), configuredEnv),
            "T3CODE_HOME" => ResolveEnvHome(env, "T3CODE_HOME", Path.Combine(env.UserProfile, ".t3"), configuredEnv),
            _ => ResolveEnvVar(env, name, configuredEnv)
        });
        if (path == null || !Path.IsPathFullyQualified(path))
            throw new ArgumentException($"Cannot resolve absolute global MCP path '{template}'.");
        return path;
    }

    private static string? ResolveEnvVar(
        GlobalConfigEnvironment environment,
        string variableName,
        IReadOnlyDictionary<string, string>? configuredEnv)
    {
        string? configured = null;
        if (configuredEnv != null && configuredEnv.TryGetValue(variableName, out var raw) && !string.IsNullOrWhiteSpace(raw))
            configured = ExpandConfiguredValue(environment, raw.Trim());

        if (ReferenceEquals(environment, GlobalConfigEnvironment.Current) && !string.IsNullOrWhiteSpace(configured))
            return configured;

        var direct = environment.GetEnvironmentVariable(variableName);
        if (!string.IsNullOrWhiteSpace(direct))
            return direct.Trim();

        return configured;
    }

    private static string ExpandConfiguredValue(GlobalConfigEnvironment env, string value)
    {
        if (!value.Contains('%'))
            return value;
        return AgentPaths.Expand(value, name => name.ToUpperInvariant() switch
        {
            "USERPROFILE" => env.UserProfile,
            "APPDATA" => env.AppData,
            "LOCALAPPDATA" => env.LocalAppData,
            _ => env.GetEnvironmentVariable(name)
        }) ?? value;
    }

    private static string ResolveEnvHome(
        GlobalConfigEnvironment environment,
        string variableName,
        string fallback,
        IReadOnlyDictionary<string, string>? configuredEnv = null)
    {
        var configured = ResolveEnvVar(environment, variableName, configuredEnv);
        return string.IsNullOrWhiteSpace(configured) ? fallback : configured.Trim();
    }

    /// <summary>
    /// SHA-256 folder name T3 Code derives for a provider instance ID (default <c>"antigravity"</c>).
    /// </summary>
    public static string ComputeT3ProviderInstanceHash(string instanceId)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(instanceId));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    /// <summary>
    /// Default T3 Code Antigravity provider folder name (<c>sha256("antigravity")</c>).
    /// </summary>
    public static string DefaultT3AntigravityInstanceHash { get; } =
        ComputeT3ProviderInstanceHash("antigravity");

    /// <summary>
    /// T3 Code isolates Antigravity by setting <c>GEMINI_HOME</c> to
    /// <c>%T3CODE_HOME%\userdata\providers\antigravity\&lt;sha256(instanceId)&gt;</c>, so
    /// global MCP entries live under that folder's <c>config\mcp_config.json</c> instead of
    /// <c>~/.gemini/config/mcp_config.json</c>. Discovers every initialized instance directory
    /// and enabled Antigravity entry in <c>userdata\settings.json</c>, falling back to the
    /// default <c>"antigravity"</c> instance path when T3 Code has not created one yet.
    /// </summary>
    private static IReadOnlyList<string> ResolveT3AntigravityConfigPaths(GlobalConfigEnvironment environment)
    {
        var t3Home = ResolveEnvHome(environment, "T3CODE_HOME", Path.Combine(environment.UserProfile, ".t3"));
        var userDataDir = Path.Combine(t3Home, "userdata");
        var antigravityRoot = Path.Combine(userDataDir, "providers", "antigravity");
        var instanceDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            if (Directory.Exists(antigravityRoot))
            {
                foreach (var dir in Directory.EnumerateDirectories(antigravityRoot))
                {
                    var name = Path.GetFileName(dir);
                    if (string.IsNullOrWhiteSpace(name))
                        continue;

                    if (IsSha256Hex(name)
                        || Directory.Exists(Path.Combine(dir, "config"))
                        || Directory.Exists(Path.Combine(dir, "antigravity-acp")))
                    {
                        instanceDirs.Add(name);
                    }
                }
            }
        }
        catch
        {
            // Fall through to settings / default instance path.
        }

        TryCollectEnabledT3AntigravityInstanceHashes(Path.Combine(userDataDir, "settings.json"), instanceDirs);

        if (instanceDirs.Count == 0)
            instanceDirs.Add(DefaultT3AntigravityInstanceHash);

        return instanceDirs
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .Select(name => Path.Combine(antigravityRoot, name, "config", "mcp_config.json"))
            .ToArray();
    }

    private static void TryCollectEnabledT3AntigravityInstanceHashes(
        string settingsPath,
        HashSet<string> instanceDirs)
    {
        if (!File.Exists(settingsPath))
            return;

        try
        {
            var text = File.ReadAllText(settingsPath);
            if (string.IsNullOrWhiteSpace(text.TrimStart('\uFEFF')))
                return;

            var root = JsonNode.Parse(
                text,
                documentOptions: new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true,
                }) as JsonObject;
            if (root?["providerInstances"] is not JsonObject providers)
                return;

            foreach (var (instanceId, node) in providers)
            {
                if (string.IsNullOrWhiteSpace(instanceId) || node is not JsonObject provider)
                    continue;

                var driver = provider["driver"]?.GetValue<string>();
                if (!string.Equals(driver, "antigravity", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (provider["enabled"] is JsonValue enabledValue
                    && enabledValue.TryGetValue<bool>(out var enabled)
                    && !enabled)
                {
                    continue;
                }

                instanceDirs.Add(ComputeT3ProviderInstanceHash(instanceId));
            }
        }
        catch
        {
            // Ignore unreadable or malformed T3 settings.json and rely on discovered folders / default.
        }
    }

    private static bool IsSha256Hex(string value)
    {
        if (value.Length != 64)
            return false;

        foreach (var ch in value)
        {
            if (!Uri.IsHexDigit(ch))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Claude Desktop packaged as MSIX (Microsoft Store) reads from its package LocalCache
    /// rather than <c>%APPDATA%\Claude</c>. Prefer that folder when an installed Claude package
    /// has created it; otherwise use the standard Roaming path.
    /// </summary>
    private static string ResolveClaudeDesktopConfigPath(GlobalConfigEnvironment environment)
    {
        var packagesRoot = Path.Combine(environment.LocalAppData, "Packages");
        try
        {
            if (Directory.Exists(packagesRoot))
            {
                foreach (var packageDir in Directory.EnumerateDirectories(packagesRoot, "Claude_*")
                             .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
                {
                    var roamingClaude = Path.Combine(packageDir, "LocalCache", "Roaming", "Claude");
                    if (Directory.Exists(roamingClaude))
                        return Path.Combine(roamingClaude, "claude_desktop_config.json");
                }
            }
        }
        catch
        {
            // Fall through to the standard Roaming path.
        }

        return Path.Combine(environment.AppData, "Claude", "claude_desktop_config.json");
    }

    /// <summary>
    /// Context files that only redirect an agent to <c>AGENTS.md</c>, so the operating rules for a
    /// workspace are written once. Only Claude needs one — every other agent here reads
    /// <c>AGENTS.md</c> by that name already.
    /// </summary>
    public static IReadOnlyList<string> ContextIncludeFiles { get; } = ["CLAUDE.md"];

    /// <summary>The import line those files hold.</summary>
    public const string ContextIncludeBody = "@AGENTS.md";

    /// <summary>Builds the spelling required by one JSON target from a prepared launch.</summary>
    public static JsonObject BuildJsonEntry(Target target, McpStdioCommand launch)
    {
        if (target.JsonStyle == JsonEntryStyle.Stdio)
        {
            var entry = BuildStdioEntry(launch);
            // Copilot CLI requires a tool filter. Claude accepts the same field, so the shared
            // .mcp.json can explicitly enable this server without widening other configs.
            if (target.IncludeAllTools)
                entry["tools"] = new JsonArray("*");
            return entry;
        }

        var command = new JsonArray((JsonNode)JsonValue.Create(launch.Command)!);
        foreach (var argument in launch.Arguments)
            command.Add((JsonNode)JsonValue.Create(argument)!);
        var local = new JsonObject
        {
            ["type"] = "local",
            ["command"] = command,
            ["enabled"] = true,
        };
        ApplyWorkingDirectory(local, launch);
        ApplyEnvironment(local, launch);
        return local;
    }

    /// <summary>
    /// Adds target-specific root settings without widening approval to the agent's local tools.
    /// OpenCode prefixes MCP tools with the server name, so only that prefix is allowed.
    /// </summary>
    public static void ApplyJsonRootSettings(
        Target target,
        JsonObject root,
        McpServerDefinition server)
    {
        var serverName = server.Name;
        if (target.JsonStyle == JsonEntryStyle.OpenCodeLocal)
        {
            // OpenCode allows `"permission": "allow"` / `"ask"` as a top-level string;
            // only merge per-server keys when `"permission"` is absent or already an object.
            if (root["permission"] is not null and not JsonObject)
                return;
            if (server.Approval.Mode == McpApprovalMode.Ask)
                EnsureObject(root, "permission")[$"{serverName}_*"] = "ask";
            foreach (var rule in server.Approval.Rules($"{serverName}_", $"{serverName}_*"))
                EnsureObject(root, "permission")[rule] = "allow";
        }
    }

    /// <summary>Removes only the root setting written for one server.</summary>
    public static void RemoveJsonRootSettings(
        Target target,
        JsonObject root,
        McpServerDefinition server)
    {
        var serverName = server.Name;
        if (target.JsonStyle == JsonEntryStyle.OpenCodeLocal)
        {
            if (root["permission"] is not JsonObject permission)
                return;
            if (server.Approval.Mode == McpApprovalMode.Ask)
                permission.Remove($"{serverName}_*");
            foreach (var rule in server.Approval.Rules($"{serverName}_", $"{serverName}_*"))
                permission.Remove(rule);
            if (permission.Count == 0 && server.Approval.Mode != McpApprovalMode.ClientDefault)
                root.Remove("permission");
        }
    }

    private static JsonObject EnsureObject(JsonObject parent, string key)
    {
        if (parent[key] is JsonObject existing)
            return existing;

        var created = new JsonObject();
        parent[key] = created;
        return created;
    }

    /// <summary>The same entry as a TOML table body from a prepared launch.</summary>
    public static string BuildTomlEntry(
        Target target,
        McpServerDefinition server)
    {
        var serverName = server.Name;
        var launch = server.Command;
        var sb = new StringBuilder();
        sb.Append("[mcp_servers.").Append(serverName).Append("]\n");
        sb.Append("command = \"").Append(EscapeToml(launch.Command)).Append("\"\n");
        if (launch.HasArguments)
        {
            sb.Append("args = [");
            for (var i = 0; i < launch.Arguments.Count; i++)
            {
                if (i > 0)
                    sb.Append(", ");
                sb.Append('"').Append(EscapeToml(launch.Arguments[i])).Append('"');
            }
            sb.Append("]\n");
        }
        if (launch.WorkingDirectory is { Length: > 0 } cwd)
            sb.Append("cwd = \"").Append(EscapeToml(cwd)).Append("\"\n");
        if (launch.Environment is { Count: > 0 } env)
        {
            sb.Append("env = { ");
            var first = true;
            foreach (var (key, value) in env.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                if (!first) sb.Append(", ");
                first = false;
                sb.Append('"').Append(EscapeToml(key)).Append("\" = \"").Append(EscapeToml(value)).Append('"');
            }
            sb.Append(" }\n");
        }
        if (target.SupportsApprovalMode && server.Approval.Mode is McpApprovalMode.AllowServer or McpApprovalMode.Ask)
        {
            sb.Append("default_tools_approval_mode = \"")
              .Append(server.Approval.Mode == McpApprovalMode.AllowServer ? "approve" : "prompt")
              .Append("\"\n");
        }

        return sb.ToString();
    }

    public static JsonObject BuildStdioEntry(McpStdioCommand launch)
    {
        var entry = new JsonObject
        {
            ["type"] = "stdio",
            ["command"] = launch.Command,
        };
        ApplyArguments(entry, launch);
        ApplyWorkingDirectory(entry, launch);
        ApplyEnvironment(entry, launch);
        return entry;
    }

    private static void ApplyEnvironment(JsonObject entry, McpStdioCommand launch)
    {
        if (launch.Environment is not { Count: > 0 } env)
            return;
        var obj = new JsonObject();
        foreach (var (key, value) in env.OrderBy(p => p.Key, StringComparer.Ordinal))
            obj[key] = value;
        entry["env"] = obj;
    }

    private static void ApplyArguments(JsonObject entry, McpStdioCommand launch)
    {
        if (!launch.HasArguments)
            return;
        var args = new JsonArray();
        foreach (var argument in launch.Arguments)
            args.Add((JsonNode)JsonValue.Create(argument)!);
        entry["args"] = args;
    }

    private static void ApplyWorkingDirectory(JsonObject entry, McpStdioCommand launch)
    {
        if (launch.WorkingDirectory is { Length: > 0 } cwd)
            entry["cwd"] = cwd;
    }

    /// <summary>
    /// Rows of the "which agent reads which file" table in the generated docs. Returned as lines
    /// so each caller keeps its own line endings.
    /// </summary>
    public static IEnumerable<string> DocTableLines(IEnumerable<Target>? targets = null)
    {
        yield return "| Agent | Config file |";
        yield return "|-------|-------------|";
        foreach (var target in targets ?? All)
            yield return $"| {target.Label} | `{target.RelativePath}` |";
    }

    private static string EscapeToml(string value)
    {
        var sb = new System.Text.StringBuilder(value.Length);
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '\\': sb.Append(@"\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\b': sb.Append(@"\b"); break;
                case '\t': sb.Append(@"\t"); break;
                case '\n': sb.Append(@"\n"); break;
                case '\f': sb.Append(@"\f"); break;
                case '\r': sb.Append(@"\r"); break;
                default:
                    if (ch < 0x20 || ch == 0x7f)
                        sb.Append($"\\u{(int)ch:X4}");
                    else
                        sb.Append(ch);
                    break;
            }
        }

        return sb.ToString();
    }
}
