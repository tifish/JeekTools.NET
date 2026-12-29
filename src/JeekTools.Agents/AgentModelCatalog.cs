using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using JeekTools.Agents.Acp;

namespace JeekTools.Agents;

/// <summary>Model metadata and supported reasoning/thinking levels exposed by a provider.</summary>
public sealed record AgentModelInfo(string Id, IReadOnlyList<string> Efforts, string? DisplayName = null);

/// <summary>
/// Cross-application model and reasoning-effort discovery for CLI, API, and ACP agent providers,
/// plus CLI argument translation and ACP/API session option application.
/// </summary>
public static partial class AgentModelCatalog
{
    private static readonly string[] EffortOrder = ["minimal", "low", "medium", "high", "xhigh", "max", "ultra"];

    public static IReadOnlyList<string> FallbackEfforts(string? cliFamily) => cliFamily?.ToLowerInvariant() switch
    {
        "claude" => ["low", "medium", "high", "xhigh", "max"],
        "codex" or "grok" => ["low", "medium", "high", "xhigh"],
        _ => [],
    };

    public static AgentSurface ResolveSurfaceKind(AgentSurfaceConfig config) =>
        config.Surface ?? (config.Id.Equals("cli", StringComparison.OrdinalIgnoreCase)
            ? AgentSurface.Terminal
            : Enum.TryParse<AgentSurface>(config.Id, ignoreCase: true, out var parsed)
                ? parsed
                : AgentSurface.Terminal);

    public static AgentSurfaceConfig? FindEnabledSurface(AgentProviderConfig? provider, AgentSurface kind) =>
        provider?.Surfaces?.FirstOrDefault(s => s.Enabled != false && ResolveSurfaceKind(s) == kind);

    /// <summary>
    /// Infers a well-known CLI family (<c>claude</c>, <c>codex</c>, <c>grok</c>) for built-in providers
    /// and custom/T3 Code CLI instances (such as <c>codex_gamebuddy</c>).
    /// </summary>
    public static string? InferCliFamily(
        AgentProviderConfig? provider,
        AgentSurfaceConfig? terminalSurface = null,
        string? probedExecutablePath = null)
    {
        if (provider is null)
            return null;

        var id = provider.Id.Trim().ToLowerInvariant();
        if (id is "claude" or "codex" or "grok")
            return id;

        var terminal = terminalSurface ?? FindEnabledSurface(provider, AgentSurface.Terminal);
        if (terminal is null)
            return null;

        static string? FromExecutable(string? pathOrName)
        {
            if (string.IsNullOrWhiteSpace(pathOrName))
                return null;
            var stem = Path.GetFileNameWithoutExtension(pathOrName.Trim().TrimEnd('/', '\\'));
            return stem.ToLowerInvariant() switch
            {
                "claude" => "claude",
                "codex" => "codex",
                "grok" => "grok",
                _ => null,
            };
        }

        if (FromExecutable(probedExecutablePath) is { } fromProbed)
            return fromProbed;
        if (FromExecutable(terminal.Probe?.Command) is { } fromCmd)
            return fromCmd;
        foreach (var path in terminal.Probe?.Paths ?? [])
        {
            if (FromExecutable(path) is { } fromPath)
                return fromPath;
        }
        foreach (var exe in terminal.Probe?.Executables ?? [])
        {
            if (FromExecutable(exe) is { } fromExe)
                return fromExe;
        }

        if (provider.Environment is { Count: > 0 } env)
        {
            if (env.Keys.Any(k => k.Equals("CODEX_HOME", StringComparison.OrdinalIgnoreCase)))
                return "codex";
            if (env.Keys.Any(k => k.Equals("CLAUDE_CONFIG_DIR", StringComparison.OrdinalIgnoreCase)))
                return "claude";
            if (env.Keys.Any(k => k.Equals("GROK_HOME", StringComparison.OrdinalIgnoreCase)))
                return "grok";
        }

        return null;
    }

