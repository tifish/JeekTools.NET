using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using Tokens = YamlDotNet.Core.Tokens;

namespace JeekTools.Agents;

/// <summary>Edits only delimited Cordis sequence entries. Never evaluates YAML tags.</summary>
public static class CordisPatch
{
    private const string Marker = "# JeekTools.Agents Cordis ";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public static string ServerName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var safe = new string(name.Select(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '-').ToArray());
        return safe == name && safe.Length <= 32 ? name : safe[..Math.Min(19, safe.Length)] + "-" + Hash(name)[..12];
    }

    private static string Quote(string value)
    {
        if (value.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029'))
            throw new ArgumentException("Cordis values must be single-line strings.");
        return "'" + value.Replace("'", "''") + "'";
    }

    private static List<string> Header(string name) =>
        [
            "- insert:",
            $"    - id: 'jeek-{name}'",
            "      name: '@deepseek-ai/dsh-mcp-client'",
            "      config:",
            $"        serverName: '{name}'",
            "        transport: stdio"
        ];

    internal static string Build(McpServerDefinition server, string newline)
    {
        var name = ServerName(server.Name);
        var command = server.Command;
        var lines = Header(name);
        lines.Add($"        command: {Quote(command.Command)}");
        lines.Add(command.HasArguments ? "        args:" : "        args: []");
        foreach (var arg in command.Arguments) lines.Add("          - " + Quote(arg));
        if (command.WorkingDirectory is { Length: > 0 } cwd) lines.Add("        cwd: " + Quote(cwd));
        if (command.Environment is { Count: > 0 } env)
        {
            lines.Add("        env:");
            foreach (var (variable, value) in env) lines.Add($"          {Quote(variable)}: {Quote(value)}");
        }
        var body = string.Join("\n", lines) + "\n";
        var key = name + " " + Hash(body);
        return $"{Marker}BEGIN {key}\n{body}{Marker}END {key}\n".Replace("\n", newline);
    }

    private sealed record Block(int Start, int End);
    private static string Read(string path) => File.Exists(path) ? StrictUtf8.GetString(File.ReadAllBytes(path)) : "";

    public static bool ContainsManagedServer(string path, string? serverName = null) =>
        Contains(path, serverName, allowScripts: false);

    internal static bool HasLink(string path, string serverName) =>
        Contains(path, serverName, allowScripts: true);

    private static bool Contains(string path, string? serverName, bool allowScripts)
    {
        try
        {
            var blocks = Scan(Read(path), path, null, allowScripts);
            return serverName == null ? blocks.Count != 0 : blocks.ContainsKey(ServerName(serverName));
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            return false;
        }
    }

    internal static void Update(string path, McpServerDefinition server, bool selected, bool preserveFile)
    {
        var text = Read(path);
        if (!selected && !text.Contains(Marker, StringComparison.Ordinal)) return;
        var name = ServerName(server.Name);
        var blocks = Scan(text, path, selected ? name : null, allowScripts: true);
        if (!blocks.TryGetValue(name, out var block) && !selected) return;

        // Prepending keeps even a missing final newline intact through multiple independent links.
        var start = block?.Start ?? (text.StartsWith('\uFEFF') ? 1 : 0);
        var replacement = selected ? Build(server, text.Contains("\r\n") ? "\r\n" : "\n") : "";
        var updated = text[..start] + replacement + text[(block?.End ?? start)..];
        if (updated == text) return;
        if (!preserveFile && updated.TrimStart('\uFEFF').Length == 0)
            File.Delete(path);
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, updated, StrictUtf8);
        }
    }

    private static Dictionary<string, Block> Scan(string text, string path, string? adding, bool allowScripts)
    {
        InvalidOperationException Invalid(string reason) => new($"Cannot merge Cordis patch '{path}': {reason}.");
        var blocks = new Dictionary<string, Block>(StringComparer.Ordinal);
        var offset = text.StartsWith('\uFEFF') ? 1 : 0;
        var start = -1;
        var bodyStart = 0;
        string[] key = [];
        var foreignStart = offset;
        var foreignNames = new HashSet<string>(StringComparer.Ordinal);
        var foreignIds = new HashSet<string>(StringComparer.Ordinal);

        // Parser events discard the explicit key indicator. Only explicit Key tokens
        // consume a '?', while implicit keys have a zero-width token.
        var comments = new HashSet<long>();
        try
        {
            var scanner = new Scanner(new StringReader(text[offset..]), skipComments: false);
            while (scanner.MoveNext())
            {
                if (scanner.Current is Tokens.Key indicator && indicator.Start.Index != indicator.End.Index)
                    throw Invalid("explicit YAML key");
                if (scanner.Current is Tokens.Comment comment)
                    comments.Add(offset + comment.Start.Index);
            }
        }
        catch (YamlException) { throw Invalid("invalid YAML"); }

        while (offset < text.Length)
        {
            var pos = offset;
            var lf = text.IndexOf('\n', pos);
            offset = lf < 0 ? text.Length : lf + 1;
            var line = text[pos..(lf < 0 ? text.Length : lf)];
            if (lf >= 0 && line.EndsWith('\r')) line = line[..^1];
            if (line.Any(c => char.IsControl(c) && c != '\t' || c is '\u2028' or '\u2029'))
                throw Invalid("invalid line ending or control character");
            var content = line.TrimStart(' ');

            if (content.StartsWith(Marker.TrimEnd(), StringComparison.Ordinal) &&
                comments.Contains(pos + line.Length - content.Length))
            {
                if (line.StartsWith(Marker + "BEGIN ", StringComparison.Ordinal) && start < 0)
                {
                    CheckForeign(text[foreignStart..pos]);
                    key = line[(Marker.Length + 6)..].Split(' ');
                    if (key.Length != 2 || !Regex.IsMatch(key[0], "^[A-Za-z0-9_-]{1,32}$"))
                        throw Invalid("damaged start marker");
                    start = pos;
                    bodyStart = offset;
                }
                else if (start >= 0 && line == Marker + "END " + string.Join(' ', key))
                {
                    var body = text[bodyStart..pos].Replace("\r\n", "\n");
                    if (Hash(body) != key[1] || !IsGeneratedBody(body, key[0])
                        || !blocks.TryAdd(key[0], new(start, offset)))
                        throw Invalid("modified or duplicate managed block");
                    start = -1;
                    foreignStart = offset;
                }
                else throw Invalid("unmatched marker");
            }
        }
        if (start >= 0) throw Invalid("missing end marker");
        CheckForeign(text[foreignStart..]);
        foreach (var name in blocks.Keys.Append(adding))
            if (name != null && (foreignNames.Contains(name) || foreignIds.Contains("jeek-" + name)))
                throw Invalid($"unmanaged id or serverName conflict for {name}");
        return blocks;

        // Parse each gap independently so a foreign entry cannot continue a managed mapping.
        // Reading events never constructs objects or executes tags.
        void CheckForeign(string yaml)
        {
            if (yaml.Length == 0) return;
            try
            {
                var parser = new Parser(new StringReader(yaml));
                parser.Consume<StreamStart>();
                if (parser.TryConsume<StreamEnd>(out _)) return;
                if (!parser.Consume<DocumentStart>().IsImplicit ||
                    parser.Current is not SequenceStart { Start.Column: 1, Style: SequenceStyle.Block })
                    throw Invalid("expected a top-level block sequence");
                Visit(parser, 0);
                if (!parser.Consume<DocumentEnd>().IsImplicit) throw Invalid("explicit document end");
                parser.Consume<StreamEnd>();
            }
            catch (YamlException) { throw Invalid("invalid YAML"); }
        }

        void Visit(IParser parser, int depth, string? property = null)
        {
            if (depth > 64 || parser.Current is not NodeEvent node || !node.Anchor.IsEmpty)
                throw Invalid("unsupported nesting, anchor or alias");
            if (property is "id" or "serverName")
            {
                var id = parser.Consume<Scalar>();
                if (!id.Tag.IsEmpty || id.Style is ScalarStyle.Literal or ScalarStyle.Folded ||
                    id.Start.Line != id.End.Line || string.IsNullOrWhiteSpace(id.Value))
                    throw Invalid("ambiguous id or serverName");
                if (!(property == "id" ? foreignIds : foreignNames).Add(id.Value))
                    throw Invalid("duplicate unmanaged identity");
                return;
            }
            if (property == "insert" && node is not SequenceStart)
                throw Invalid("expected insert sequence");
            if (!node.Tag.IsEmpty && !(allowScripts && property != null &&
                node is Scalar && node.Tag.Value == "tag:yaml.org,2002:js"))
                throw Invalid("unsupported YAML tag");
            if (parser.TryConsume<SequenceStart>(out var sequence))
            {
                if (sequence.Style == SequenceStyle.Flow && !parser.Accept<SequenceEnd>(out _))
                    throw Invalid("flow sequence");
                while (!parser.TryConsume<SequenceEnd>(out _))
                {
                    if ((depth == 0 || property == "insert") &&
                        parser.Current is not MappingStart { Style: MappingStyle.Block })
                        throw Invalid("expected patch mapping");
                    Visit(parser, depth + 1);
                }
            }
            else if (parser.TryConsume<MappingStart>(out var mapping))
            {
                if (mapping.Style == MappingStyle.Flow && !parser.Accept<MappingEnd>(out _))
                    throw Invalid("flow mapping");
                var keys = new HashSet<string>(StringComparer.Ordinal);
                while (!parser.TryConsume<MappingEnd>(out _))
                {
                    var field = parser.Consume<Scalar>();
                    if (!field.Anchor.IsEmpty || !field.Tag.IsEmpty || field.Value is "" or "<<" ||
                        field.Style is ScalarStyle.Literal or ScalarStyle.Folded ||
                        field.Start.Line != field.End.Line || !keys.Add(field.Value))
                        throw Invalid("ambiguous or duplicate mapping key");
                    Visit(parser, depth + 1, field.Value);
                }
            }
            else
            {
                var scalar = parser.Consume<Scalar>();
                if (scalar.Style == ScalarStyle.Plain && (scalar.Value.Length == 0 || scalar.Start.Line != scalar.End.Line))
                    throw Invalid("missing or ambiguous value");
            }
        }
    }

    // A checksum alone also matches edited content if someone regenerated the markers.
    private static bool IsGeneratedBody(string body, string name)
    {
        const string quoted = "'(?:[^'\\p{Cc}\\u2028\\u2029]|'')*'";
        var header = string.Join("\n", Header(name)) + "\n";
        if (!body.StartsWith(header, StringComparison.Ordinal)) return false;
        var tail = body[header.Length..];
        const string pattern = @"\A        command: " + quoted + "\n" +
            @"        args:(?: \[\]\n|\n(?:          - " + quoted + @"\n)+)" +
            @"(?:        cwd: " + quoted + @"\n)?" +
            @"(?:        env:\n(?:          (?<key>" + quoted + "): " + quoted + @"\n)+)?\z";
        var match = Regex.Match(tail, pattern, RegexOptions.CultureInvariant);
        return match.Success && match.Groups["key"].Captures.Select(c => c.Value).Distinct().Count()
            == match.Groups["key"].Captures.Count;
    }
}
