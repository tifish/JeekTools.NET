using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using static JeekTools.Agents.McpConfigCatalog;

namespace JeekTools.Agents;

public sealed record AgentProviderConfig(string Id, string? DisplayName = null,
    AgentSurfaceConfig[]? Surfaces = null, bool? Enabled = null, bool? HideWhenUnavailable = null,
    Dictionary<string, string>? Environment = null);

public sealed record AgentSurfaceConfig(string Id, AgentSurface? Surface = null, string? DisplayName = null,
    AgentLaunchMode[]? LaunchModes = null, AgentProbeConfig? Probe = null, AgentLaunchConfig? Launch = null,
    AgentInstallConfig? Install = null, bool? Enabled = null, bool? SupportsWorkspace = null,
    bool? SupportsInitialPrompt = null, bool? SupportsNewConversation = null, bool? SupportsResume = null);

public sealed record AgentProbeConfig(string[]? Executables = null, string[]? Paths = null,
    string[]? EnvironmentVariables = null, string[]? Schemes = null, string? Strategy = null,
    bool? ResolveLinks = null, bool? PreserveShims = null, string[]? RequiredFiles = null,
    string? Command = null);

public enum AgentApiProtocol
{
    OpenAiCompatible,
    Anthropic
}

public sealed record AgentApiConfig(
    AgentApiProtocol Protocol = AgentApiProtocol.OpenAiCompatible,
    string? BaseUrl = null,
    string? ApiKey = null,
    string? ApiKeyEnv = null,
    string? Model = null,
    string[]? Models = null,
    string? SystemPrompt = null,
    int? MaxTokens = null,
    Dictionary<string, string>? Headers = null);

public sealed record AgentLaunchConfig(string[]? Arguments = null, string? DeepLink = null,
    string? WebUrl = null, string? Strategy = null, bool? InstallerFallback = null,
    string[]? AllowServer = null, string[]? AllowSelectedTools = null, string[]? Ask = null,
    string[]? ClientDefault = null, string? ToolTemplate = null, string? CordisPatchTarget = null,
    Dictionary<string, string>? Environment = null, string[]? ExtraArguments = null,
    AgentApiConfig? Api = null);

public sealed record AgentInstallConfig(AgentInstallKind? Kind = null, string? DisplayText = null,
    string? Command = null, string[]? Arguments = null, string? DownloadUrl = null);

/// <summary>Path is project-relative for project targets and an absolute template for global targets.</summary>
public sealed record McpTargetConfig(string Id, string? Label = null, string? Path = null,
    ConfigFormat? Format = null, string? JsonRootKey = null, JsonEntryStyle? JsonEntryStyle = null,
    bool? SupportsApprovalMode = null, bool? IncludeAllTools = null, string? Strategy = null,
    bool? Enabled = null, string? RequiresProvider = null);

public sealed record AgentRegistryConfig
{
    public bool? DiscoverT3Acp { get; init; }
    // Null and omitted keyed lists both contribute no entries to the merge.
    [AllowNull]
    public AgentProviderConfig[] Providers { get; init => field = value ?? []; } = [];
    [AllowNull]
    public McpTargetConfig[] ProjectTargets { get; init => field = value ?? []; } = [];
    [AllowNull]
    public McpTargetConfig[] GlobalTargets { get; init => field = value ?? []; } = [];

    private static readonly Lazy<string> Template = new(() =>
    {
        using var reader = new StreamReader(typeof(AgentRegistryConfig).Assembly
            .GetManifestResourceStream("Agents.defaults.json")!);
        return reader.ReadToEnd();
    });

    private static readonly Lazy<AgentRegistryConfig> CachedDefaults = new(() => Parse(Template.Value));

    public static AgentRegistryConfig Defaults => CachedDefaults.Value;
    public string ToJson() => JsonSerializer.Serialize(this, AgentJsonContext.Default.AgentRegistryConfig);
    public static AgentRegistryConfig Parse(string json) =>
        JsonSerializer.Deserialize(json, AgentJsonContext.Default.AgentRegistryConfig)
        ?? throw new JsonException("Expected an agent configuration object.");

    // Preserve disabled entries as tombstones so applying an effective configuration again is idempotent.
    public static AgentRegistryConfig Merge(AgentRegistryConfig baseline, AgentRegistryConfig overlay)
    {
        var type = AgentJsonContext.Default.AgentRegistryConfig;
        var root = JsonSerializer.SerializeToNode(baseline, type)!.AsObject();
        Apply(root, JsonSerializer.SerializeToNode(overlay, type)!.AsObject());
        return root.Deserialize(type)!;
    }