    public static string ExpandEnvironmentValue(string value, Func<string, string?>? resolveVariable = null)
    {
        if (string.IsNullOrEmpty(value))
            return value;

        var resolve = resolveVariable ?? DefaultResolveVariable;
        var expanded = AgentPaths.Expand(value, resolve);
        if (expanded is not null)
            return expanded;

        if (value == "~" || value.StartsWith("~/", StringComparison.Ordinal) || value.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = resolve("USERPROFILE") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            value = value.Length == 1 ? home : home.TrimEnd('/', '\\') + value[1..];
        }
        return value.Contains('%') ? Environment.ExpandEnvironmentVariables(value) : value;
    }

    public static IReadOnlyDictionary<string, string> GetMergedEnvironment(
        AgentProviderConfig? provider,
        AgentSurface? surface = null,
        Func<string, string?>? resolveVariable = null)
    {
        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (provider is null)
            return merged;

        if (provider.Environment is not null)
        {
            foreach (var (key, value) in provider.Environment)
            {
                if (!string.IsNullOrWhiteSpace(key))
                    merged[key] = ExpandEnvironmentValue(value, resolveVariable);
            }
        }

        var surfaceConfig = surface is { } target ? FindEnabledSurface(provider, target) : null;
        if (surfaceConfig?.Launch?.Environment is not null)
        {
            foreach (var (key, value) in surfaceConfig.Launch.Environment)
            {
                if (!string.IsNullOrWhiteSpace(key))
                    merged[key] = ExpandEnvironmentValue(value, resolveVariable);
            }
        }

        return merged;
    }

