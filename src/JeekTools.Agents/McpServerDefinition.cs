namespace JeekTools.Agents;

public enum McpApprovalMode { ClientDefault, Ask, AllowSelectedTools, AllowServer }

public sealed record McpApprovalPolicy(
    McpApprovalMode Mode = McpApprovalMode.ClientDefault, IReadOnlyList<string>? Tools = null)
{
    internal IEnumerable<string> Rules(string prefix, string wildcard) => Mode switch
    {
        McpApprovalMode.AllowServer => [wildcard],
        McpApprovalMode.AllowSelectedTools => (Tools ?? []).Distinct().Select(tool => prefix + tool),
        _ => []
    };
}

public sealed record McpStdioCommand(
    string Command, IReadOnlyList<string> Arguments, string? WorkingDirectory = null,
    IReadOnlyDictionary<string, string>? Environment = null)
{
    public bool HasArguments => Arguments.Count > 0;
}

public sealed record McpServerDefinition
{
    public string Name { get; }
    public McpStdioCommand Command { get; }
    public McpApprovalPolicy Approval { get; }

    public McpServerDefinition(string name, McpStdioCommand command, McpApprovalPolicy? approval = null)
    {
        // Identifiers enter TOML bare keys and permission patterns. Never accept wildcards.
        ValidateId(name, false);
        Name = name;
        Command = command;
        Approval = approval ?? new();
        if (Approval.Tools is { } tools)
        {
            foreach (var tool in tools)
                ValidateId(tool, true);
            Approval = Approval with { Tools = Array.AsReadOnly(tools.ToArray()) };
        }
    }

    private static void ValidateId(string value, bool allowDot)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Any(c =>
            !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_' && !(allowDot && c == '.')))
            throw new ArgumentException($"Invalid MCP identifier '{value}'.");
    }
}