    private static void Apply(JsonObject target, JsonObject patch)
    {
        foreach (var (key, value) in patch)
        {
            if (key == "Environment" && value is JsonObject envObj)
            {
                var dest = (target[key] ??= new JsonObject()).AsObject();
                foreach (var (envKey, envVal) in envObj)
                {
                    if (envVal is null)
                        dest.Remove(envKey);
                    else
                        dest[envKey] = envVal.DeepClone();
                }
            }
            else if (value is JsonObject obj)
                Apply((target[key] ??= new JsonObject()).AsObject(), obj);
            else if (value is JsonArray items && key is "Providers" or "Surfaces" or "ProjectTargets" or "GlobalTargets")
            {
                var list = (target[key] ??= new JsonArray()).AsArray();
                foreach (var item in items)
                {
                    var id = item?["Id"]?.GetValue<string>();
                    if (string.IsNullOrWhiteSpace(id)) throw new JsonException($"Missing Id in {key}.");
                    var entry = list.FirstOrDefault(x => string.Equals(x?["Id"]?.GetValue<string>(), id,
                        StringComparison.OrdinalIgnoreCase))?.AsObject();
                    if (entry == null)
                    {
                        entry = new JsonObject { ["Id"] = id };
                        list.Add((JsonNode)entry);
                    }
                    Apply(entry, item!.AsObject());
                }
            }
            else if (key != "Id") target[key] = value?.DeepClone();
        }
    }
}

public sealed record AgentSharedSettingsFile(
    bool? DiscoverT3Acp = null,
    McpTargetConfig[]? ProjectTargets = null,
    McpTargetConfig[]? GlobalTargets = null);

[JsonSourceGenerationOptions(WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNameCaseInsensitive = true, UseStringEnumConverter = true, AllowTrailingCommas = true,
    ReadCommentHandling = JsonCommentHandling.Skip, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(AgentRegistryConfig))]
[JsonSerializable(typeof(AgentProviderConfig))]
[JsonSerializable(typeof(AgentSharedSettingsFile))]
internal partial class AgentJsonContext : JsonSerializerContext;

public interface IAgentConfigStore
{
    AgentRegistryConfig Load();
    void Save(AgentRegistryConfig overrides);
}

public static class AgentConfigStoreExtensions
{
    public static AgentRegistryConfig LoadEffective(this IAgentConfigStore store) =>
        AgentRegistryConfig.Merge(AgentRegistryConfig.Defaults, store.Load());
}

public sealed class JsonFileAgentConfigStore(string filePath) : IAgentConfigStore
{
    public string FilePath { get; } = Path.GetFullPath(filePath);

    public (string Path, DateTime ModifiedUtc, long Size) GetFileStamp()
    {
        var file = new FileInfo(FilePath);
        return (file.FullName, file.LastWriteTimeUtc, file.Exists ? file.Length : -1L);
    }

    public AgentRegistryConfig Load()
    {
        using var _ = AcquirePathLock(FilePath);
        try { return AgentRegistryConfig.Parse(File.ReadAllText(FilePath)); }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
    }

    public void Save(AgentRegistryConfig overrides)
    {
        using var _ = AcquirePathLock(FilePath);
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, overrides.ToJson());
            File.Move(temp, FilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }

    internal static IDisposable AcquirePathLock(string path)
    {
        var normalized = Path.GetFullPath(path).ToUpperInvariant();
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..24];
        var mutex = new Mutex(false, $"JeekTools.Agents.Config.{key}");
        var acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(TimeSpan.FromSeconds(15));
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            if (!acquired)
                throw new TimeoutException($"Timed out waiting for agent config lock: {path}");
            return new MutexLease(mutex);
        }
        catch
        {
            if (!acquired)
                mutex.Dispose();
            throw;
        }
    }

    private sealed class MutexLease(Mutex mutex) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { mutex.ReleaseMutex(); }
            catch (ApplicationException) { }
            finally { mutex.Dispose(); }
        }
    }
}

/// <summary>
/// Directory-backed agent config store: one JSON file per agent provider (<c>&lt;id&gt;.json</c>)
/// plus an optional <c>_settings.json</c> for registry-level preferences. Designed for multi-device
/// file sync (e.g. Syncthing): only modified agent files are rewritten so untouched files keep
/// their timestamps and avoid cross-device conflicts.
/// </summary>
public sealed class DirectoryAgentConfigStore(string directoryPath) : IAgentConfigStore
{
    public const string SettingsFileName = "_settings.json";

    public string DirectoryPath { get; } = Path.GetFullPath(directoryPath);

    public string SettingsFilePath => Path.Combine(DirectoryPath, SettingsFileName);

    public static string GetProviderFileName(string providerId)
    {
        var trimmed = (providerId ?? "").Trim();
        if (trimmed.Length == 0)
            throw new ArgumentException("Provider ID cannot be empty.", nameof(providerId));

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(trimmed.Length);
        foreach (var ch in trimmed)
            sb.Append(invalid.Contains(ch) || ch is '/' or '\\' or ':' ? '_' : ch);

        var safe = sb.ToString();
        if (safe.StartsWith('_') || safe.StartsWith('.'))
            safe = "agent-" + safe;
        return safe + ".json";
    }

    public string GetProviderFilePath(string providerId) =>
        Path.Combine(DirectoryPath, GetProviderFileName(providerId));

    public bool HasAnyFiles()
    {
        if (!Directory.Exists(DirectoryPath))
            return false;
        try
        {
            return EnumerateManagedFiles().Any();
        }
        catch
        {
            return false;
        }
    }

