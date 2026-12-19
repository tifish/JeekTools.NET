using System.Text;
using System.Text.Json.Nodes;

namespace JeekTools.Mcp;

/// <summary>
/// Shared MCP JSON-RPC 2.0 protocol helpers used by both <see cref="McpHost"/>
/// and <c>JeekTools.Mcp.Adapter</c>.
/// </summary>
public static class McpProtocol
{
    public const string SupportedProtocolVersion = "2025-06-18";

    public static readonly string[] KnownProtocolVersions =
    [
        "2024-11-05",
        "2025-03-26",
        SupportedProtocolVersion,
    ];

    public static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    public static string NegotiateProtocolVersion(string? requestedVersion) =>
        requestedVersion is not null && KnownProtocolVersions.Contains(requestedVersion)
            ? requestedVersion
            : SupportedProtocolVersion;

    public static JsonObject InitializeResult(
        string name,
        string title,
        string version,
        string? requestedVersion,
        bool listChanged = false)
    {
        var toolsCap = new JsonObject();
        if (listChanged)
            toolsCap["listChanged"] = true;

        return new JsonObject
        {
            ["protocolVersion"] = NegotiateProtocolVersion(requestedVersion),
            ["capabilities"] = new JsonObject { ["tools"] = toolsCap },
            ["serverInfo"] = new JsonObject
            {
                ["name"] = name,
                ["title"] = title,
                ["version"] = version,
            },
        };
    }

    public static JsonObject ToolText(string text, bool isError = false)
    {
        var result = new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
        };
        if (isError)
            result["isError"] = true;
        return result;
    }

    public static JsonObject RpcResult(JsonNode? id, JsonNode result) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };

    public static JsonObject RpcError(JsonNode? id, int code, string message) =>
        new()
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
        };

    public static bool ExpectsResponse(JsonNode message) => message switch
    {
        JsonObject single => single["id"] is not null,
        JsonArray batch => batch.Any(item => item is JsonObject entry && entry["id"] is not null),
        _ => true,
    };

    public static JsonNode? RequestId(JsonNode message) => message switch
    {
        JsonObject single => single["id"],
        JsonArray batch => batch
            .OfType<JsonObject>()
            .Select(entry => entry["id"])
            .FirstOrDefault(id => id is not null),
        _ => null,
    };

    public static string? RequestKey(JsonNode message) => RequestId(message)?.ToJsonString();

    public static bool TryGetCancelledRequest(JsonNode message, out string requestKey)
    {
        requestKey = "";
        if (message is not JsonObject notification
            || notification["method"] is not JsonValue methodValue
            || !methodValue.TryGetValue<string>(out var method)
            || method != "notifications/cancelled"
            || notification["params"]?["requestId"] is not { } requestId)
        {
            return false;
        }

        requestKey = requestId.ToJsonString();
        return true;
    }

    public static bool TryGetString(JsonObject? obj, string key, out string? value)
    {
        value = null;
        if (obj is null || obj[key] is not JsonValue jv)
            return false;
        return jv.TryGetValue(out value);
    }

    public static bool TryGetInt(JsonObject? obj, string key, out int value)
    {
        value = 0;
        if (obj is null || obj[key] is not JsonValue jv)
            return false;
        return jv.TryGetValue(out value);
    }
}
