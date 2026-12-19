using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.IO.Pipes;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekTools.Mcp;

public sealed class McpHostOptions
{
    /// <summary>MCP serverInfo.name, e.g. "myapp-debug".</summary>
    public required string ServerName { get; init; }

    /// <summary>MCP serverInfo.title.</summary>
    public required string ServerTitle { get; init; }

    /// <summary>Registers the built-in AOT-safe diagnostic tools (<c>describe</c>,
    /// <c>read_logs</c>). Set to false when you want to register every tool explicitly.</summary>
    public bool RegisterStandardTools { get; init; } = true;

    /// <summary>serverInfo.version, e.g. the build number.</summary>
    public Func<string> GetVersion { get; init; } = () => "0";

    /// <summary>Only when true does <see cref="McpHost.Start"/> listen (a debug-only
    /// surface gates this on Debug builds; a product surface leaves it true).</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>
    /// Named pipe to accept MCP sessions on. Preferred over HTTP: no port to allocate, so
    /// the name is stable across runs, and the ACL — not a URL token — limits access.
    /// Null disables the pipe transport.
    /// </summary>
    public string? PipeName { get; init; }

    /// <summary>Concurrent pipe sessions (one per connected client).</summary>
    public int MaxPipeSessions { get; init; } = NamedPipeServerStream.MaxAllowedServerInstances;

    /// <summary>First port to try for loopback HTTP; scans upward when taken.
    /// Defaults to 0 (disabled, pipe-only transport).</summary>
    public int DefaultPort { get; init; }

    /// <summary>How many consecutive ports to scan.</summary>
    public int PortScanCount { get; init; } = 100;

    /// <summary>Maximum allowed HTTP request body size in bytes (default 16 MB).</summary>
    public int MaxHttpBodyBytes { get; init; } = 16 * 1024 * 1024;

    /// <summary>Environment variable holding an explicit port override.</summary>
    public string? PortEnvironmentVariable { get; init; }

    /// <summary>Prefix for the cross-process port reservation mutex; defaults to
    /// "&lt;ServerName&gt;.DebugMcp.Port.".</summary>
    public string? PortMutexPrefix { get; init; }

    /// <summary>Marshals tool work onto the UI thread (with a timeout). Runs the
    /// function inline when unset.</summary>
    public Func<Func<object?>, Task<object?>>? UiInvoker { get; init; }

    /// <summary>Body text of the standard "describe" tool, built on the UI thread.</summary>
    public Func<string>? Describe { get; init; }

    /// <summary>Overrides the tools/list response, e.g. with a contract shared
    /// with an external stdio bridge. Defaults to a schema-less list built from
    /// the registered tool names.</summary>
    public Func<JsonArray>? ToolListProvider { get; init; }

    /// <summary>Called with the endpoint URL after the listener starts and with
    /// "" after it stops — write/remove discovery info here.</summary>
    public Action<string>? UrlChanged { get; init; }
}

/// <summary>
/// In-process MCP (Model Context Protocol) server supporting named pipes (default)
/// and optional loopback HTTP.
/// </summary>
public sealed class McpHost
{
    public const string SupportedProtocolVersion = McpProtocol.SupportedProtocolVersion;
    public static readonly string[] KnownProtocolVersions = McpProtocol.KnownProtocolVersions;

    private static readonly ILogger Log = LogManager.CreateLogger(nameof(McpHost));
    private static readonly JsonSerializerOptions PrettyOptions = new() { WriteIndented = true };

    private readonly McpHostOptions _options;
    private readonly ConcurrentDictionary<string, Func<JsonObject, CancellationToken, Task<JsonObject>>> _tools = new(StringComparer.Ordinal);
    private HttpListener? _listener;
    private Mutex? _portReservation;
    private McpPipeServer? _pipeServer;

    /// <summary>Endpoint URL while listening, "" otherwise.</summary>
    public string Url { get; private set; } = "";

    /// <summary>Named pipe accepting sessions, "" when the pipe transport is off.</summary>
    public string PipeName { get; private set; } = "";