    public string GetStamp()
    {
        if (!Directory.Exists(DirectoryPath))
            return DirectoryPath + "|missing";

        try
        {
            var sb = new StringBuilder(DirectoryPath).Append('|');
            foreach (var file in EnumerateManagedFiles().OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
            {
                sb.Append(file.Name)
                  .Append(':')
                  .Append(file.LastWriteTimeUtc.Ticks)
                  .Append(':')
                  .Append(file.Length)
                  .Append(';');
            }
            return sb.ToString();
        }
        catch
        {
            return DirectoryPath + "|error";
        }
    }

    public AgentRegistryConfig Load()
    {
        using var _ = JsonFileAgentConfigStore.AcquirePathLock(DirectoryPath);
        if (!Directory.Exists(DirectoryPath))
            return new();

        bool? discoverT3Acp = null;
        McpTargetConfig[] projectTargets = [];
        McpTargetConfig[] globalTargets = [];

        if (File.Exists(SettingsFilePath))
        {
            var settings = JsonSerializer.Deserialize(
                File.ReadAllText(SettingsFilePath),
                AgentJsonContext.Default.AgentSharedSettingsFile);
            if (settings != null)
            {
                discoverT3Acp = settings.DiscoverT3Acp;
                projectTargets = settings.ProjectTargets ?? [];
                globalTargets = settings.GlobalTargets ?? [];
            }
        }

        var providers = new List<AgentProviderConfig>();
        foreach (var file in EnumerateManagedFiles().OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (file.Name.Equals(SettingsFileName, StringComparison.OrdinalIgnoreCase)
                || file.Name.StartsWith('_'))
            {
                continue;
            }

            var provider = JsonSerializer.Deserialize(
                File.ReadAllText(file.FullName),
                AgentJsonContext.Default.AgentProviderConfig);
            if (provider == null)
                continue;

            if (string.IsNullOrWhiteSpace(provider.Id))
                provider = provider with { Id = Path.GetFileNameWithoutExtension(file.Name) };

            providers.Add(provider);
        }

        return new AgentRegistryConfig
        {
            DiscoverT3Acp = discoverT3Acp,
            Providers = [.. providers],
            ProjectTargets = projectTargets,
            GlobalTargets = globalTargets
        };
    }

    public void Save(AgentRegistryConfig overrides)
    {
        using var _ = JsonFileAgentConfigStore.AcquirePathLock(DirectoryPath);

        var desired = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var provider in overrides.Providers)
        {
            if (string.IsNullOrWhiteSpace(provider.Id))
                continue;
            var fileName = GetProviderFileName(provider.Id);
            var json = JsonSerializer.Serialize(provider, AgentJsonContext.Default.AgentProviderConfig);
            desired[fileName] = json;
        }

        var hasSettings = overrides.DiscoverT3Acp != null
            || overrides.ProjectTargets.Length > 0
            || overrides.GlobalTargets.Length > 0;
        if (hasSettings)
        {
            var settings = new AgentSharedSettingsFile(
                DiscoverT3Acp: overrides.DiscoverT3Acp,
                ProjectTargets: overrides.ProjectTargets.Length > 0 ? overrides.ProjectTargets : null,
                GlobalTargets: overrides.GlobalTargets.Length > 0 ? overrides.GlobalTargets : null);
            desired[SettingsFileName] = JsonSerializer.Serialize(settings, AgentJsonContext.Default.AgentSharedSettingsFile);
        }

        if (desired.Count == 0 && !Directory.Exists(DirectoryPath))
            return;

        Directory.CreateDirectory(DirectoryPath);

        // Write only new or changed files so untouched per-agent files keep their timestamps for sync.
        foreach (var (fileName, json) in desired)
        {
            var targetPath = Path.Combine(DirectoryPath, fileName);
            if (File.Exists(targetPath))
            {
                try
                {
                    if (string.Equals(File.ReadAllText(targetPath), json, StringComparison.Ordinal))
                        continue;
                }
                catch
                {
                    // Fall through to atomic rewrite.
                }
            }
            WriteAtomic(targetPath, json);
        }

        // Remove stale managed files for providers reset/deleted or emptied _settings.json.
        foreach (var existing in EnumerateManagedFiles())
        {
            if (existing.Name.StartsWith('_') && !existing.Name.Equals(SettingsFileName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!desired.ContainsKey(existing.Name))
                File.Delete(existing.FullName);
        }
    }

    private IEnumerable<FileInfo> EnumerateManagedFiles()
    {
        var dir = new DirectoryInfo(DirectoryPath);
        if (!dir.Exists)
            yield break;

        foreach (var file in dir.EnumerateFiles("*.json", SearchOption.TopDirectoryOnly))
        {
            if (file.Name.StartsWith('.'))
                continue;
            if (file.Name.Contains(".sync-conflict-", StringComparison.OrdinalIgnoreCase))
                continue;
            yield return file;
        }
    }

    private static void WriteAtomic(string filePath, string content)
    {
        var temp = filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, content);
            File.Move(temp, filePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }
}
