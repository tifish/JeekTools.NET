using System.Text.Json.Nodes;

namespace JeekTools.Agents.Acp;

public sealed record AcpMcpServer(
    string Name,
    string Command,
    IReadOnlyList<string> Args,
    IReadOnlyDictionary<string, string>? Env = null);

public sealed record AcpCapabilities(
    bool LoadSession = false,
    bool SupportsImage = false,
    bool SupportsEmbeddedContext = false,
    bool SupportsHttpMcp = false,
    bool SupportsSseMcp = false,
    bool SupportsAcpMcp = false);

public sealed record AcpConfigChoice(
    string Value,
    string Name,
    string? Description = null)
{
    public override string ToString() => Name;
}

public sealed record AcpConfigOption(
    string Id,
    string Name,
    string? Category,
    string? Description,
    string CurrentValue,
    IReadOnlyList<AcpConfigChoice> Options);

public sealed record AcpSlashCommand(
    string Name,
    string Description,
    string? InputHint = null);

public sealed record AcpPlanEntry(
    string Content,
    string Status,
    string? Priority = null);

public sealed record AcpPermissionOption(
    string OptionId,
    string Name,
    string? Kind = null);

public sealed record AcpPermissionRequest(
    string RequestId,
    string SessionId,
    string? ToolCallId,
    string Title,
    string? Kind,
    string? Detail,
    IReadOnlyList<AcpPermissionOption> Options);

public sealed record AcpUsageInfo(long Used, long Size);

public sealed record AcpPromptContent(
    string Kind,
    string? Text = null,
    string? ImageBase64 = null,
    string? MimeType = null)
{
    public static AcpPromptContent FromText(string text) => new("text", Text: text);
    public static AcpPromptContent FromImage(string base64, string mimeType) =>
        new("image", ImageBase64: base64, MimeType: mimeType);
}

public sealed record AcpTurnResult(string StopReason, string? ErrorMessage = null);

public enum AcpTimelineItemKind
{
    UserMessage,
    AssistantMessage,
    Thought,
    ToolCall,
    SystemNotice
}

public sealed record AcpTimelineItem(
    string Id,
    AcpTimelineItemKind Kind,
    string Text,
    string? Title = null,
    string? ToolKind = null,
    string? ToolStatus = null,
    string? ToolDetail = null,
    bool IsStreaming = false,
    bool IsError = false,
    int ImageCount = 0,
    DateTimeOffset Timestamp = default);

public sealed record AcpSessionSnapshot(
    string? SessionId,
    string AgentTitle,
    bool IsConnected,
    bool IsBusy,
    AcpCapabilities Capabilities,
    IReadOnlyList<AcpConfigOption> ConfigOptions,
    IReadOnlyList<AcpSlashCommand> AvailableCommands,
    IReadOnlyList<AcpPlanEntry> Plan,
    AcpUsageInfo? Usage,
    IReadOnlyList<AcpTimelineItem> Items,
    AcpPermissionRequest? PendingPermission,
    string? ErrorMessage,
    bool AutoApproveAll = true);

public sealed record AcpSessionOptions(
    string WorkingDirectory,
    string DisplayName = "ACP Agent",
    string ClientName = "JeekTools.Agents",
    string ClientVersion = "1.0.0",
    IReadOnlyList<AcpMcpServer>? McpServers = null,
    Func<AcpPermissionRequest, string?>? AutoApprovePermission = null,
    bool AutoApproveAll = true);

public interface IAcpTransport : IAsyncDisposable
{
    event Action<JsonObject>? MessageReceived;
    event Action<string>? StderrReceived;
    event Action<int>? Exited;
    Task SendAsync(JsonObject message, CancellationToken cancellationToken = default);
    string GetRecentStderr(int maxChars = 1200);
}

public interface IAgentAcpSession : IAsyncDisposable
{
    AcpSessionSnapshot Snapshot { get; }
    bool AutoApproveAll { get; set; }
    event Action<AcpSessionSnapshot>? StateChanged;
    event Action<int>? Exited;
    Task StartAsync(CancellationToken cancellationToken = default);
    Task<AcpTurnResult> SendPromptAsync(IReadOnlyList<AcpPromptContent> contents, CancellationToken cancellationToken = default);
    Task CancelTurnAsync(CancellationToken cancellationToken = default);
    Task NewConversationAsync(CancellationToken cancellationToken = default);
    Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default);
    void RespondPermission(string requestId, string? optionId);
    string GetRecentStderr(int maxChars = 1200);
}

public sealed class AcpProtocolException(int code, string message) : Exception(message)
{
    public int Code { get; } = code;
}

public static class AcpPermissionPolicies
{
    public static string? SelectAllowOption(AcpPermissionRequest request)
    {
        if (request.Options.Count == 0)
            return null;

        return request.Options.FirstOrDefault(o =>
                string.Equals(o.Kind, "allow_once", StringComparison.OrdinalIgnoreCase))?.OptionId
            ?? request.Options.FirstOrDefault(o =>
                string.Equals(o.Kind, "allow_always", StringComparison.OrdinalIgnoreCase))?.OptionId
            ?? request.Options.FirstOrDefault(o =>
                o.Kind is { Length: > 0 } k
                && (k.StartsWith("allow", StringComparison.OrdinalIgnoreCase)
                    || k.StartsWith("approve", StringComparison.OrdinalIgnoreCase)))?.OptionId
            ?? request.Options.FirstOrDefault(o =>
                o.OptionId.Equals("allow", StringComparison.OrdinalIgnoreCase)
                || o.OptionId.Equals("allow_once", StringComparison.OrdinalIgnoreCase)
                || o.OptionId.Equals("allow_always", StringComparison.OrdinalIgnoreCase)
                || o.OptionId.Equals("approve", StringComparison.OrdinalIgnoreCase)
                || o.OptionId.Equals("yes", StringComparison.OrdinalIgnoreCase))?.OptionId
            ?? request.Options.FirstOrDefault(o =>
                o.Name.StartsWith("Allow", StringComparison.OrdinalIgnoreCase)
                || o.Name.StartsWith("Approve", StringComparison.OrdinalIgnoreCase)
                || o.Name.Contains("允许", StringComparison.Ordinal)
                || o.Name.Contains("同意", StringComparison.Ordinal)
                || o.Name.Contains("批准", StringComparison.Ordinal))?.OptionId;
    }

    public static Func<AcpPermissionRequest, string?>? FromMcpServer(McpServerDefinition? server)
    {
        if (server?.Approval is not { } approval
            || approval.Mode is not (McpApprovalMode.AllowServer or McpApprovalMode.AllowSelectedTools))
        {
            return null;
        }

        var serverName = server.Name;
        var tools = approval.Tools ?? [];

        return request =>
        {
            if (request.Options.Count == 0)
                return null;

            var haystack = $"{request.Title}\n{request.Detail}";
            var matched = false;
            if (approval.Mode == McpApprovalMode.AllowServer)
            {
                matched = !string.IsNullOrWhiteSpace(serverName)
                    && haystack.Contains(serverName, StringComparison.OrdinalIgnoreCase);
                if (!matched && tools.Count > 0)
                    matched = tools.Any(t => !string.IsNullOrWhiteSpace(t)
                        && haystack.Contains(t, StringComparison.OrdinalIgnoreCase));
            }
            else if (tools.Count > 0)
            {
                matched = tools.Any(t => !string.IsNullOrWhiteSpace(t)
                    && haystack.Contains(t, StringComparison.OrdinalIgnoreCase));
            }

            if (!matched)
                return null;

            return SelectAllowOption(request);
        };
    }
}