    public McpHost(McpHostOptions options)
    {
        _options = options;
        if (_options.RegisterStandardTools)
        {
            AddTool("describe", DescribeAsync);
            AddTool("read_logs", args => Task.FromResult(ReadLogs(args)));
        }
    }

    /// <summary>
    /// Opt-in reflection-based object-graph tools (<c>get_value</c>, <c>set_value</c>,
    /// <c>invoke</c>, <c>list_members</c>). Not compatible with Native AOT.
    /// </summary>
    [RequiresUnreferencedCode("ObjectGraph tools inspect arbitrary runtime types via reflection.")]
    [RequiresDynamicCode("ObjectGraph tools dynamically convert JSON arguments and invoke members.")]
    public void RegisterObjectGraphTools(ObjectGraph graph)
    {
        AddTool("get_value", args => GetValueAsync(graph, args));
        AddTool("set_value", args => SetValueAsync(graph, args));
        AddTool("invoke", args => InvokeAsync(graph, args));
        AddTool("list_members", args => ListMembersAsync(graph, args));
    }

    /// <summary>Registers (or replaces) a tool handler.</summary>
    public void AddTool(string name, Func<JsonObject, Task<JsonObject>> handler) =>
        _tools[name] = (args, _) => handler(args);

    /// <summary>Registers a tool handler that can observe JSON-RPC cancellation.</summary>
    public void AddTool(string name, Func<JsonObject, CancellationToken, Task<JsonObject>> handler) =>
        _tools[name] = handler;

    public void Start()
    {
        if (!_options.Enabled)
            return;

        StartPipe();

        if (_options.DefaultPort <= 0 || _listener != null)
            return;

        var envPort = 0;
        var hasExplicitPort = _options.PortEnvironmentVariable is { } variable
            && int.TryParse(Environment.GetEnvironmentVariable(variable), out envPort)
            && envPort > 0;
        var ports = hasExplicitPort ? [envPort] : Enumerable.Range(_options.DefaultPort, _options.PortScanCount);
        var mutexPrefix = _options.PortMutexPrefix ?? $"{_options.ServerName}.DebugMcp.Port.";

        Exception? lastError = null;
        foreach (var port in ports)
        {
            var reservation = new Mutex(
                initiallyOwned: true,
                mutexPrefix + port,
                out var portAvailable);
            if (!portAvailable)
            {
                reservation.Dispose();
                continue;
            }

            var started = false;
            foreach (var host in new[] { "localhost", "127.0.0.1" })
            {
                var listener = new HttpListener();
                listener.Prefixes.Add($"http://{host}:{port}/");
                try
                {
                    listener.Start();
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    listener.Close();
                    continue;
                }

                _listener = listener;
                _portReservation = reservation;
                started = true;
                Url = $"http://{host}:{port}/mcp";
                _options.UrlChanged?.Invoke(Url);
                _ = Task.Run(() => ListenLoopAsync(listener));
                Log.ZLogInformation($"{_options.ServerName} listening on {Url}");
                return;
            }

            if (!started)
            {
                try { reservation.ReleaseMutex(); }
                catch (ApplicationException) { }
                finally { reservation.Dispose(); }
            }
        }

        if (hasExplicitPort)
            Log.ZLogError(lastError, $"{_options.ServerName} could not start on explicit port {envPort}");
        else
            Log.ZLogError(lastError, $"{_options.ServerName} could not start on ports {_options.DefaultPort}-{_options.DefaultPort + _options.PortScanCount - 1}");
    }

    private void StartPipe()
    {
        if (_pipeServer is not null || _options.PipeName is not { Length: > 0 } name)
            return;

        var server = new McpPipeServer(
            name,
            _options.MaxPipeSessions,
            DispatchAsync);
        _pipeServer = server;
        PipeName = name;
        server.Start();
    }

