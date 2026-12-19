using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace JeekTools.Mcp;

public static class McpStdioAdapter
{
    public static async Task RunAsync(McpAdapterOptions options)
    {
        using var stdin = new StreamReader(Console.OpenStandardInput(), McpProtocol.Utf8);
        var stdout = new StreamWriter(Console.OpenStandardOutput(), McpProtocol.Utf8) { AutoFlush = true };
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
                await stdout.WriteLineAsync(line.AsMemory(), stopping).ConfigureAwait(false);
            }
            finally
            {
                stdoutGate.Release();
            }
        }

        using var connection = new PipeConnection(options, WriteStdoutAsync, stopping);

        string? clientToolsJson = null;
        var clientToolsGate = new Lock();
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
                    task = WriteStdoutAsync(McpProtocol.RpcError(null, -32700, $"Parse error: {ex.Message}").ToJsonString());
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
                await Task.WhenAll(inFlight.Values).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (Exception ex) when (stopping.IsCancellationRequested
                && ex is OperationCanceledException or IOException or ObjectDisposedException or TimeoutException)
            {
                // Closing stdin/stdout ends the MCP session.
            }
        }

        async Task HandleAsync(JsonNode message)
        {
            if (message is not JsonObject envelope)
            {
                var error = message is JsonArray
                    ? "Invalid Request: JSON-RPC batch requests are not supported."
                    : "Invalid Request: expected a JSON-RPC object.";
                await WriteStdoutAsync(McpProtocol.RpcError(null, -32600, error).ToJsonString()).ConfigureAwait(false);
                return;
            }

            var id = envelope["id"]?.DeepClone();
            if (!McpProtocol.TryGetString(envelope, "method", out var method) || string.IsNullOrEmpty(method))
            {
                if (McpProtocol.ExpectsResponse(message))
                {
                    await WriteStdoutAsync(
                        McpProtocol.RpcError(id, -32600, "Invalid Request: 'method' must be a non-empty string.").ToJsonString())
                        .ConfigureAwait(false);
                }
                return;
            }

            var mayLaunch = options.AutoLaunch && method == "tools/call";
            if (method == "tools/call")
                options.ApplyDefaultArguments?.Invoke(envelope);

            string? response;
            try
            {
                response = await connection
                    .SendAsync(message, McpProtocol.ExpectsResponse(message), mayLaunch)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                McpProtocol.TryGetString(envelope["params"] as JsonObject, "protocolVersion", out var requestedVersion);
                var offline = OfflineResponse(method, id, requestedVersion, ex.Message);
                if (method == "tools/list")
                {
                    lock (clientToolsGate)
                        clientToolsJson = ToolsJson(offline);
                }
                if (McpProtocol.ExpectsResponse(message))
                    await WriteStdoutAsync(offline.ToJsonString()).ConfigureAwait(false);
                return;
            }

            if (response is not null)
            {
                try
                {
                    if (method == "initialize")
                        response = AdvertiseListChanged(response);
                    else if (method == "tools/list")
                    {
                        var parsed = JsonNode.Parse(response);
                        lock (clientToolsGate)
                            clientToolsJson = ToolsJson(parsed);
                    }
                }
                catch (JsonException)
                {
                    // Forward raw server reply if non-standard.
                }

                await WriteStdoutAsync(response).ConfigureAwait(false);
            }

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

        JsonNode OfflineResponse(string method, JsonNode? id, string? requestedVersion, string reason) => method switch
        {
            "initialize" => McpProtocol.RpcResult(
                id,
                McpProtocol.InitializeResult(
                    options.Identity.ServerName,
                    options.Identity.DisplayName,
                    "1",
                    requestedVersion,
                    listChanged: true)),
            "ping" => McpProtocol.RpcResult(id, new JsonObject()),
            "tools/list" => McpProtocol.RpcResult(id, new JsonObject
            {
                ["tools"] = options.ToolListProvider().DeepClone(),
            }),
            "tools/call" => McpProtocol.RpcResult(
                id,
                McpProtocol.ToolText(
                    $"{options.Identity.DisplayName} is not reachable on {options.DescribePipes()}. "
                    + $"Start the app and retry. Details: {reason}",
                    isError: true)),
            _ => McpProtocol.RpcError(id, -32601, $"Method not available while {options.Identity.DisplayName} is closed: {method}"),
        };
    }
}
