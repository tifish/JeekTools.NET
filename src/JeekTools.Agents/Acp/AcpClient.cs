using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace JeekTools.Agents.Acp;

/// <summary>
/// AOT-safe bidirectional JSON-RPC 2.0 client for the Agent Client Protocol (ACP).
/// </summary>
public sealed class AcpClient : IAsyncDisposable
{
    private readonly IAcpTransport _transport;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> _pending = new();
    private long _nextId;
    private int _disposed;

    public event Action<string, JsonObject?>? NotificationReceived;
    public event Action<int>? Exited;
    public Func<string, JsonObject?, CancellationToken, Task<JsonNode?>>? RequestHandler { get; set; }

    public AcpClient(IAcpTransport transport)
    {
        _transport = transport;
        _transport.MessageReceived += OnMessageReceived;
        _transport.Exited += OnTransportExited;
    }

    public string GetRecentStderr(int maxChars = 1200) => _transport.GetRecentStderr(maxChars);

    public Task<JsonObject> InitializeAsync(
        string clientName,
        string clientVersion,
        bool supportFs = false,
        bool supportTerminal = false,
        CancellationToken cancellationToken = default)
    {
        var parameters = new JsonObject
        {
            ["protocolVersion"] = 1,
            ["clientCapabilities"] = new JsonObject
            {
                ["fs"] = new JsonObject
                {
                    ["readTextFile"] = supportFs,
                    ["writeTextFile"] = supportFs
                },
                ["terminal"] = supportTerminal
            },
            ["clientInfo"] = new JsonObject
            {
                ["name"] = clientName,
                ["version"] = clientVersion
            }
        };
        return SendRequestAsync("initialize", parameters, cancellationToken);
    }

    public Task<JsonObject> NewSessionAsync(
        string workingDirectory,
        IReadOnlyList<AcpMcpServer>? mcpServers = null,
        CancellationToken cancellationToken = default)
    {
        var parameters = new JsonObject
        {
            ["cwd"] = workingDirectory,
            ["mcpServers"] = BuildMcpServersArray(mcpServers)
        };
        return SendRequestAsync("session/new", parameters, cancellationToken);
    }

    public Task<JsonObject> LoadSessionAsync(
        string sessionId,
        string workingDirectory,
        IReadOnlyList<AcpMcpServer>? mcpServers = null,
        CancellationToken cancellationToken = default)
    {
        var parameters = new JsonObject
        {
            ["sessionId"] = sessionId,
            ["cwd"] = workingDirectory,
            ["mcpServers"] = BuildMcpServersArray(mcpServers)
        };
        return SendRequestAsync("session/load", parameters, cancellationToken);
    }

    public Task<JsonObject> PromptAsync(
        string sessionId,
        IReadOnlyList<AcpPromptContent> contents,
        CancellationToken cancellationToken = default)
    {
        var promptArray = new JsonArray();
        foreach (var item in contents)
        {
            if (string.Equals(item.Kind, "image", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrEmpty(item.ImageBase64))
            {
                promptArray.Add((JsonNode)new JsonObject
                {
                    ["type"] = "image",
                    ["data"] = item.ImageBase64,
                    ["mimeType"] = string.IsNullOrWhiteSpace(item.MimeType) ? "image/png" : item.MimeType
                });
            }
            else if (item.Text is not null)
            {
                promptArray.Add((JsonNode)new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = item.Text
                });
            }
        }

        var parameters = new JsonObject
        {
            ["sessionId"] = sessionId,
            ["prompt"] = promptArray
        };
        return SendRequestAsync("session/prompt", parameters, cancellationToken);
    }

    public Task CancelAsync(string sessionId, CancellationToken cancellationToken = default) =>
        SendNotificationAsync("session/cancel", new JsonObject { ["sessionId"] = sessionId }, cancellationToken);

    public Task<JsonObject> SetConfigOptionAsync(
        string sessionId,
        string configId,
        string value,
        CancellationToken cancellationToken = default)
    {
        var parameters = new JsonObject
        {
            ["sessionId"] = sessionId,
            ["configId"] = configId,
            ["value"] = value
        };
        return SendRequestAsync("session/set_config_option", parameters, cancellationToken);
    }

    public Task<JsonObject> SetModeAsync(
        string sessionId,
        string modeId,
        CancellationToken cancellationToken = default)
    {
        var parameters = new JsonObject
        {
            ["sessionId"] = sessionId,
            ["modeId"] = modeId
        };
        return SendRequestAsync("session/set_mode", parameters, cancellationToken);
    }

    public async Task<JsonObject> SendRequestAsync(
        string method,
        JsonObject? parameters,
        CancellationToken cancellationToken = default)
    {
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        using var reg = cancellationToken.Register(() =>
        {
            if (_pending.TryRemove(id, out var removed))
                removed.TrySetCanceled(cancellationToken);
        });

        var frame = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method
        };
        if (parameters is not null)
            frame["params"] = parameters;

