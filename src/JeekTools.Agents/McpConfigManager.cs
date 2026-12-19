using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using static JeekTools.Agents.McpConfigCatalog;

namespace JeekTools.Agents;

public sealed record ProjectLauncher(string FileName, string Content, string Marker);

/// <summary>One host's link format. Use a stable owner and marker across writes and removals.</summary>
public sealed partial class McpConfigManager
{
    public Targets Catalog { get; }
    private readonly string owner;
    private readonly string blockLabel;
    private readonly ProjectLauncher? launcher;
    private readonly Action<string>? validateProject;
    private static readonly UTF8Encoding Utf8 = new(false);

    public McpConfigManager(string owner, ProjectLauncher? launcher = null, Action<string>? validateProject = null,
        Targets? targets = null)
    {
        Catalog = targets ?? BuiltIn;
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        if (owner.Contains('\r') || owner.Contains('\n'))
            throw new ArgumentException("Expected a single line.", nameof(owner));
        if (launcher != null && (string.IsNullOrWhiteSpace(launcher.Marker)
            || !launcher.Content.Contains(launcher.Marker, StringComparison.Ordinal)
            || Path.GetFileName(launcher.FileName) != launcher.FileName
            || launcher.FileName is "" or "." or ".."))
            throw new ArgumentException("Expected a marked launcher with a simple file name.", nameof(launcher));
        this.owner = owner;
        blockLabel = owner + " link";
        this.launcher = launcher;
        this.validateProject = validateProject;
    }

    public string WriteProject(string directory, McpServerDefinition server, string body,
        IReadOnlyCollection<string>? selectedTargetPaths = null, string? marker = null)
    {
        var project = NormalizeDirectory(directory);
        if (!Directory.Exists(project))
            throw new DirectoryNotFoundException(project);
        var selected = ResolveTargets(selectedTargetPaths, Catalog.Projects);
        if (selected.Count == 0)
            return RemoveProject(project, server, marker);
        validateProject?.Invoke(project);
        if (launcher != null)
        {
            var path = Path.Combine(project, launcher.FileName);
            if (File.Exists(path) && !File.ReadAllText(path).Contains(launcher.Marker, StringComparison.Ordinal))
                throw new InvalidOperationException($"Refusing to overwrite existing launcher '{path}'.");
            File.WriteAllText(path, launcher.Content, Utf8);
        }
        var preserve = ProjectPlaceholders(project, selected);
        Apply(project, marker ?? server.Name, server, body, selected, preserve: preserve);
        return project;
    }

    public string RemoveProject(string directory, McpServerDefinition server, string? marker = null)
    {
        var project = NormalizeDirectory(directory);
        if (Directory.Exists(project))
        {
            validateProject?.Invoke(project);
            RemoveBlocks(project, marker ?? server.Name, server);
        }
        return project;
    }

    public static IReadOnlyList<string> ListWrittenTargetPaths(
        string projectDirectory,
        string serverName, IReadOnlyList<Target>? targets = null)
    {
        if (string.IsNullOrWhiteSpace(projectDirectory) || !Directory.Exists(projectDirectory))
            return [];

        var project = NormalizeDirectory(projectDirectory);
        var written = new List<string>();
        foreach (var target in targets ?? All)
        {
            if (ContainsServer(project, target, serverName))
                written.Add(target.RelativePath);
        }

        return written;
    }

    public static IReadOnlyList<string> ListGlobalTargets(string serverName, GlobalConfigEnvironment? environment = null,
        IReadOnlyList<GlobalTarget>? targets = null)
    {
        var env = environment ?? GlobalConfigEnvironment.Current;
        return (targets ?? GlobalAll).Where(t => ContainsGlobalServer(t, env, serverName)).Select(t => t.Id).ToArray();
    }

    public IReadOnlyList<string> WriteGlobal(McpServerDefinition server,
        IReadOnlyCollection<string>? selectedTargetIds = null, GlobalConfigEnvironment? environment = null,
        string? marker = null)
    {
        var env = environment ?? GlobalConfigEnvironment.Current;
        var selected = ResolveGlobalTargets(selectedTargetIds);
        var direct = new McpServerDefinition(server.Name, server.Command with { WorkingDirectory = null }, server.Approval);
        foreach (var target in Catalog.Globals)
        {
            foreach (var path in target.ResolvePaths(env))
                UpdateConfig(path, target.AsTarget(), marker ?? server.Name, direct, selected.Contains(target));
        }
        return selected.Select(t => t.Id).ToArray();
    }

    public void RemoveGlobal(McpServerDefinition server, GlobalConfigEnvironment? environment = null,
        string? marker = null) => WriteGlobal(server, [], environment, marker);