    public void Stop()
    {
        var pipeServer = Interlocked.Exchange(ref _pipeServer, null);
        PipeName = "";
        pipeServer?.Stop();

        var listener = Interlocked.Exchange(ref _listener, null);
        try
        {
            listener?.Stop();
            listener?.Close();
        }
        catch
        {
            // Shutting down; nothing useful to do.
        }

        var reservation = Interlocked.Exchange(ref _portReservation, null);
        if (reservation is not null)
        {
            try
            {
                reservation.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // Stop() called on a different thread than Start().
            }
            finally
            {
                reservation.Dispose();
            }
        }

        Url = "";
        _options.UrlChanged?.Invoke("");
    }

    /// <summary>Marshals a function through the configured UI invoker.</summary>
    public async Task<T> OnUiAsync<T>(Func<T> func)
    {
        if (_options.UiInvoker is not { } invoker)
            return func();

        var result = await invoker(() => func()).ConfigureAwait(false);
        return (T)result!;
    }

    public static JsonObject ToolText(string text, bool isError = false) =>
        McpProtocol.ToolText(text, isError);

    public static JsonObject InitializeResult(string name, string title, string version, string? requestedVersion) =>
        McpProtocol.InitializeResult(name, title, version, requestedVersion);

    #region HTTP + JSON-RPC

    private async Task ListenLoopAsync(HttpListener listener)
    {
        while (listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (HttpListenerException)
            {
                if (!listener.IsListening)
                    break;
                continue;
            }

            _ = Task.Run(() => HandleContextAsync(context));
        }
    }

