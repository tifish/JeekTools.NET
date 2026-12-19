using System.Text;
using System.Text.RegularExpressions;

namespace JeekTools.Sync;

/// <summary>
/// Syncthing-compatible <c>.stignore</c> parser and path matcher.
/// Supports:
/// - Blank lines and <c>//</c> comments
/// - <c>#include relative/path</c> directives (root-confined, cycle-safe)
/// - Leading flags in any order: <c>!</c> (negation), <c>(?i)</c> (case-insensitive), <c>(?d)</c> (deletable)
/// - Leading <c>/</c> (root-anchored), trailing <c>/</c> (directory match), <c>*</c>, <c>**</c>, <c>?</c>, <c>[...]</c>
/// - First-match-wins top-to-bottom evaluation
/// Also enforces built-in ignore rules for sync metadata and temporary files (<c>.stfolder</c>,
/// <c>.stignore</c>, <c>.stversions</c>, <c>~syncthing~*</c>, <c>.syncthing.*</c>, <c>.jeek-sync-*</c>,
/// <c>.jeekphoto-sync-*</c>, <c>.trashed-*</c>, <c>Thumbs.db</c>, <c>desktop.ini</c>, <c>.DS_Store</c>).
/// </summary>
public sealed class StIgnoreMatcher
{
    public const string IgnoreFileName = ".stignore";

    private sealed record Rule(
        Regex Regex,
        bool Negated,
        bool Deletable,
        bool DirectoryOnly,
        bool Anchored);

    private readonly List<Rule> _rules;
    private readonly HashSet<string> _loadedFiles;

    private StIgnoreMatcher(List<Rule> rules, HashSet<string> loadedFiles)
    {
        _rules = rules;
        _loadedFiles = loadedFiles;
    }

    public static StIgnoreMatcher Empty { get; } = new([], new HashSet<string>(StringComparer.OrdinalIgnoreCase));

    /// <summary>Full paths of <c>.stignore</c> and any <c>#include</c>d files loaded for this matcher.</summary>
    public IReadOnlySet<string> LoadedFiles => _loadedFiles;

    /// <summary>Loads <c>.stignore</c> from <paramref name="rootDirectory"/> if present.</summary>
    public static StIgnoreMatcher LoadFromDirectory(string rootDirectory, bool defaultCaseInsensitive = true)
    {
        var normalizedRoot = Path.GetFullPath(rootDirectory);
        var loadedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rules = new List<Rule>();
        var stIgnorePath = Path.Combine(normalizedRoot, IgnoreFileName);
        if (File.Exists(stIgnorePath))
            LoadFileRecursive(normalizedRoot, stIgnorePath, defaultCaseInsensitive, rules, loadedFiles, depth: 0);
        return new StIgnoreMatcher(rules, loadedFiles);
    }