        try
        {
            await _transport.SendAsync(frame, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (_pending.TryRemove(id, out var removed))
                removed.TrySetException(ex);
            throw;
        }

        var response = await tcs.Task.ConfigureAwait(false);
        if (response["error"] is JsonObject err)
        {
            var code = err["code"]?.GetValue<int>() ?? -32000;
            var msg = err["message"]?.GetValue<string>() ?? "ACP request failed.";
            throw new AcpProtocolException(code, msg);
        }

        return response["result"] as JsonObject ?? new JsonObject();
    }

    public Task SendNotificationAsync(
        string method,
        JsonObject? parameters,
        CancellationToken cancellationToken = default)
    {
        var frame = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method
        };
        if (parameters is not null)
            frame["params"] = parameters;
        return _transport.SendAsync(frame, cancellationToken);
    }

    private void OnMessageReceived(JsonObject message)
    {
        string? method = null;
        var hasMethod = message.TryGetPropertyValue("method", out var methodNode)
            && methodNode is JsonValue methodVal
            && methodVal.TryGetValue<string>(out method)
            && !string.IsNullOrEmpty(method);
        var hasId = message.TryGetPropertyValue("id", out var idNode) && idNode is not null;

        if (!hasMethod && hasId)
        {
            if (TryGetRequestId(idNode!, out var id) && _pending.TryRemove(id, out var tcs))
                tcs.TrySetResult(message);
            return;
        }

        if (hasMethod && !hasId)
        {
            NotificationReceived?.Invoke(method!, message["params"] as JsonObject);
            return;
        }

        if (hasMethod && hasId)
        {
            var idClone = idNode!.DeepClone();
            var paramsObj = message["params"] as JsonObject;
            _ = HandleIncomingRequestAsync(idClone, method!, paramsObj);
        }
    }

    private async Task HandleIncomingRequestAsync(JsonNode idNode, string method, JsonObject? parameters)
    {
        try
        {
            if (RequestHandler is null)
            {
                await SendErrorResponseAsync(idNode, -32601, $"Method not supported: {method}").ConfigureAwait(false);
                return;
            }

            var result = await RequestHandler(method, parameters, CancellationToken.None).ConfigureAwait(false);
            var reply = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = idNode,
                ["result"] = result ?? new JsonObject()
            };
            await _transport.SendAsync(reply).ConfigureAwait(false);
        }
        catch (AcpProtocolException ex)
        {
            await SendErrorResponseAsync(idNode, ex.Code, ex.Message).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await SendErrorResponseAsync(idNode, -32603, ex.Message).ConfigureAwait(false);
        }
    }

    private Task SendErrorResponseAsync(JsonNode idNode, int code, string message)
    {
        var reply = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = idNode,
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message
            }
        };
        return _transport.SendAsync(reply);
    }

    private void OnTransportExited(int exitCode)
    {
        FailAllPending(new IOException($"ACP process exited (code {exitCode})."));
        Exited?.Invoke(exitCode);
    }

    private void FailAllPending(Exception ex)
    {
        foreach (var (id, _) in _pending)
        {
            if (_pending.TryRemove(id, out var tcs))
                tcs.TrySetException(ex);
        }
    }

    private static bool TryGetRequestId(JsonNode node, out long id)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<long>(out id))
                return true;
            if (v.TryGetValue<int>(out var i))
            {
                id = i;
                return true;
            }
            if (v.TryGetValue<string>(out var s) && long.TryParse(s, out id))
                return true;
        }
        id = 0;
        return false;
    }

    private static JsonArray BuildMcpServersArray(IReadOnlyList<AcpMcpServer>? servers)
    {
        var array = new JsonArray();
        if (servers is null)
            return array;

        foreach (var server in servers)
        {
            var argsArray = new JsonArray();
            foreach (var arg in server.Args)
                argsArray.Add((JsonNode)JsonValue.Create(arg)!);

            var envArray = new JsonArray();
            if (server.Env is not null)
            {
                foreach (var (k, v) in server.Env)
                {
                    envArray.Add((JsonNode)new JsonObject
                    {
                        ["name"] = k,
                        ["value"] = v
                    });
                }
            }

            array.Add((JsonNode)new JsonObject
            {
                ["name"] = server.Name,
                ["command"] = server.Command,
                ["args"] = argsArray,
                ["env"] = envArray
            });
        }

        return array;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _transport.MessageReceived -= OnMessageReceived;
        _transport.Exited -= OnTransportExited;
        FailAllPending(new ObjectDisposedException(nameof(AcpClient)));
        await _transport.DisposeAsync().ConfigureAwait(false);
    }
}