    private async Task HandleContextAsync(HttpListenerContext context)
    {
        var response = context.Response;
        try
        {
            var request = context.Request;

            var origin = request.Headers["Origin"];
            if (origin != null && !IsLoopbackOrigin(origin))
            {
                response.StatusCode = 403;
                return;
            }

            if (request.Url?.AbsolutePath is not ("/mcp" or "/"))
            {
                response.StatusCode = 404;
                return;
            }

            if (!string.Equals(request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
            {
                response.StatusCode = 405;
                response.AddHeader("Allow", "POST");
                return;
            }

            var maxBytes = Math.Max(1024, _options.MaxHttpBodyBytes);
            if (request.ContentLength64 > maxBytes)
            {
                response.StatusCode = 413;
                return;
            }

            var body = await ReadBodyLimitedAsync(request.InputStream, maxBytes).ConfigureAwait(false);
            if (body is null)
            {
                response.StatusCode = 413;
                return;
            }

            JsonNode? responseNode;
            try
            {
                var message = JsonNode.Parse(body);
                responseNode = message is null
                    ? McpProtocol.RpcError(null, -32600, "Invalid request")
                    : await DispatchAsync(message, CancellationToken.None).ConfigureAwait(false);
            }
            catch (JsonException ex)
            {
                responseNode = McpProtocol.RpcError(null, -32700, $"Parse error: {ex.Message}");
            }

            if (responseNode == null)
            {
                response.StatusCode = 202;
                return;
            }

            var bytes = Encoding.UTF8.GetBytes(responseNode.ToJsonString());
            response.StatusCode = 200;
            response.ContentType = "application/json";
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.ZLogError(ex, $"{_options.ServerName} request failed");
            try
            {
                response.StatusCode = 500;
            }
            catch
            {
                // Response already started; nothing to do.
            }
        }
        finally
        {
            try
            {
                response.Close();
            }
            catch
            {
                // Client may have disconnected.
            }
        }
    }

    private static async Task<string?> ReadBodyLimitedAsync(Stream stream, int maxBytes)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[Math.Min(16384, maxBytes)];
        var total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer).ConfigureAwait(false);
            if (read == 0)
                break;
            total += read;
            if (total > maxBytes)
                return null;
            ms.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static bool IsLoopbackOrigin(string origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri))
            return false;
        return uri.IsLoopback;
    }

    private Task<JsonNode?> DispatchAsync(JsonNode message, CancellationToken cancellationToken) => message switch
    {
        JsonObject single => HandleMessageAsync(single, cancellationToken),
        JsonArray batch => HandleBatchAsync(batch, cancellationToken),
        _ => Task.FromResult<JsonNode?>(McpProtocol.RpcError(null, -32600, "Invalid request")),
    };

    private async Task<JsonNode?> HandleBatchAsync(JsonArray batch, CancellationToken cancellationToken)
    {
        if (batch.Count == 0)
            return McpProtocol.RpcError(null, -32600, "Invalid request");

        var results = new JsonArray();
        foreach (var item in batch)
        {
            if (item is not JsonObject message)
            {
                results.Add((JsonNode)McpProtocol.RpcError(null, -32600, "Invalid request"));
                continue;
            }
            if (await HandleMessageAsync(message, cancellationToken).ConfigureAwait(false) is { } result)
                results.Add(result);
        }

        return results.Count > 0 ? results : null;
    }

    private async Task<JsonNode?> HandleMessageAsync(JsonObject message, CancellationToken cancellationToken)
    {
        var id = message["id"]?.DeepClone();
        var isRequest = id != null;
        if (!McpProtocol.TryGetString(message, "method", out var method) || string.IsNullOrEmpty(method))
            return isRequest ? McpProtocol.RpcError(id, -32600, "Invalid request") : null;

        try
        {
            switch (method)
            {
                case "initialize":
                    McpProtocol.TryGetString(message["params"] as JsonObject, "protocolVersion", out var requested);
                    return McpProtocol.RpcResult(id, InitializeResult(
                        _options.ServerName, _options.ServerTitle, _options.GetVersion(), requested));
                case "ping":
                    return McpProtocol.RpcResult(id, new JsonObject());
                case "tools/list":
                    return McpProtocol.RpcResult(id, new JsonObject { ["tools"] = BuildToolList() });
                case "tools/call":
                    return McpProtocol.RpcResult(id, await HandleToolCallAsync(
                        message["params"] as JsonObject,
                        cancellationToken).ConfigureAwait(false));
                default:
                    if (method.StartsWith("notifications/", StringComparison.Ordinal))
                        return null;
                    return isRequest ? McpProtocol.RpcError(id, -32601, $"Method not found: {method}") : null;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return isRequest ? McpProtocol.RpcError(id, -32800, "Request cancelled") : null;
        }
        catch (Exception ex)
        {
            Log.ZLogError(ex, $"{_options.ServerName} method {method} failed");
            return isRequest ? McpProtocol.RpcError(id, -32603, ex.Message) : null;
        }
    }

    private JsonArray BuildToolList()
    {
        if (_options.ToolListProvider is { } provider)
            return provider();

        var tools = new JsonArray();
        foreach (var name in _tools.Keys)
        {
            tools.Add((JsonNode)new JsonObject
            {
                ["name"] = name,
                ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
            });
        }

        return tools;
    }

    private async Task<JsonObject> HandleToolCallAsync(
        JsonObject? parameters,
        CancellationToken cancellationToken)
    {
        if (!McpProtocol.TryGetString(parameters, "name", out var name) || string.IsNullOrEmpty(name))
            throw new InvalidOperationException("tools/call requires params.name");

        var args = parameters!["arguments"] as JsonObject ?? [];

        try
        {
            if (!_tools.TryGetValue(name, out var handler))
                throw new InvalidOperationException($"Unknown tool: {name}");
            return await handler(args, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var error = ex is TimeoutException
                ? "Timed out waiting for the UI thread; the app may be blocked or showing a nested dialog."
                : ex.ToString();
            return ToolText(Truncate(error, 4000), isError: true);
        }
    }

    #endregion

    #region Standard tools

    private async Task<JsonObject> DescribeAsync(JsonObject args)
    {
        if (_options.Describe is not { } describe)
            return ToolText($"{_options.ServerTitle} at {Url} (version {_options.GetVersion()}).");

        return ToolText(await OnUiAsync(describe).ConfigureAwait(false));
    }

    [RequiresUnreferencedCode("ObjectGraph inspects arbitrary runtime types via reflection.")]
    [RequiresDynamicCode("ObjectGraph dynamically formats runtime values.")]
    private async Task<JsonObject> GetValueAsync(ObjectGraph graph, JsonObject args)
    {
        var path = RequiredString(args, "path");
        var depth = Math.Clamp(McpProtocol.TryGetInt(args, "depth", out var d) ? d : 1, 0, 5);

        var node = await OnUiAsync(() => ObjectGraph.FormatValue(graph.Resolve(path), depth)).ConfigureAwait(false);
        return ToolText(node?.ToJsonString(PrettyOptions) ?? "null");
    }

    [RequiresUnreferencedCode("ObjectGraph inspects arbitrary runtime types via reflection.")]
    [RequiresDynamicCode("ObjectGraph dynamically converts JSON values.")]
    private async Task<JsonObject> SetValueAsync(ObjectGraph graph, JsonObject args)
    {
        var path = RequiredString(args, "path");
        var valueNode = args["value"];

        await OnUiAsync<object?>(() =>
        {
            graph.SetValue(path, valueNode);
            return null;
        }).ConfigureAwait(false);

        return ToolText($"Set {path}.");
    }

    [RequiresUnreferencedCode("ObjectGraph inspects arbitrary runtime types via reflection.")]
    [RequiresDynamicCode("ObjectGraph dynamically invokes members and converts JSON arguments.")]
    private async Task<JsonObject> InvokeAsync(ObjectGraph graph, JsonObject args)
    {
        var path = RequiredString(args, "path");
        var callArgs = args["args"] as JsonArray ?? [];
        var depth = Math.Clamp(McpProtocol.TryGetInt(args, "depth", out var d) ? d : 1, 0, 5);

        var result = await OnUiAsync(() => graph.InvokeMember(path, callArgs)).ConfigureAwait(false);

        if (result is Task task)
        {
            await task.WaitAsync(TimeSpan.FromSeconds(60)).ConfigureAwait(false);
            var taskType = task.GetType();
            result = taskType.IsGenericType && taskType.GetGenericArguments()[0].Name != "VoidTaskResult"
                ? taskType.GetProperty("Result")?.GetValue(task)
                : "Task completed.";
        }

        var node = await OnUiAsync(() => ObjectGraph.FormatValue(result, depth)).ConfigureAwait(false);
        return ToolText(node?.ToJsonString(PrettyOptions) ?? "null");
    }

    [RequiresUnreferencedCode("ObjectGraph inspects arbitrary runtime types via reflection.")]
    [RequiresDynamicCode("ObjectGraph inspects arbitrary runtime types via reflection.")]
    private async Task<JsonObject> ListMembersAsync(ObjectGraph graph, JsonObject args)
    {
        var path = RequiredString(args, "path");
        return ToolText(await OnUiAsync(() => graph.ListMembers(path)).ConfigureAwait(false));
    }

    public static JsonObject ReadLogs(JsonObject args)
    {
        var lineCount = Math.Clamp(McpProtocol.TryGetInt(args, "lines", out var l) ? l : 200, 1, 2000);
        McpProtocol.TryGetString(args, "filter", out var filter);

        var path = LogManager.CurrentRollingLogFile;
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            path = LogManager.CurrentLogFile;
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            throw new InvalidOperationException("No log file found.");

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        const int tailBytes = 1024 * 1024;
        var truncated = stream.Length > tailBytes;
        if (truncated)
            stream.Seek(-tailBytes, SeekOrigin.End);

        using var reader = new StreamReader(stream, Encoding.UTF8);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line)
            lines.Add(line);
        if (truncated && lines.Count > 0)
            lines.RemoveAt(0);

        IEnumerable<string> selected = lines;
        if (!string.IsNullOrEmpty(filter))
            selected = selected.Where(l => l.Contains(filter, StringComparison.OrdinalIgnoreCase));

        var result = selected.TakeLast(lineCount).ToList();
        return ToolText(result.Count == 0 ? "(no matching log lines)" : string.Join('\n', result));
    }

    public static string RequiredString(JsonObject args, string name) =>
        McpProtocol.TryGetString(args, name, out var value) && value is not null
            ? value
            : throw new InvalidOperationException($"Missing required argument '{name}'.");

    public static string Truncate(string text, int maxLength) =>
        text.Length <= maxLength ? text : text[..maxLength] + "…";

    #endregion
}
