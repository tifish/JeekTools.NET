using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using static JeekTools.Agents.McpConfigCatalog;

namespace JeekTools.Agents;

public sealed record AgentProviderConfig(string Id, string? DisplayName = null,
    AgentSurfaceConfig[]? Surfaces = null, bool? Enabled = null, bool? HideWhenUnavailable = null);

public sealed record AgentSurfaceConfig(string Id, AgentSurface? Surface = null, string? DisplayName = null,
    AgentLaunchMode[]? LaunchModes = null, AgentProbeConfig? Probe = null, AgentLaunchConfig? Launch = null,
    AgentInstallConfig? Install = null, bool? Enabled = null, bool? SupportsWorkspace = null,
    bool? SupportsInitialPrompt = null, bool? SupportsNewConversation = null, bool? SupportsResume = null);

public sealed record AgentProbeConfig(string[]? Executables = null, string[]? Paths = null,
    string[]? EnvironmentVariables = null, string[]? Schemes = null, string? Strategy = null,
    bool? ResolveLinks = null, bool? PreserveShims = null);

public sealed record AgentLaunchConfig(string[]? Arguments = null, string? DeepLink = null,
    string? WebUrl = null, string? Strategy = null, bool? InstallerFallback = null,
    string[]? AllowServer = null, string[]? AllowSelectedTools = null, string[]? Ask = null,
    string[]? ClientDefault = null, string? ToolTemplate = null, string? CordisPatchTarget = null);

public sealed record AgentInstallConfig(AgentInstallKind? Kind = null, string? DisplayText = null,
    string? Command = null, string[]? Arguments = null, string? DownloadUrl = null);

/// <summary>Path is project-relative for project targets and an absolute template for global targets.</summary>
public sealed record McpTargetConfig(string Id, string? Label = null, string? Path = null,
    ConfigFormat? Format = null, string? JsonRootKey = null, JsonEntryStyle? JsonEntryStyle = null,
    bool? SupportsApprovalMode = null, bool? IncludeAllTools = null, string? Strategy = null,
    bool? Enabled = null, string? RequiresProvider = null);

public sealed record AgentRegistryConfig
{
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
            if (value is JsonObject obj)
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

[JsonSourceGenerationOptions(WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNameCaseInsensitive = true, UseStringEnumConverter = true, AllowTrailingCommas = true,
    ReadCommentHandling = JsonCommentHandling.Skip, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(AgentRegistryConfig))]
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

    public AgentRegistryConfig Load()
    {
        try { return AgentRegistryConfig.Parse(File.ReadAllText(FilePath)); }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
    }

    public void Save(AgentRegistryConfig overrides)
    {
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
}
