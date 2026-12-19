using System.Text.Json.Nodes;
using static JeekTools.Agents.McpConfigCatalog;

namespace JeekTools.Agents;

public interface IAgentWorkspaceContext
{
    AgentWorkspaceContent GetContent();
}

public sealed record AgentWorkspaceContent(
    string RelativePath, string AgentsMarkdown, McpServerDefinition Server,
    bool IncludeClaude = true, string? MergeMarker = null) : IAgentWorkspaceContext
{
    public AgentWorkspaceContent GetContent() => this;
}

public sealed partial class McpConfigManager
{
    /// <summary>Refresh an application-owned subdirectory. Never pass a user project as its root.</summary>
    public string EnsureWorkspace(string root, IAgentWorkspaceContext context,
        Func<Target, string>? tomlHeader = null, IReadOnlyList<string>? obsoleteFiles = null)
    {
        var content = context.GetContent();
        var key = content.RelativePath.Replace('\\', '/');
        if (Path.IsPathRooted(key) || key.Split('/').Any(segment =>
                segment.Trim() is "" or "." or ".." || segment.Contains(':')))
            throw new ArgumentException("Expected a workspace subdirectory.", nameof(context));
        var directory = Path.GetFullPath(root);
        foreach (var segment in key.Split('/'))
        {
            directory = Path.Combine(directory, segment);
            RejectLink(directory);
        }
        PrepareWorkspace(directory, obsoleteFiles, Catalog.Projects, cleanupObsolete: content.MergeMarker is null);
        if (content.MergeMarker is { } marker)
            Apply(directory, marker, content.Server, content.AgentsMarkdown, Catalog.Projects, content.IncludeClaude);
        else
        {
            File.WriteAllText(Path.Combine(directory, "AGENTS.md"), content.AgentsMarkdown, Utf8);
            var include = Path.Combine(directory, "CLAUDE.md");
            if (content.IncludeClaude)
                File.WriteAllText(include, ContextIncludeBody + "\n", Utf8);
            else if (ReadTextOrEmpty(include).Trim() == ContextIncludeBody)
                TryDeleteFile(include);
            RewriteConfigs(directory, content.Server, tomlHeader, Catalog.Projects);
        }
        WriteApprovals(directory, content.Server, Catalog.Projects);
        return directory;
    }

    /// <summary>Whole-file replacement for generated directories only.</summary>
    public static void WriteGeneratedConfigs(string directory, McpServerDefinition server,
        Func<Target, string>? tomlHeader = null, IReadOnlyList<string>? obsoleteFiles = null,
        IReadOnlyList<Target>? targets = null)
    {
        PrepareWorkspace(directory, obsoleteFiles, targets ?? All);
        RewriteConfigs(directory, server, tomlHeader, targets ?? All);
        WriteApprovals(directory, server, targets ?? All);
    }

    private static void RejectLink(string path)
    {
        if (new FileInfo(path).LinkTarget != null || new DirectoryInfo(path).LinkTarget != null)
            throw new IOException($"Refusing to write through a symbolic link: {path}");
    }