    public static IReadOnlyList<string> GetApiModels(AgentProviderConfig? provider)
    {
        var api = FindEnabledSurface(provider, AgentSurface.Api)?.Launch?.Api;
        if (api is null)
            return [];

        var list = new List<string>();
        if (!string.IsNullOrWhiteSpace(api.Model))
            list.Add(api.Model.Trim());
        if (api.Models is not null)
        {
            foreach (var model in api.Models)
            {
                var trimmed = model?.Trim();
                if (!string.IsNullOrWhiteSpace(trimmed) && !list.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                    list.Add(trimmed);
            }
        }
        return list;
    }

    /// <summary>
    /// Lists available models (excluding any "Default" sentinel) for a provider across CLI, API, and cached ACP sources.
    /// </summary>
    public static IReadOnlyList<AgentModelInfo> GetModels(
        AgentProviderConfig? provider,
        string? probedExecutablePath = null,
        AgentAcpModelCache? acpCache = null,
        Func<string, string?>? resolveVariable = null)
    {
        if (provider is null)
            return [];

        var family = InferCliFamily(provider, probedExecutablePath: probedExecutablePath);
        try
        {
            return family switch
            {
                "claude" => ListClaudeModels(),
                "codex" => ListCodexModels(provider, resolveVariable),
                "grok" => ListGrokModels(provider, resolveVariable),
                _ => GetApiModels(provider) is { Count: > 0 } apiModels
                    ? apiModels.Select(id => new AgentModelInfo(id, [])).ToList()
                    : (acpCache ?? AgentAcpModelCache.Shared).Get(provider.Id),
            };
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// Returns supported reasoning/thinking efforts for <paramref name="selectedModel"/>; when null or unknown,
    /// returns the sorted union across <paramref name="models"/> or the CLI family's fallback efforts.
    /// </summary>
    public static IReadOnlyList<string> GetEfforts(
        string? cliFamily,
        IReadOnlyList<AgentModelInfo> models,
        string? selectedModel)
    {
        if (!string.IsNullOrWhiteSpace(selectedModel)
            && models.FirstOrDefault(m => string.Equals(m.Id, selectedModel, StringComparison.Ordinal)) is { } known)
            return known.Efforts;

        var all = models.SelectMany(m => m.Efforts).Distinct(StringComparer.Ordinal).ToList();
        if (all.Count > 0)
            return SortEfforts(all);

        return FallbackEfforts(cliFamily);
    }

    public static IReadOnlyList<string> SortEfforts(IEnumerable<string> efforts) =>
        [.. efforts.OrderBy(e => Array.IndexOf(EffortOrder, e) is var i and >= 0 ? i : EffortOrder.Length)];

    /// <summary>
    /// Translates model and reasoning effort selections into CLI flags for built-in CLI families
    /// (<c>claude</c>, <c>codex</c>, <c>grok</c>).
    /// </summary>
    public static IReadOnlyList<string> BuildCliArguments(string? cliFamily, string? model, string? effort)
    {
        var family = cliFamily?.Trim().ToLowerInvariant();
        if (family is not ("claude" or "codex" or "grok"))
            return [];

        var args = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(model))
        {
            args.Add(family == "claude" ? "--model" : "-m");
            args.Add(model);
        }

        if (!string.IsNullOrWhiteSpace(effort))
        {
            args.Add(family switch { "claude" => "--effort", "codex" => "-c", _ => "--reasoning-effort" });
            args.Add(family == "codex" ? $"model_reasoning_effort={effort}" : effort);
        }

        return args;
    }

    /// <summary>Extracts models and thinking/reasoning effort choices from ACP <c>configOptions</c>.</summary>
    public static IReadOnlyList<AgentModelInfo> ExtractAcpModels(IReadOnlyList<AcpConfigOption> options)
    {
        if (options.Count == 0)
            return [];

        var modelOption = options.FirstOrDefault(o =>
            string.Equals(o.Category, "model", StringComparison.OrdinalIgnoreCase)
            || o.Id.Equals("model", StringComparison.OrdinalIgnoreCase));
        if (modelOption is null || modelOption.Options.Count == 0)
            return [];

        var effortOption = options.FirstOrDefault(o =>
            string.Equals(o.Category, "thought_level", StringComparison.OrdinalIgnoreCase)
            || o.Id.Equals("thought_level", StringComparison.OrdinalIgnoreCase)
            || o.Id.Equals("reasoning_effort", StringComparison.OrdinalIgnoreCase)
            || o.Id.Equals("effort", StringComparison.OrdinalIgnoreCase));
        IReadOnlyList<string> efforts = effortOption is null
            ? []
            : SortEfforts(effortOption.Options
                .Select(o => o.Value)
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Distinct(StringComparer.OrdinalIgnoreCase));

        var list = new List<AgentModelInfo>(modelOption.Options.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var choice in modelOption.Options)
        {
            if (string.IsNullOrWhiteSpace(choice.Value) || !seen.Add(choice.Value))
                continue;
            var label = string.IsNullOrWhiteSpace(choice.Name) ? null : choice.Name;
            list.Add(new AgentModelInfo(choice.Value, efforts, label));
        }
        return list;
    }

    /// <summary>Applies optional model and reasoning/thinking effort selections to an active ACP or API session.</summary>
    public static async Task ApplySessionModelAsync(
        IAgentAcpSession session,
        string? model,
        string? effort,
        CancellationToken cancellationToken = default)
    {
        var options = session.Snapshot.ConfigOptions;
        if (options.Count == 0)
            return;

        if (!string.IsNullOrWhiteSpace(model))
        {
            var modelOption = options.FirstOrDefault(o =>
                o.Id.Equals("model", StringComparison.OrdinalIgnoreCase)
                || string.Equals(o.Category, "model", StringComparison.OrdinalIgnoreCase));
            if (modelOption is not null)
                await session.SetConfigOptionAsync(modelOption.Id, model, cancellationToken).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(effort))
        {
            var effortOption = options.FirstOrDefault(o =>
                o.Id.Equals("thought_level", StringComparison.OrdinalIgnoreCase)
                || o.Id.Equals("reasoning_effort", StringComparison.OrdinalIgnoreCase)
                || o.Id.Equals("effort", StringComparison.OrdinalIgnoreCase)
                || string.Equals(o.Category, "thought_level", StringComparison.OrdinalIgnoreCase));
            if (effortOption is not null)
                await session.SetConfigOptionAsync(effortOption.Id, effort, cancellationToken).ConfigureAwait(false);
        }
    }

    private static List<AgentModelInfo> ListClaudeModels()
    {
        var efforts = FallbackEfforts("claude");
        return
        [
            new("fable", efforts),
            new("opus", efforts),
            new("sonnet", efforts),
            new("haiku", efforts),
        ];
    }

    private static List<AgentModelInfo> ListCodexModels(AgentProviderConfig provider, Func<string, string?>? resolveVariable)
    {
        var resolve = resolveVariable ?? DefaultResolveVariable;
        var providerEnv = GetMergedEnvironment(provider, AgentSurface.Terminal, resolve);
        var userProfile = resolve("USERPROFILE") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var home = providerEnv.TryGetValue("CODEX_HOME", out var configured) && !string.IsNullOrWhiteSpace(configured)
            ? configured
            : resolve("CODEX_HOME") is { Length: > 0 } envHome
                ? envHome
                : Path.Combine(userProfile, ".codex");

        var config = Path.Combine(home, "config.toml");
        var catalog = File.Exists(config) && CatalogRegex().Match(File.ReadAllText(config)) is { Success: true } m
            ? Path.Combine(home, m.Groups[1].Value.Replace("\\\\", "\\"))
            : Path.Combine(home, "models_cache.json");
        if (!File.Exists(catalog))
            return [];

        if (JsonNode.Parse(File.ReadAllText(catalog))?["models"] is not JsonArray models)
            return [];

        var list = new List<AgentModelInfo>();
        foreach (var node in models)
        {
            if (node is not JsonObject obj)
                continue;
            if (string.Equals(obj["visibility"]?.GetValue<string>(), "hide", StringComparison.OrdinalIgnoreCase))
                continue;
            var slug = obj["slug"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(slug))
                continue;

            var efforts = new List<string>();
            if (obj["supported_reasoning_levels"] is JsonArray levels)
            {
                foreach (var level in levels)
                {
                    var eff = (level as JsonObject)?["effort"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(eff))
                        efforts.Add(eff);
                }
            }
            list.Add(new AgentModelInfo(slug, SortEfforts(efforts)));
        }
        return list;
    }

    private static List<AgentModelInfo> ListGrokModels(AgentProviderConfig provider, Func<string, string?>? resolveVariable)
    {
        var resolve = resolveVariable ?? DefaultResolveVariable;
        var providerEnv = GetMergedEnvironment(provider, AgentSurface.Terminal, resolve);
        var userProfile = resolve("USERPROFILE") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var grokHome = providerEnv.TryGetValue("GROK_HOME", out var configured) && !string.IsNullOrWhiteSpace(configured)
            ? configured
            : Path.Combine(userProfile, ".grok");
        var cache = Path.Combine(grokHome, "models_cache.json");
        if (!File.Exists(cache) || JsonNode.Parse(File.ReadAllText(cache))?["models"] is not JsonObject models)
            return [];

        var list = new List<AgentModelInfo>();
        foreach (var (_, entry) in models)
        {
            if ((entry as JsonObject)?["info"] is not JsonObject info)
                continue;
            if (info["hidden"] is JsonValue hv && hv.TryGetValue<bool>(out var hidden) && hidden)
                continue;
            var id = info["id"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(id))
                continue;

            IReadOnlyList<string> efforts = [];
            var supportsEffort = !(info["supports_reasoning_effort"] is JsonValue sv && sv.TryGetValue<bool>(out var s) && !s);
            if (supportsEffort && info["reasoning_efforts"] is JsonArray arr)
            {
                var parsed = new List<string>();
                foreach (var e in arr)
                {
                    var val = (e as JsonObject)?["value"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(val))
                        parsed.Add(val);
                }
                efforts = SortEfforts(parsed);
            }
            list.Add(new AgentModelInfo(id, efforts));
        }
        return list;
    }

    private static string? DefaultResolveVariable(string name) => name.ToUpperInvariant() switch
    {
        "USERPROFILE" => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "LOCALAPPDATA" => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "APPDATA" => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "PROGRAMFILES" => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "PROGRAMFILES(X86)" => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        _ => Environment.GetEnvironmentVariable(name),
    };

    [GeneratedRegex("""^\s*model_catalog_json\s*=\s*["'](.+?)["']""", RegexOptions.Multiline)]
    private static partial Regex CatalogRegex();
}

/// <summary>
/// Shared in-memory and disk-backed cache of models and thinking levels discovered from local ACP providers.
/// Persists to <c>%LOCALAPPDATA%\JeekTools\acp-models-cache.json</c> by default so all JeekTools host apps
/// show ACP provider models immediately without blocking UI startup.
/// </summary>
public sealed class AgentAcpModelCache
{
    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<string, IReadOnlyList<AgentModelInfo>> _models = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _probing = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string?> _cachePathProvider;
    private bool _diskLoaded;
    private DateTimeOffset _lastRefreshAt = DateTimeOffset.MinValue;

    public static AgentAcpModelCache Shared { get; } = new(DefaultCachePath);

    public AgentAcpModelCache(string? cacheFilePath)
        : this(() => cacheFilePath)
    {
    }

    private AgentAcpModelCache(Func<string?> cachePathProvider)
    {
        _cachePathProvider = cachePathProvider;
    }

    /// <summary>Raised when a background probe adds or changes cached models for any ACP provider.</summary>
    public event Action? Updated;

    public IReadOnlyList<AgentModelInfo> Get(string? providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId))
            return [];
        EnsureDiskLoaded();
        return _models.TryGetValue(providerId.Trim(), out var cached) ? cached : [];
    }