    /// <summary>Parses raw <c>.stignore</c> lines directly (useful for testing or in-memory rules).</summary>
    public static StIgnoreMatcher ParseLines(IEnumerable<string> lines, bool defaultCaseInsensitive = true)
    {
        var rules = new List<Rule>();
        foreach (var raw in lines)
        {
            if (TryParseRule(raw, defaultCaseInsensitive, out var rule))
                rules.Add(rule);
        }

        return new StIgnoreMatcher(rules, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Built-in always-ignored metadata, sync temp files, and OS junk names checked on every path segment.
    /// </summary>
    public static bool IsBuiltInIgnoredSegment(string segment)
    {
        if (string.IsNullOrEmpty(segment))
            return true;
        if (segment.Equals(StFolderMarker.MarkerName, StringComparison.OrdinalIgnoreCase)
            || segment.Equals(IgnoreFileName, StringComparison.OrdinalIgnoreCase)
            || segment.Equals(".stversions", StringComparison.OrdinalIgnoreCase)
            || segment.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase)
            || segment.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)
            || segment.Equals(".DS_Store", StringComparison.OrdinalIgnoreCase)
            || segment.Equals(".nomedia", StringComparison.OrdinalIgnoreCase)
            || segment.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase)
            || segment.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase))
            return true;

        return segment.StartsWith("~syncthing~", StringComparison.OrdinalIgnoreCase)
               || segment.StartsWith(".syncthing.", StringComparison.OrdinalIgnoreCase)
               || segment.StartsWith(".jeek-sync-", StringComparison.OrdinalIgnoreCase)
               || segment.StartsWith(".jeekphoto-sync-", StringComparison.OrdinalIgnoreCase)
               || segment.StartsWith(".trashed-", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Returns true if any segment in <paramref name="relativePath"/> is a built-in ignored file/folder.</summary>
    public static bool IsBuiltInIgnoredPath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return true;
        var normalized = NormalizeRelativePath(relativePath);
        if (normalized.Length == 0)
            return true;

        var start = 0;
        while (start < normalized.Length)
        {
            var slash = normalized.IndexOf('/', start);
            var segment = slash < 0 ? normalized[start..] : normalized[start..slash];
            if (IsBuiltInIgnoredSegment(segment))
                return true;
            if (slash < 0)
                break;
            start = slash + 1;
        }

        return false;
    }

    /// <summary>Returns true if <paramref name="relativePath"/> should be ignored by built-in rules or <c>.stignore</c>.</summary>
    public bool IsIgnored(string relativePath, bool isDirectory = false)
    {
        var normalized = NormalizeRelativePath(relativePath);
        if (normalized.Length == 0 || IsBuiltInIgnoredPath(normalized))
            return true;
        if (_rules.Count == 0)
            return false;

        // Evaluate top-to-bottom; first matching rule wins (matching Syncthing).
        foreach (var rule in _rules)
        {
            if (MatchesRule(rule, normalized, isDirectory))
                return !rule.Negated;
        }

        return false;
    }

    /// <summary>Returns true if the changed file path is <c>.stignore</c> or one of its <c>#include</c>d files.</summary>
    public bool IsIgnoreDefinitionFile(string fullPath)
    {
        var normalized = Path.GetFullPath(fullPath);
        if (Path.GetFileName(normalized).Equals(IgnoreFileName, StringComparison.OrdinalIgnoreCase))
            return true;
        return _loadedFiles.Contains(normalized);
    }

    private static bool MatchesRule(Rule rule, string normalizedPath, bool isDirectory)
    {
        if (rule.DirectoryOnly)
        {
            // A trailing-slash rule like "cache/" matches the directory "cache" and any descendant "cache/a.jpg".
            if (isDirectory && MatchesPath(rule, normalizedPath))
                return true;

            var slash = normalizedPath.IndexOf('/');
            while (slash > 0)
            {
                var ancestor = normalizedPath[..slash];
                if (MatchesPath(rule, ancestor))
                    return true;
                slash = normalizedPath.IndexOf('/', slash + 1);
            }

            return false;
        }

        // Standard rule matches the path itself, or any ancestor directory (Syncthing ignores descendants of ignored dirs).
        if (MatchesPath(rule, normalizedPath))
            return true;

        var idx = normalizedPath.IndexOf('/');
        while (idx > 0)
        {
            var ancestor = normalizedPath[..idx];
            if (MatchesPath(rule, ancestor))
                return true;
            idx = normalizedPath.IndexOf('/', idx + 1);
        }

        return false;
    }

    private static bool MatchesPath(Rule rule, string candidate)
    {
        if (rule.Regex.IsMatch(candidate))
            return true;

        if (!rule.Anchored)
        {
            // Unanchored patterns also match any path suffix starting after a '/'.
            var slash = candidate.IndexOf('/');
            while (slash >= 0 && slash + 1 < candidate.Length)
            {
                if (rule.Regex.IsMatch(candidate[(slash + 1)..]))
                    return true;
                slash = candidate.IndexOf('/', slash + 1);
            }
        }

        return false;
    }

    private static void LoadFileRecursive(
        string rootDirectory,
        string filePath,
        bool defaultCaseInsensitive,
        List<Rule> rules,
        HashSet<string> loadedFiles,
        int depth)
    {
        if (depth > 16)
            return;

        var full = Path.GetFullPath(filePath);
        if (!IsInsideRoot(rootDirectory, full) || !loadedFiles.Add(full) || !File.Exists(full))
            return;

        string[] lines;
        try
        {
            lines = File.ReadAllLines(full, Encoding.UTF8);
        }
        catch
        {
            return;
        }

        var fileDir = Path.GetDirectoryName(full) ?? rootDirectory;
        foreach (var raw in lines)
        {
            var trimmed = raw.Trim();
            if (trimmed.StartsWith("#include ", StringComparison.OrdinalIgnoreCase))
            {
                var includeRel = trimmed["#include ".Length..].Trim();
                if (string.IsNullOrEmpty(includeRel))
                    continue;
                var candidate = Path.GetFullPath(Path.Combine(fileDir, includeRel));
                LoadFileRecursive(rootDirectory, candidate, defaultCaseInsensitive, rules, loadedFiles, depth + 1);
                continue;
            }

            if (TryParseRule(raw, defaultCaseInsensitive, out var rule))
                rules.Add(rule);
        }
    }

    private static bool TryParseRule(string rawLine, bool defaultCaseInsensitive, out Rule rule)
    {
        rule = null!;
        var line = rawLine.Trim();
        if (line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal))
            return false;

        var negated = false;
        var caseInsensitive = defaultCaseInsensitive;
        var deletable = false;

        // Parse leading Syncthing prefixes in any order: !, (?i), (?d)
        while (line.Length > 0)
        {
            if (line.StartsWith('!'))
            {
                negated = !negated;
                line = line[1..];
            }
            else if (line.StartsWith("(?i)", StringComparison.Ordinal))
            {
                caseInsensitive = true;
                line = line[4..];
            }
            else if (line.StartsWith("(?d)", StringComparison.Ordinal))
            {
                deletable = true;
                line = line[4..];
            }
            else
            {
                break;
            }
        }

        line = line.Replace('\\', '/');
        if (line.Length == 0)
            return false;

        var anchored = line.StartsWith('/');
        if (anchored)
            line = line.TrimStart('/');

        var directoryOnly = line.EndsWith('/');
        if (directoryOnly)
            line = line.TrimEnd('/');

        if (line.Length == 0)
            return false;

        var regexPattern = GlobToRegex(line);
        var options = RegexOptions.CultureInvariant;
        if (caseInsensitive)
            options |= RegexOptions.IgnoreCase;

        try
        {
            rule = new Rule(new Regex(regexPattern, options, TimeSpan.FromMilliseconds(250)), negated, deletable, directoryOnly, anchored);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static string GlobToRegex(string glob)
    {
        var sb = new StringBuilder(glob.Length * 2 + 4);
        sb.Append('^');
        for (var i = 0; i < glob.Length; i++)
        {
            var ch = glob[i];
            if (ch == '*')
            {
                if (i + 1 < glob.Length && glob[i + 1] == '*')
                {
                    // "**/foo" should also match "foo" at root.
                    if (i + 2 < glob.Length && glob[i + 2] == '/')
                    {
                        sb.Append("(?:.*/)?");
                        i += 2;
                    }
                    else
                    {
                        sb.Append(".*");
                        i++;
                    }
                }
                else
                {
                    sb.Append("[^/]*");
                }
            }
            else if (ch == '?')
            {
                sb.Append("[^/]");
            }
            else if (ch == '[')
            {
                var close = glob.IndexOf(']', i + 1);
                if (close > i + 1)
                {
                    var content = glob[(i + 1)..close];
                    sb.Append('[');
                    if (content.StartsWith('!'))
                    {
                        sb.Append('^');
                        sb.Append(content[1..]);
                    }
                    else
                    {
                        sb.Append(content);
                    }
                    sb.Append(']');
                    i = close;
                }
                else
                {
                    sb.Append(@"\[");
                }
            }
            else
            {
                sb.Append(Regex.Escape(ch.ToString()));
            }
        }
        sb.Append('$');
        return sb.ToString();
    }

    private static bool IsInsideRoot(string rootDirectory, string fullPath)
    {
        var normalizedRoot = rootDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                             + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
    }

    public static string NormalizeRelativePath(string path) =>
        path.Replace('\\', '/').Trim().TrimStart('/');
}