    private static void PrepareWorkspace(string directory, IReadOnlyList<string>? obsoleteFiles, IReadOnlyList<Target> targets, bool cleanupObsolete = true)
    {
        var normalizedRoot = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        RejectLink(normalizedRoot);
        Directory.CreateDirectory(normalizedRoot);
        foreach (var path in targets.Select(t => t.ResolvePath(normalizedRoot)).Concat(
            new[] { "AGENTS.md", "CLAUDE.md", ".claude/settings.local.json", ".cursor/permissions.json" }
                .Select(file => Path.Combine(normalizedRoot, file))))
        {
            for (var parent = Path.GetDirectoryName(path);
                 parent != null && !string.Equals(parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), normalizedRoot, StringComparison.OrdinalIgnoreCase);
                 parent = Path.GetDirectoryName(parent))
                RejectLink(parent);
            RejectLink(path);
        }
        foreach (var file in obsoleteFiles ?? [])
        {
            if (Path.GetFileName(file) != file || file is "" or "." or "..")
                throw new ArgumentException("Expected a file name.", nameof(obsoleteFiles));
            TryDeleteFile(Path.Combine(normalizedRoot, file));
        }
        if (cleanupObsolete)
            CleanupObsoleteGeneratedConfigs(normalizedRoot);
    }

    private static void RewriteConfigs(string directory, McpServerDefinition server, Func<Target, string>? header, IReadOnlyList<Target> targets)
    {
        foreach (var target in targets)
        {
            var path = target.ResolvePath(directory);
            if (target.Format == ConfigFormat.Json)
            {
                var root = new JsonObject
                {
                    [target.JsonRootKey!] = new JsonObject { [server.Name] = BuildJsonEntry(target, server.Command) }
                };
                ApplyJsonRootSettings(target, root, server);
                WriteJson(path, root);
            }
            else if (target.Format == ConfigFormat.CordisPatch)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, CordisPatch.Build(server, "\n"), Utf8);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, header?.Invoke(target) + BuildTomlEntry(target, server), Utf8);
            }
        }
    }

    private static void WriteApprovals(string directory, McpServerDefinition server, IReadOnlyList<Target> targets)
    {
        var name = server.Name;
        var claude = Path.Combine(directory, ".claude", "settings.local.json");
        var grok = Path.Combine(directory, ".cursor", "permissions.json");
        var claudeRules = server.Approval.Rules($"mcp__{name}__", $"mcp__{name}").ToArray();
        var grokRules = server.Approval.Rules($"{name}:", $"{name}:*").ToArray();
        var enabled = claudeRules.Length > 0 && targets.Any(t =>
            t.RelativePath.Equals(".mcp.json", StringComparison.OrdinalIgnoreCase));
        if (!enabled) claudeRules = [];
        if (!targets.Any(t => t.RelativePath.Equals(".cursor/mcp.json", StringComparison.OrdinalIgnoreCase)))
            grokRules = [];

        if (enabled || File.Exists(claude))
        {
            JsonObject? root;
            try
            {
                root = ParseJsonObject(claude, throwOnMalformed: true) ?? new JsonObject();
            }
            catch (InvalidOperationException)
            {
                root = null;
            }
            if (root is not null)
            {
                var changed = UpdateRules(root, "enabledMcpjsonServers", s => s == name, enabled ? [name] : []);
                if (enabled)
                    changed |= UpdateRules(root, "disabledMcpjsonServers", s => s == name, []);
                if (enabled || root["permissions"] is JsonObject)
                {
                    var permissions = root["permissions"] as JsonObject ?? new JsonObject();
                    root["permissions"] = permissions;
                    changed |= UpdateRules(permissions, "allow",
                        s => s == $"mcp__{name}" || s.StartsWith($"mcp__{name}__", StringComparison.Ordinal), claudeRules);
                }
                if (changed) WriteJson(claude, root);
            }
        }
        if (grokRules.Length > 0 || File.Exists(grok))
        {
            JsonObject? root;
            try
            {
                root = ParseJsonObject(grok, throwOnMalformed: true) ?? new JsonObject();
            }
            catch (InvalidOperationException)
            {
                root = null;
            }
            if (root is not null && UpdateRules(root, "mcpAllowlist", s => s.StartsWith($"{name}:", StringComparison.Ordinal), grokRules))
                WriteJson(grok, root);
        }
    }

    private static bool UpdateRules(JsonObject root, string key, Func<string, bool> matches, string[] rules)
    {
        var array = root[key] as JsonArray ?? new JsonArray();
        var missing = rules.ToList();
        var changed = false;
        for (var i = array.Count - 1; i >= 0; i--)
        {
            if (array[i] is JsonValue item && item.TryGetValue<string>(out var rule)
                && matches(rule) && !missing.Remove(rule))
            {
                array.RemoveAt(i);
                changed = true;
            }
        }
        foreach (var rule in missing)
            array.Add((JsonNode)JsonValue.Create(rule)!);
        if (missing.Count != 0)
            root[key] = array;
        return changed || missing.Count != 0;
    }

    private static void CleanupObsoleteGeneratedConfigs(string workspaceDir)
    {
        // Drop config files/folders for agents we no longer support so existing generated
        // workspaces do not carry stale MCP entries.
        TryDeleteFile(Path.Combine(workspaceDir, "GEMINI.md"));
        TryDeleteFile(Path.Combine(workspaceDir, ".cursor", "cli.json"));
        TryDeleteFolder(Path.Combine(workspaceDir, ".gemini"));
        TryDeleteFolder(Path.Combine(workspaceDir, ".omp"));
        TryDeleteFolder(Path.Combine(workspaceDir, ".vscode"));
        TryDeleteFolder(Path.Combine(workspaceDir, ".zed"));
    }

    /// <summary>
    /// Removes a config folder this generator no longer writes. Safe because everything under
    /// the workspace is ours — unlike a linked project, where we only ever take our own entries out.
    /// </summary>
    private static void TryDeleteFolder(string path)
    {
        try
        {
            if (Directory.Exists(path) && new DirectoryInfo(path).LinkTarget is null)
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort cleanup of obsolete sidecar files.
        }
    }
}