    private IReadOnlyList<GlobalTarget> ResolveGlobalTargets(
        IReadOnlyCollection<string>? selectedTargetIds)
    {
        if (selectedTargetIds is null)
            return Catalog.Globals;

        var selected = new HashSet<string>(selectedTargetIds, StringComparer.OrdinalIgnoreCase);
        return Catalog.Globals
            .Where(target => selected.Contains(target.Id))
            .ToArray();
    }

    private static bool ContainsGlobalServer(
        GlobalTarget target,
        GlobalConfigEnvironment environment,
        string serverName)
    {
        var paths = target.ResolvePaths(environment);
        if (paths.Count == 0)
            return false;

        foreach (var path in paths)
        {
            if (!File.Exists(path))
                return false;

            if (target.Format == ConfigFormat.Json)
            {
                var root = ParseJsonObject(path);
                if (root?[target.JsonRootKey!] is not JsonObject servers || servers[serverName] is null)
                    return false;
            }
            else if (target.Format == ConfigFormat.CordisPatch)
            {
                if (!CordisPatch.HasLink(path, serverName)) return false;
            }
            else if (!ReadTextOrEmpty(path).Contains(
                         $"[mcp_servers.{serverName}]",
                         StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    // Remember only ambiguous placeholders. An existing empty folder, blank config or
    // one-line Claude import is indistinguishable from our output after a restart.
    // Keep names only in the project's managed Markdown, never absolute paths.
    private string PlaceholderPrefix => $"<!-- {blockLabel} preserve: ";

    private HashSet<string> ProjectPlaceholders(string project, IReadOnlyList<Target>? selected = null)
    {
        var agents = Path.Combine(project, "AGENTS.md");
        var text = ReadTextOrEmpty(agents);
        var prefix = PlaceholderPrefix;
        var line = text.Split('\n').FirstOrDefault(l => l.StartsWith(prefix, StringComparison.Ordinal)
            && l.TrimEnd().EndsWith(" -->", StringComparison.Ordinal));
        var keep = new HashSet<string>(StringComparer.Ordinal);
        if (line != null && line.TrimEnd().Length > prefix.Length + 4)
            keep.UnionWith(line.TrimEnd()[prefix.Length..^4].Split('|'));
        if (selected == null)
            return keep;

        if (!text.Contains($"<!-- BEGIN {blockLabel}:", StringComparison.Ordinal))
        {
            if (File.Exists(agents) && string.IsNullOrWhiteSpace(text))
                keep.Add("AGENTS.md");
            var claude = Path.Combine(project, "CLAUDE.md");
            if (File.Exists(claude) && ReadTextOrEmpty(claude).Trim() is "" or ContextIncludeBody)
                keep.Add("CLAUDE.md");
        }
        foreach (var target in selected)
        {
            var path = target.ResolvePath(project);
            if (File.Exists(path) && ReadTextOrEmpty(path).Trim() is "" or "{}")
                keep.Add(target.RelativePath);
            var folder = Path.GetDirectoryName(path)!;
            if (target.HasOwnFolder && Directory.Exists(folder) &&
                (!Directory.EnumerateFileSystemEntries(folder).Any() || keep.Contains(target.RelativePath)))
                keep.Add(Path.GetFileName(folder));
        }
        if (keep.Count > 0)
        {
            var comment = prefix + string.Join('|', keep.Order(StringComparer.Ordinal)) + " -->";
            if (line == null)
                File.WriteAllText(agents, text.Length == 0 ? comment + "\n" : text.TrimEnd('\r', '\n') + "\n\n" + comment + "\n", Utf8);
            else if (line.TrimEnd() != comment)
                File.WriteAllText(agents, text.Replace(line, comment, StringComparison.Ordinal), Utf8);
        }
        return keep;
    }

    private void UpdateConfig(string path, Target target, string marker, McpServerDefinition server,
        bool selected, bool tidyFolder = false, bool preserveFile = false)
    {
        if (target.Format == ConfigFormat.Json)
        {
            if (selected)
                MergeMcpJson(path, target, server, BuildJsonEntry(target, server.Command));
            else if (File.Exists(path))
            {
                RemoveMcpJsonServer(path, target, server, preserveFile);
                if (tidyFolder && !File.Exists(path))
                    TryDeleteEmptyFolder(path);
            }
        }
        else if (target.Format == ConfigFormat.CordisPatch)
        {
            if (!selected && !File.Exists(path)) return;
            CordisPatch.Update(path, server, selected, preserveFile);
            if (!selected && tidyFolder && !File.Exists(path))
                TryDeleteEmptyFolder(path);
        }
        else if (selected)
            UpsertTomlBlock(path, marker, BuildTomlEntry(target, server));
        else
            RemoveTomlBlock(path, marker, tidyFolder, preserveFile);
    }

    private void Apply(string projectDirectory, string marker, McpServerDefinition server, string body,
        IReadOnlyList<Target> selected, bool includeClaude = true, HashSet<string>? preserve = null)
    {
        UpsertMarkdownBlock(Path.Combine(projectDirectory, "AGENTS.md"), marker, body);

        // Agents with their own context file name (Claude) do not read AGENTS.md by
        // themselves. Create the same thin include the workspace uses when the project has none;
        // otherwise only duplicate the block when that file does not already import AGENTS.md.
        foreach (var include in includeClaude ? ContextIncludeFiles : [])
        {
            var path = Path.Combine(projectDirectory, include);
            if (!File.Exists(path))
                File.WriteAllText(path, ContextIncludeBody + "\n", Utf8);
            else if (!ImportsAgentsMd(ReadTextOrEmpty(path)))
                UpsertMarkdownBlock(path, marker, body);
        }

        UpdateProjectTargets(projectDirectory, marker, server, selected, preserve);
    }

    private void UpdateProjectTargets(string projectDirectory, string marker, McpServerDefinition server,
        IReadOnlyList<Target> selected, HashSet<string>? preserve)
    {
        foreach (var target in Catalog.Projects)
        {
            var path = target.ResolvePath(projectDirectory);
            var folder = Path.GetFileName(Path.GetDirectoryName(path)!);
            UpdateConfig(path, target, marker, server, selected.Contains(target),
                target.HasOwnFolder && preserve?.Contains(folder) != true,
                preserve?.Contains(target.RelativePath) == true);
        }
        TryDeleteUnusedProjectLauncher(projectDirectory);
    }

    private void RemoveBlocks(string projectDirectory, string marker, McpServerDefinition server)
    {
        var agentsPath = Path.Combine(projectDirectory, "AGENTS.md");
        var preserve = ProjectPlaceholders(projectDirectory);
        var hadBlock = ReadTextOrEmpty(agentsPath).Contains(MarkdownBegin(marker), StringComparison.Ordinal);
        RemoveMarkdownBlock(agentsPath, marker, preserve.Contains("AGENTS.md"));

        // An include file still holding nothing but the line we created is ours to remove
        // once no host link blocks remain in AGENTS.md.
        var hasRemainingLink = ReadTextOrEmpty(agentsPath)
            .Contains($"<!-- BEGIN {blockLabel}:", StringComparison.Ordinal);
        foreach (var include in ContextIncludeFiles)
        {
            var path = Path.Combine(projectDirectory, include);
            RemoveMarkdownBlock(path, marker, preserve.Contains(include));
            if (hadBlock && !hasRemainingLink && !preserve.Contains(include) && ReadTextOrEmpty(path).Trim() == ContextIncludeBody)
                TryDeleteFile(path);
        }

        UpdateProjectTargets(projectDirectory, marker, server, [], preserve);
        if (hadBlock && !hasRemainingLink && preserve.Count != 0)
        {
            var text = ReadTextOrEmpty(agentsPath);
            var updated = RemoveBlock(text, PlaceholderPrefix, " -->");
            File.WriteAllText(agentsPath, updated, Utf8);
            if (!preserve.Contains("AGENTS.md"))
                DeleteIfEmpty(agentsPath);
        }
    }

    /// <summary>
    /// Drops the portable launcher once no MCP config still points at it. Customized scripts
    /// (missing our marker) are left alone.
    /// </summary>
    private void TryDeleteUnusedProjectLauncher(string projectDirectory)
    {
        if (launcher is null) return;
        var path = Path.Combine(projectDirectory, launcher.FileName);
        if (!File.Exists(path)
            || !ReadTextOrEmpty(path).Contains(launcher.Marker, StringComparison.Ordinal)
            || ProjectReferencesLauncher(projectDirectory))
        {
            return;
        }

        TryDeleteFile(path);
    }

    private bool ProjectReferencesLauncher(string projectDirectory)
    {
        foreach (var target in Catalog.Projects)
        {
            var path = target.ResolvePath(projectDirectory);
            if (File.Exists(path)
                && ReadTextOrEmpty(path).Contains(
                    launcher!.FileName,
                    StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ImportsAgentsMd(string claudeMd) =>
        claudeMd.Contains("@AGENTS.md", StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyList<Target> ResolveTargets(
        IReadOnlyCollection<string>? selectedTargetPaths, IReadOnlyList<Target>? targets = null)
    {
        if (selectedTargetPaths is null)
            return targets ?? All;

        var selected = new HashSet<string>(selectedTargetPaths, StringComparer.OrdinalIgnoreCase);
        return (targets ?? All)
            .Where(target => selected.Contains(target.RelativePath))
            .ToArray();
    }

    private static bool ContainsServer(
        string projectDirectory,
        Target target,
        string serverName)
    {
        var path = target.ResolvePath(projectDirectory);
        if (!File.Exists(path))
            return false;

        if (target.Format == ConfigFormat.Json)
        {
            var root = ParseJsonObject(path);
            return root?[target.JsonRootKey!] is JsonObject servers && servers[serverName] is not null;
        }

        if (target.Format == ConfigFormat.CordisPatch)
            return CordisPatch.HasLink(path, serverName);

        return ReadTextOrEmpty(path).Contains(
            $"[mcp_servers.{serverName}]",
            StringComparison.Ordinal);
    }

    private static void MergeMcpJson(
        string path,
        Target target,
        McpServerDefinition server,
        JsonObject entry)
    {
        var root = ParseJsonObject(path, throwOnMalformed: true) ?? new JsonObject();
        if (root[target.JsonRootKey!] is not JsonObject servers)
        {
            if (root[target.JsonRootKey!] is not null)
                throw new InvalidOperationException($"Existing config '{path}' has a non-object '{target.JsonRootKey}' property.");
            servers = new JsonObject();
            root[target.JsonRootKey!] = servers;
        }

        // A previous whole-server grant would override a narrower tool selection.
        if (target.JsonStyle == JsonEntryStyle.OpenCodeLocal && servers.ContainsKey(server.Name)
            && server.Approval.Mode == McpApprovalMode.AllowSelectedTools
            && root["permission"] is JsonObject permissions
            && permissions[$"{server.Name}_*"] is JsonValue value
            && value.TryGetValue<string>(out var rule) && rule == "allow")
            permissions.Remove($"{server.Name}_*");
        servers[server.Name] = entry;
        ApplyJsonRootSettings(target, root, server);
        WriteJson(path, root);
    }

    private static void RemoveMcpJsonServer(
        string path,
        Target target,
        McpServerDefinition server, bool preserveFile)
    {
        if (ParseJsonObject(path) is not { } root)
            return;
        if (root[target.JsonRootKey!] is not JsonObject servers || !servers.Remove(server.Name))
            return;
        RemoveJsonRootSettings(target, root, server);

        // Nothing but the (now empty) server map left: the file only existed for this link.
        if (servers.Count == 0)
        {
            root.Remove(target.JsonRootKey!);
            if (root.Count == 0 && !preserveFile)
            {
                TryDeleteFile(path);
                return;
            }
        }

        WriteJson(path, root);
    }

    private static JsonObject? ParseJsonObject(string path, bool throwOnMalformed = false)
    {
        if (!File.Exists(path))
            return null;

        try
        {
            var text = File.ReadAllText(path);
            // Treat empty or whitespace-only placeholder files (e.g. an uninitialized
            // ~/.gemini/config/mcp_config.json) as an empty JSON object rather than corrupt JSON.
            if (string.IsNullOrWhiteSpace(text.TrimStart('\uFEFF')))
                return null;

            var node = JsonNode.Parse(
                text,
                documentOptions: new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true,
                });
            if (node is JsonObject obj)
                return obj;
            if (throwOnMalformed)
                throw new InvalidOperationException($"Existing config '{path}' does not contain a JSON object.");
            return null;
        }
        catch (JsonException ex)
        {
            if (throwOnMalformed)
                throw new InvalidOperationException($"Existing config '{path}' is not valid JSON: {ex.Message}", ex);
            return null;
        }
    }

    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };

    private static void WriteAllTextAtomic(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var temp = path + $".{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, content, Utf8);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    private static void WriteJson(string path, JsonObject root) =>
        WriteAllTextAtomic(path, root.ToJsonString(IndentedJsonOptions) + "\n");

    #region Marked blocks

    private string MarkdownBegin(string relative) => $"<!-- BEGIN {blockLabel}: {relative} -->";

    private string MarkdownEnd(string relative) => $"<!-- END {blockLabel}: {relative} -->";

    private string TomlBegin(string relative) => $"# >>> {blockLabel}: {relative} >>>";

    private string TomlEnd(string relative) => $"# <<< {blockLabel}: {relative} <<<";

    private void UpsertMarkdownBlock(string path, string relative, string body)
    {
        var begin = MarkdownBegin(relative);
        var end = MarkdownEnd(relative);
        var existing = ReadTextOrEmpty(path);
        var block = begin + "\n\n" + body.TrimEnd('\r', '\n') + "\n\n" + end + "\n";

        var (start, stop) = FindBlock(existing, begin, end);
        var updated = start >= 0
            ? existing[..start] + block + existing[stop..]
            : existing.Length == 0
                ? block
                : existing.TrimEnd('\r', '\n') + "\n\n" + block;

        WriteAllTextAtomic(path, updated);
    }

    private void RemoveMarkdownBlock(string path, string relative, bool preserveFile)
    {
        if (!File.Exists(path))
            return;

        var existing = ReadTextOrEmpty(path);
        var updated = RemoveBlock(existing, MarkdownBegin(relative), MarkdownEnd(relative));
        if (!ReferenceEquals(updated, existing))
        {
            WriteAllTextAtomic(path, updated);
            if (!preserveFile) DeleteIfEmpty(path);
        }
    }

    /// <summary>
    /// Replaces the block, always re-appending it at the end of the file: a TOML table
    /// header captures every key that follows it, so our table must never sit above
    /// bare keys belonging to the project's own configuration.
    /// </summary>
    private void UpsertTomlBlock(string path, string relative, string body)
    {
        var begin = TomlBegin(relative);
        var end = TomlEnd(relative);
        var existing = RemoveBlock(ReadTextOrEmpty(path), begin, end).TrimEnd('\r', '\n');
        var block = begin + "\n"
                    + $"# Generated by {owner}. Do not edit.\n"
                    + body.TrimEnd('\r', '\n') + "\n"
                    + end + "\n";

        WriteAllTextAtomic(path, existing.Length == 0 ? block : existing + "\n\n" + block);
    }

    private void RemoveTomlBlock(string path, string relative, bool tidyFolder, bool preserveFile)
    {
        if (!File.Exists(path))
            return;

        var existing = ReadTextOrEmpty(path);
        var updated = RemoveBlock(existing, TomlBegin(relative), TomlEnd(relative));
        if (!ReferenceEquals(updated, existing))
        {
            File.WriteAllText(path, updated, Utf8);
            if (!preserveFile) DeleteIfEmpty(path, tidyFolder);
        }
    }

    /// <summary>Start index of the begin marker and the index just past the end marker (-1 when absent).</summary>
    private static (int Start, int Stop) FindBlock(string text, string begin, string end)
    {
        var start = text.IndexOf(begin, StringComparison.Ordinal);
        if (start < 0)
            return (-1, -1);

        var endIndex = text.IndexOf(end, start, StringComparison.Ordinal);
        if (endIndex < 0)
            throw new InvalidOperationException($"Found '{begin}' without matching '{end}'. Refusing to modify the file.");
        var stop = endIndex + end.Length;

        // Swallow the single line break that terminated the block, not following blank lines.
        if (stop < text.Length && text[stop] == '\r')
            stop++;
        if (stop < text.Length && text[stop] == '\n')
            stop++;
        return (start, stop);
    }

    private static string RemoveBlock(string text, string begin, string end)
    {
        var (start, stop) = FindBlock(text, begin, end);
        if (start < 0)
            return text;

        var head = text[..start].TrimEnd('\r', '\n');
        var tail = text[stop..].TrimStart('\r', '\n');
        if (head.Length == 0)
            return tail;
        return tail.Length == 0 ? head + "\n" : head + "\n\n" + tail;
    }

    #endregion

    private static string ReadTextOrEmpty(string path) => File.Exists(path) ? File.ReadAllText(path) : "";

    /// <summary>Drops a file left blank by unlinking, and optionally its now-empty folder.</summary>
    private static void DeleteIfEmpty(string path, bool removeEmptyFolder = false)
    {
        if (!File.Exists(path) || ReadTextOrEmpty(path).Trim().Length != 0)
            return;

        TryDeleteFile(path);
        if (removeEmptyFolder)
            TryDeleteEmptyFolder(path);
    }

    /// <summary>Removes the folder holding <paramref name="path"/> once nothing is left in it.</summary>
    private static void TryDeleteEmptyFolder(string path)
    {
        try
        {
            var folder = Path.GetDirectoryName(path);
            if (folder is not null
                && Directory.Exists(folder)
                && !Directory.EnumerateFileSystemEntries(folder).Any())
            {
                Directory.Delete(folder);
            }
        }
        catch (IOException)
        {
            // Best-effort tidy-up.
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
            // Best-effort tidy-up.
        }
    }

    private static string NormalizeDirectory(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));
}
