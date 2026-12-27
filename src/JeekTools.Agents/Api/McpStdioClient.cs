using System.Text;
using System.Text.Json.Nodes;
using JeekTools.Agents.Acp;

namespace JeekTools.Agents.Api;

public sealed record McpToolDescriptor(
    string Name,
    string Description,
    JsonObject InputSchema);

public sealed record McpToolCallResult(
    string Content,
    bool IsError);

public interface IMcpToolExecutor : IAsyncDisposable
{
    IReadOnlyList<McpToolDescriptor> Tools { get; }
    Task<McpToolCallResult> CallToolAsync(string name, JsonObject arguments, CancellationToken cancellationToken = default);
}

/// <summary>
/// Lightweight, Native-AOT-safe MCP stdio client built on <see cref="StdioAcpTransport"/> and
/// <see cref="AcpClient"/> so direct API-key LLM sessions can discover and call host MCP tools.
/// </summary>
public sealed class McpStdioClient : IMcpToolExecutor
{
    private const int MaxToolOutputChars = 48_000;

    private readonly StdioAcpTransport _transport;
    private readonly AcpClient _client;
    private readonly List<McpToolDescriptor> _tools = [];
    private int _disposed;

    public IReadOnlyList<McpToolDescriptor> Tools => _tools;

    private McpStdioClient(StdioAcpTransport transport, AcpClient client)
    {
        _transport = transport;
        _client = client;
    }

    public static async Task<McpStdioClient> ConnectAsync(
        AcpMcpServer server,
        string workingDirectory,
        CancellationToken cancellationToken = default)
    {
        var transport = StdioAcpTransport.Start(server.Command, server.Args, workingDirectory, server.Env);
        var client = new AcpClient(transport);
        var mcp = new McpStdioClient(transport, client);
        try
        {
            await mcp.InitializeAsync(cancellationToken).ConfigureAwait(false);
            return mcp;
        }
        catch
        {
            await mcp.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task InitializeAsync(CancellationToken cancellationToken)
    {
        var initParams = new JsonObject
        {
            ["protocolVersion"] = "2024-11-05",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject
            {
                ["name"] = "JeekTools.Agents",
                ["version"] = "1.0.0"
            }
        };

        await _client.SendRequestAsync("initialize", initParams, cancellationToken).ConfigureAwait(false);
        await _client.SendNotificationAsync("notifications/initialized", new JsonObject(), cancellationToken).ConfigureAwait(false);

        var listResult = await _client.SendRequestAsync("tools/list", new JsonObject(), cancellationToken).ConfigureAwait(false);
        if (listResult?["tools"] is JsonArray toolsArray)
        {
            foreach (var item in toolsArray)
            {
                if (item is not JsonObject obj)
                    continue;
                var name = obj["name"]?.GetValue<string>()?.Trim();
                if (string.IsNullOrWhiteSpace(name))
                    continue;
                var description = obj["description"]?.GetValue<string>() ?? "";
                var schema = obj["inputSchema"] is JsonObject s
                    ? (JsonObject)s.DeepClone()
                    : new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() };
                if (schema["type"] is null)
                    schema["type"] = "object";
                _tools.Add(new McpToolDescriptor(name, description, schema));
            }
        }
    }

    public async Task<McpToolCallResult> CallToolAsync(
        string name,
        JsonObject arguments,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return new("MCP client is closed.", true);

        try
        {
            var parameters = new JsonObject
            {
                ["name"] = name,
                ["arguments"] = arguments.DeepClone()
            };
            var result = await _client.SendRequestAsync("tools/call", parameters, cancellationToken).ConfigureAwait(false);
            var isError = result?["isError"] is JsonValue ev && ev.TryGetValue<bool>(out var b) && b;
            var text = ExtractContentText(result);
            if (text.Length > MaxToolOutputChars)
                text = text[..MaxToolOutputChars] + "\n...[output truncated]";
            return new(text, isError);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new($"Tool execution failed: {ex.Message}", true);
        }
    }

    public string GetRecentStderr(int maxChars = 1200) => _transport.GetRecentStderr(maxChars);

    private static string ExtractContentText(JsonObject? result)
    {
        if (result == null)
            return "";
        if (result["content"] is not JsonArray arr)
            return result.ToJsonString();

        var sb = new StringBuilder();
        foreach (var node in arr)
        {
            if (node is not JsonObject block)
                continue;
            var text = block["text"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(text))
            {
                if (sb.Length > 0) sb.AppendLine();
                sb.Append(text);
            }
            else if (block["resource"] is JsonObject res && res["text"]?.GetValue<string>() is { Length: > 0 } resText)
            {
                if (sb.Length > 0) sb.AppendLine();
                sb.Append(resText);
            }
        }
        return sb.Length > 0 ? sb.ToString() : result.ToJsonString();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        await _client.DisposeAsync().ConfigureAwait(false);
    }
}
