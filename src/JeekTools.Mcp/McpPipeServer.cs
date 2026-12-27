using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekTools.Mcp;

/// <summary>
/// Accepts MCP sessions over a Windows named pipe (one JSON-RPC message per line).
/// </summary>
internal sealed class McpPipeServer(
    string pipeName,
    int maxSessions,
    Func<JsonNode, CancellationToken, Task<JsonNode?>> dispatch)
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(McpPipeServer));

    private CancellationTokenSource? _cancellation;

    public string PipeName { get; } = pipeName;

    public void Start()
    {
        if (_cancellation is not null)
            return;

        var cancellation = new CancellationTokenSource();
        if (Interlocked.CompareExchange(ref _cancellation, cancellation, null) is not null)
        {
            cancellation.Dispose();
            return;
        }

        NamedPipeServerStream? initialPipe = null;
        try
        {
            initialPipe = CreateServerStream();
        }
        catch (Exception ex)
        {
            Log.ZLogWarning($"Could not create initial pipe instance for {PipeName}: {ex.Message}");
        }

        _ = Task.Run(() => AcceptLoopAsync(initialPipe, cancellation.Token));
        Log.ZLogInformation($"MCP pipe server listening on \\\\.\\pipe\\{PipeName}");
    }

    public void Stop()
    {
        var cancellation = Interlocked.Exchange(ref _cancellation, null);
        if (cancellation is null)
            return;

        try
        {
            cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already torn down.
        }
        finally
        {
            cancellation.Dispose();
        }
    }

    private async Task AcceptLoopAsync(NamedPipeServerStream? initialPipe, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            if (initialPipe is not null)
            {
                pipe = initialPipe;
                initialPipe = null;
            }
            else
            {
                try
                {
                    pipe = CreateServerStream();
                }
                catch (Exception ex)
                {
                    Log.ZLogWarning($"Could not create a pipe instance for {PipeName}: {ex.Message}");
                    try { await Task.Delay(1000, token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                    continue;
                }
            }

            try
            {
                await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                break;
            }
            catch (Exception ex)
            {
                Log.ZLogWarning($"Pipe {PipeName} failed to accept a client: {ex.Message}");
                await pipe.DisposeAsync().ConfigureAwait(false);
                continue;
            }

            _ = Task.Run(() => ServeAsync(pipe, token), CancellationToken.None);
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken token)
    {
        CancellationTokenSource? session = null;
        try
        {
            session = CancellationTokenSource.CreateLinkedTokenSource(token);
        }
        catch (ObjectDisposedException)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            return;
        }

        using var sessionScope = session;
        var sessionToken = session.Token;
        var requests = new ConcurrentDictionary<string, CancellationTokenSource>(StringComparer.Ordinal);
        var tasks = new ConcurrentDictionary<int, Task>();
        var writeGate = new SemaphoreSlim(1, 1);
        var sessionEnded = 0;
        var taskId = 0;
        StreamWriter? writer = null;

        async Task WriteAsync(JsonNode response)
        {
            if (Volatile.Read(ref sessionEnded) != 0 || sessionToken.IsCancellationRequested)
                return;

            var entered = false;
            try
            {
                await writeGate.WaitAsync(sessionToken).ConfigureAwait(false);
                entered = true;
                var currentWriter = writer;
                if (currentWriter is null || Volatile.Read(ref sessionEnded) != 0 || sessionToken.IsCancellationRequested)
                    return;

                await currentWriter.WriteLineAsync(
                    response.ToJsonString().AsMemory(),
                    sessionToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (sessionToken.IsCancellationRequested)
            {
                // Session ended while waiting or writing.
            }
            catch (Exception ex) when (Volatile.Read(ref sessionEnded) != 0
                                       || ex is ObjectDisposedException or IOException)
            {
                // Pipe closed or torn down concurrently.
            }
            finally
            {
                if (entered)
                {
                    try { writeGate.Release(); }
                    catch (ObjectDisposedException) { /* torn down */ }
                }
            }
        }

        async Task ProcessAsync(JsonNode message, string? requestKey)
        {
            CancellationTokenSource? request = null;
            var registered = false;

            void ReleaseRequest()
            {
                if (registered && requestKey is not null && request is not null)
                {
                    registered = false;
                    requests.TryRemove(new KeyValuePair<string, CancellationTokenSource>(requestKey, request));
                }
            }

            try
            {
                if (Volatile.Read(ref sessionEnded) != 0 || sessionToken.IsCancellationRequested)
                    return;

                request = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
                if (requestKey is not null)
                {
                    if (!requests.TryAdd(requestKey, request))
                        throw new InvalidOperationException($"A request with id {requestKey} is already running.");
                    registered = true;
                }

                var response = await dispatch(message, request.Token).ConfigureAwait(false);
                ReleaseRequest();
                if (response is not null)
                    await WriteAsync(response).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (sessionToken.IsCancellationRequested)
            {
                // Session ended; there is nowhere left to send a response.
            }
            catch (Exception ex)
            {
                ReleaseRequest();
                if (Volatile.Read(ref sessionEnded) != 0 || sessionToken.IsCancellationRequested)
                    return;

                var response = McpProtocol.RpcError(McpProtocol.RequestId(message)?.DeepClone(), -32603, ex.Message);
                try { await WriteAsync(response).ConfigureAwait(false); }
                catch (OperationCanceledException) { /* session ended */ }
            }
            finally
            {
                ReleaseRequest();
                request?.Dispose();
            }
        }

        StreamReader? reader = null;
        StreamWriter? sessionWriter = null;
        try
        {
            reader = new StreamReader(pipe, McpProtocol.Utf8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            sessionWriter = new StreamWriter(pipe, McpProtocol.Utf8, leaveOpen: true) { AutoFlush = true };
            writer = sessionWriter;

            while (!sessionToken.IsCancellationRequested
                   && await reader.ReadLineAsync(sessionToken).ConfigureAwait(false) is { } line)
            {
                if (line.Length == 0)
                    continue;

                JsonNode message;
                try
                {
                    message = JsonNode.Parse(line)
                              ?? throw new InvalidDataException("Empty JSON-RPC message.");
                }
                catch (Exception ex)
                {
                    await WriteAsync(McpProtocol.RpcError(null, -32700, $"Parse error: {ex.Message}")).ConfigureAwait(false);
                    continue;
                }

                if (McpProtocol.TryGetCancelledRequest(message, out var cancelled))
                {
                    if (requests.TryGetValue(cancelled, out var request))
                        try { request.Cancel(); } catch (ObjectDisposedException) { /* completed concurrently */ }
                    continue;
                }

                var key = McpProtocol.RequestKey(message);
                var id = Interlocked.Increment(ref taskId);
                var task = ProcessAsync(message, key);
                tasks[id] = task;
                _ = task.ContinueWith(
                    _ => tasks.TryRemove(id, out var _),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }

            Interlocked.Exchange(ref sessionEnded, 1);
            session.Cancel();
        }
        catch (IOException)
        {
            // Client disconnected mid-session; normal.
        }
        catch (OperationCanceledException)
        {
            // Server stopping.
        }
        catch (Exception ex)
        {
            Log.ZLogWarning($"MCP pipe session on {PipeName} ended with an error: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref sessionEnded, 1);
            try { session.Cancel(); } catch (ObjectDisposedException) { /* already ending */ }
            foreach (var request in requests.Values)
                try { request.Cancel(); } catch (ObjectDisposedException) { /* completed concurrently */ }

            var allTasksCompleted = false;
            try
            {
                await Task.WhenAll(tasks.Values).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                allTasksCompleted = true;
            }
            catch
            {
                // A handler may not observe cancellation; the closed pipe still releases the slot.
            }

            var gateAcquired = false;
            try
            {
                gateAcquired = await writeGate.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                writer = null;
            }
            catch
            {
                writer = null;
            }
            finally
            {
                if (gateAcquired)
                    writeGate.Release();
            }

            if (sessionWriter is not null)
            {
                try { await sessionWriter.DisposeAsync().ConfigureAwait(false); }
                catch { /* pipe may already be broken */ }
            }

            reader?.Dispose();

            try
            {
                if (pipe.IsConnected)
                    pipe.Disconnect();
            }
            catch (Exception)
            {
                // Already gone.
            }

            await pipe.DisposeAsync().ConfigureAwait(false);

            if (allTasksCompleted)
                writeGate.Dispose();
        }
    }

    private NamedPipeServerStream CreateServerStream()
    {
        var security = new PipeSecurity();
        using (var identity = WindowsIdentity.GetCurrent())
        {
            if (identity.User is { } user)
            {
                security.AddAccessRule(new PipeAccessRule(
                    user, PipeAccessRights.FullControl, AccessControlType.Allow));
            }
        }

        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

        return NamedPipeServerStreamAcl.Create(
            PipeName,
            PipeDirection.InOut,
            maxSessions == NamedPipeServerStream.MaxAllowedServerInstances
                ? maxSessions
                : Math.Clamp(maxSessions, 1, 254),
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.WriteThrough,
            inBufferSize: 0,
            outBufferSize: 0,
            security);
    }
}
