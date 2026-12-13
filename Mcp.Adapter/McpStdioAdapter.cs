using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace JeekTools.Mcp;

public static class McpStdioAdapter
{
    public static async Task RunAsync(McpAdapterOptions options)
    {
        using var stdin = new StreamReader(Console.OpenStandardInput(), AdapterText.Utf8);
        // Each reply is flushed. A redirected stdout write can remain blocked after the client closes stdin.
        // Let process exit close stdout without waiting for that write.
        var stdout = new StreamWriter(Console.OpenStandardOutput(), AdapterText.Utf8) { AutoFlush = true };
        await RunAsync(options, stdin, stdout).ConfigureAwait(false);
    }

    public static async Task RunAsync(McpAdapterOptions options, TextReader stdin, TextWriter stdout)
    {
        using var stdoutGate = new SemaphoreSlim(1, 1);
        using var shutdown = new CancellationTokenSource();
        var stopping = shutdown.Token;

        async Task WriteStdoutAsync(string line)
        {
            await stdoutGate.WaitAsync(stopping).ConfigureAwait(false);
            try
            {
                await stdout.WriteLineAsync(line.AsMemory(), stopping).WaitAsync(stopping).ConfigureAwait(false);
            }
            finally
            {
                stdoutGate.Release();
            }
        }

        using var connection = new PipeConnection(options, WriteStdoutAsync, stopping);

        // The tool list the client last received, serialized, or null before it asked. Used to tell
        // the client when the app it reaches now offers a different list than the one it cached —
        // after the app starts, restarts, or is rebuilt with new tools.
        string? clientToolsJson = null;
        var clientToolsGate = new object();
        var inFlight = new ConcurrentDictionary<int, Task>();
        var nextTaskId = 0;

        try
        {
            while (await stdin.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                Task task;
                try
                {
                    if (JsonNode.Parse(line) is not { } message)
                        continue;
                    task = HandleAsync(message);
                }
                catch (JsonException ex)
                {
                    task = WriteStdoutAsync(AdapterText.RpcError(null, -32700, $"Parse error: {ex.Message}").ToJsonString());
                }

                var taskId = ++nextTaskId;
                inFlight[taskId] = task;
                _ = task.ContinueWith(completed =>
                {
                    _ = completed.Exception;
                    inFlight.TryRemove(taskId, out _);
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        finally
        {
            shutdown.Cancel();
            try
            {
                await Task.WhenAll(inFlight.Values).ConfigureAwait(false);
            }
            catch (Exception ex) when (stopping.IsCancellationRequested
                && ex is OperationCanceledException or IOException or ObjectDisposedException)
            {
                // Closing stdin/stdout ends the MCP session, including requests still waiting for the app.
            }
        }

        async Task HandleAsync(JsonNode message)
        {
            if (message is not JsonObject envelope)
            {
                var error = message is JsonArray
                    ? "Invalid Request: JSON-RPC batch requests are not supported."
                    : "Invalid Request: expected a JSON-RPC object.";
                await WriteStdoutAsync(AdapterText.RpcError(null, -32600, error).ToJsonString()).ConfigureAwait(false);
                return;
            }

            var id = envelope["id"]?.DeepClone();
            if (envelope["method"] is not JsonValue methodValue || !methodValue.TryGetValue<string>(out var method) || string.IsNullOrEmpty(method))
            {
                if (AdapterText.ExpectsResponse(message))
                {
                    await WriteStdoutAsync(
                        AdapterText.RpcError(id, -32600, "Invalid Request: 'method' must be a non-empty string.").ToJsonString())
                        .ConfigureAwait(false);
                }
                return;
            }

            // Only a real tool call is worth starting the GUI for: MCP clients open stdio servers
            // when a session begins, and popping a window on every session start would be rude.
            var mayLaunch = options.AutoLaunch && method == "tools/call";
            if (method == "tools/call")
                options.ApplyDefaultArguments?.Invoke(envelope);

            string? response;
            try
            {
                response = await connection
                    .SendAsync(message, AdapterText.ExpectsResponse(message), mayLaunch)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                var offline = OfflineResponse(method, id, ex.Message);
                if (method == "tools/list")
                {
                    lock (clientToolsGate)
                        clientToolsJson = ToolsJson(offline);
                }
                if (AdapterText.ExpectsResponse(message))
                    await WriteStdoutAsync(offline.ToJsonString()).ConfigureAwait(false);
                return;
            }

            if (response is not null)
            {
                if (method == "initialize")
                    response = AdvertiseListChanged(response);
                else if (method == "tools/list")
                {
                    lock (clientToolsGate)
                        clientToolsJson = ToolsJson(JsonNode.Parse(response));
                }
                await WriteStdoutAsync(response).ConfigureAwait(false);
            }

            // A fresh pipe means a different app process than the one the client's tool list came
            // from (it just started, or restarted). Compare, and ask the client to re-list if the
            // tools differ — without this the client keeps the list from session start forever.
            if (connection.TakeFreshConnection() && method != "tools/list")
            {
                lock (clientToolsGate)
                {
                    if (clientToolsJson is null)
                        return;
                }
                await NotifyIfToolsChangedAsync().ConfigureAwait(false);
            }
        }

        async Task NotifyIfToolsChangedAsync()
        {
            string? current;
            try
            {
                var reply = await connection.SendAsync(
                    new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = "mcp-adapter-tools-refresh-" + Guid.NewGuid().ToString("N"),
                        ["method"] = "tools/list",
                    },
                    expectsResponse: true,
                    mayLaunch: false).ConfigureAwait(false);
                current = reply is null ? null : ToolsJson(JsonNode.Parse(reply));
            }
            catch
            {
                return;
            }

            lock (clientToolsGate)
            {
                if (current is null || current == clientToolsJson)
                    return;

                clientToolsJson = current;
            }
            await WriteStdoutAsync(
                new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/tools/list_changed" }.ToJsonString())
                .ConfigureAwait(false);
        }

        static string? ToolsJson(JsonNode? reply) => reply?["result"]?["tools"]?.ToJsonString();

        // The adapter can tell the client when the tool list changes, so say so in the handshake.
        static string AdvertiseListChanged(string response)
        {
            if (JsonNode.Parse(response) is not JsonObject reply || reply["result"] is not JsonObject result)
                return response;
            if (result["capabilities"] is not JsonObject capabilities)
                result["capabilities"] = capabilities = new JsonObject();
            if (capabilities["tools"] is not JsonObject tools)
                capabilities["tools"] = tools = new JsonObject();
            tools["listChanged"] = true;
            return reply.ToJsonString();
        }

        // The app is unreachable. Keep the session usable instead of failing the handshake: the
        // client stays connected, and only real tool calls report why nothing happened. The tool list
        // comes from the same contract the app serves. An empty list would leave the agent with nothing to call, and since only a tools/call starts
        // the app, the product surface could then never come up at all.
        JsonNode OfflineResponse(string? method, JsonNode? id, string reason) => method switch
        {
            "initialize" => AdapterText.RpcResult(id, new JsonObject
            {
                ["protocolVersion"] = "2025-06-18",
                ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = true } },
                ["serverInfo"] = new JsonObject
                {
                    ["name"] = options.Identity.ServerName,
                    ["title"] = options.Identity.DisplayName,
                    ["version"] = "1",
                },
            }),
            "ping" => AdapterText.RpcResult(id, new JsonObject()),
            "tools/list" => AdapterText.RpcResult(id, new JsonObject
            {
                ["tools"] = options.ToolListProvider().DeepClone(),
            }),
            "tools/call" => AdapterText.RpcResult(id, new JsonObject
            {
                ["content"] = new JsonArray(new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = $"{options.Identity.DisplayName} is not reachable on {options.DescribePipes()}. "
                               + $"Start the app and retry. Details: {reason}",
                }),
                ["isError"] = true,
            }),
            _ => AdapterText.RpcError(id, -32601, $"Method not available while {options.Identity.DisplayName} is closed: {method}"),
        };
    }
}

/// <summary>JSON-RPC helpers and the encoding shared by both ends of the adapter.</summary>
internal static class AdapterText
{
    internal static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    internal static bool ExpectsResponse(JsonNode message) => message switch
    {
        JsonObject single => single["id"] is not null,
        JsonArray batch => batch.Any(item => item is JsonObject entry && entry["id"] is not null),
        _ => true,
    };

    internal static JsonObject RpcResult(JsonNode? id, JsonNode result) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };

    internal static JsonObject RpcError(JsonNode? id, int code, string message) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };
}