    public void InvalidateCooldown()
    {
        lock (_gate)
            _lastRefreshAt = DateTimeOffset.MinValue;
    }

    public Task RefreshAsync(
        AgentRuntime runtime,
        AgentRegistryConfig effectiveConfig,
        IReadOnlyList<AgentProviderInfo> discovered,
        string workspaceDirectory,
        bool force = false,
        TimeSpan? probeTimeout = null,
        CancellationToken cancellationToken = default)
    {
        EnsureDiskLoaded();
        var now = DateTimeOffset.UtcNow;
        lock (_gate)
        {
            if (!force && now - _lastRefreshAt < TimeSpan.FromMinutes(2))
                return Task.CompletedTask;
            _lastRefreshAt = now;
        }

        var acpProviders = effectiveConfig.Providers
            .Where(p => p.Enabled != false)
            .Select(p => (Provider: p, Surface: AgentModelCatalog.FindEnabledSurface(p, AgentSurface.Acp)))
            .Where(x => x.Surface is not null)
            .Where(x => discovered.Any(i =>
                i.Provider.Id.Equals(x.Provider.Id, StringComparison.OrdinalIgnoreCase)
                && i.Surface.Id.Equals(x.Surface!.Id, StringComparison.OrdinalIgnoreCase)
                && i.IsAvailable))
            .Select(x => x.Provider.Id)
            .ToArray();

        if (acpProviders.Length == 0)
            return Task.CompletedTask;

        var timeout = probeTimeout ?? TimeSpan.FromSeconds(12);
        var workspace = !string.IsNullOrWhiteSpace(workspaceDirectory) && Directory.Exists(workspaceDirectory)
            ? workspaceDirectory
            : Environment.CurrentDirectory;

        return Task.WhenAll(acpProviders.Select(id => ProbeProviderAsync(runtime, id, workspace, timeout, cancellationToken)));
    }

    private async Task ProbeProviderAsync(
        AgentRuntime runtime,
        string providerId,
        string workspace,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (!_probing.TryAdd(providerId, 0))
            return;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            var launch = await runtime.OpenAsync(
                new AgentLaunchRequest(providerId, AgentLaunchMode.Acp, workspace),
                timeoutCts.Token).ConfigureAwait(false);
            if (launch.Status != AgentLaunchStatus.AcpCreated || launch.AcpSession is not { } session)
                return;

            await using (session)
            {
                var parsed = AgentModelCatalog.ExtractAcpModels(session.Snapshot.ConfigOptions);
                if (parsed.Count == 0)
                    return;

                var changed = !_models.TryGetValue(providerId, out var prev) || !ModelsEqual(prev, parsed);
                _models[providerId] = parsed;
                if (changed)
                {
                    SaveDisk();
                    Updated?.Invoke();
                }
            }
        }
        catch
        {
            // Probing is best-effort; skip unavailable or timed-out ACP servers.
        }
        finally
        {
            _probing.TryRemove(providerId, out _);
        }
    }

    private static bool ModelsEqual(IReadOnlyList<AgentModelInfo> a, IReadOnlyList<AgentModelInfo> b)
    {
        if (a.Count != b.Count)
            return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i].Id, b[i].Id, StringComparison.Ordinal)
                || !string.Equals(a[i].DisplayName, b[i].DisplayName, StringComparison.Ordinal)
                || !a[i].Efforts.SequenceEqual(b[i].Efforts, StringComparer.Ordinal))
                return false;
        }
        return true;
    }

    private static string? DefaultCachePath()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(SharedAgentConfigStore.DirectoryEnvironmentVariable)))
            return null;
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
            return null;
        return Path.Combine(localAppData, SharedAgentConfigStore.SharedFolderName, "acp-models-cache.json");
    }

    private void EnsureDiskLoaded()
    {
        lock (_gate)
        {
            if (_diskLoaded)
                return;
            _diskLoaded = true;
        }

        var path = _cachePathProvider();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return;

        try
        {
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject root)
                return;
            foreach (var (providerId, node) in root)
            {
                if (node is not JsonArray arr)
                    continue;
                var list = new List<AgentModelInfo>();
                foreach (var item in arr)
                {
                    if (item is not JsonObject obj)
                        continue;
                    var id = obj["id"]?.GetValue<string>();
                    if (string.IsNullOrWhiteSpace(id))
                        continue;
                    var name = obj["name"]?.GetValue<string>();
                    var efforts = obj["efforts"] is JsonArray ea
                        ? ea.Select(e => e?.GetValue<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Cast<string>().ToArray()
                        : [];
                    list.Add(new AgentModelInfo(id, efforts, name));
                }
                if (list.Count > 0)
                    _models[providerId] = list;
            }
        }
        catch
        {
            // Ignore malformed or inaccessible cache files.
        }
    }

    private void SaveDisk()
    {
        var path = _cachePathProvider();
        if (string.IsNullOrWhiteSpace(path))
            return;

        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            var root = new JsonObject();
            foreach (var (providerId, models) in _models)
            {
                var arr = new JsonArray();
                foreach (var m in models)
                {
                    var efforts = new JsonArray();
                    foreach (var e in m.Efforts)
                        efforts.Add((JsonNode?)JsonValue.Create(e));
                    var obj = new JsonObject
                    {
                        ["id"] = m.Id,
                        ["efforts"] = efforts,
                    };
                    if (!string.IsNullOrWhiteSpace(m.DisplayName))
                        obj["name"] = m.DisplayName;
                    arr.Add((JsonNode)obj);
                }
                root[providerId] = arr;
            }

            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            // Cache persistence is best-effort.
        }
    }
}
