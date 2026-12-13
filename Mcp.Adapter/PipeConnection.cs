using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace JeekTools.Mcp;

/// <summary>Lazily connected, self-healing named pipe client.</summary>
internal sealed class PipeConnection(
    McpAdapterOptions options,
    Func<string, Task> forwardNotification,
    CancellationToken stopping) : IDisposable
{
    private readonly object _stateGate = new();
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    // Each connection owns its replies. A late failure/read from the old pipe must never
    // close its replacement or complete a retried request with the same JSON-RPC id.
    private sealed class PipeSession(NamedPipeClientStream pipe)
    {
        public NamedPipeClientStream Pipe { get; } = pipe;
        public StreamReader Reader { get; } = new(pipe, AdapterText.Utf8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        public StreamWriter Writer { get; } = new(pipe, AdapterText.Utf8, leaveOpen: true) { AutoFlush = true };
        public ConcurrentDictionary<string, TaskCompletionSource<string>> Pending { get; } = new(StringComparer.Ordinal);
    }

    private PipeSession? _session;
    private int _freshConnection;
    private bool _disposed;

    /// <summary>True once after each newly opened pipe, i.e. after reaching a (re)started app.</summary>
    public bool TakeFreshConnection()
    {
        return Interlocked.Exchange(ref _freshConnection, 0) != 0;
    }

    /// <summary>
    /// Forwards one message and returns the matching response line, or null when the
    /// message was a notification. Retries once on a broken pipe so an app restart does not
    /// end the agent's session.
    /// </summary>
    public async Task<string?> SendAsync(JsonNode message, bool expectsResponse, bool mayLaunch)
    {
        var payload = message.ToJsonString();
        for (var attempt = 0; ; attempt++)
        {
            TaskCompletionSource<string>? reply = null;
            string? requestKey = null;
            PipeSession? session = null;
            try
            {
                session = await ConnectAsync(mayLaunch).ConfigureAwait(false);
                if (expectsResponse)
                {
                    requestKey = RequestKey(message)
                                 ?? throw new InvalidOperationException("A request expecting a response must have an id.");
                    reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                    lock (_stateGate)
                    {
                        if (!ReferenceEquals(session, _session))
                            throw new IOException("The app pipe changed before the request could be registered.");
                        if (!session.Pending.TryAdd(requestKey, reply))
                            throw new InvalidOperationException($"A request with id {requestKey} is already in flight.");
                    }
                }

                await _writeGate.WaitAsync(stopping).ConfigureAwait(false);
                try
                {
                    if (!ReferenceEquals(session, _session) || !session.Pipe.IsConnected)
                        throw new IOException("The app pipe changed before the request could be written.");
                    await session.Writer.WriteLineAsync(payload.AsMemory(), stopping).ConfigureAwait(false);
                }
                finally
                {
                    _writeGate.Release();
                }

                return reply is null ? null : await reply.Task.WaitAsync(stopping).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or TimeoutException or JsonException)
            {
                if (session is not null)
                    Reset(ex, session);
                if (attempt > 0)
                    throw;
            }
            finally
            {
                if (requestKey is not null && reply is not null && session is not null)
                    session.Pending.TryRemove(new KeyValuePair<string, TaskCompletionSource<string>>(requestKey, reply));
            }
        }
    }

    private async Task<PipeSession> ConnectAsync(bool mayLaunch)
    {
        lock (_stateGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_session is { Pipe.IsConnected: true } existing)
                return existing;
        }

        await _connectGate.WaitAsync(stopping).ConfigureAwait(false);
        try
        {
            lock (_stateGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_session is { Pipe.IsConnected: true } existing)
                    return existing;
            }

            Reset(new IOException("Replacing an unusable app pipe."));
            try
            {
                await OpenAsync(500).ConfigureAwait(false);
            }
            catch (Exception) when (mayLaunch && !stopping.IsCancellationRequested)
            {
                LaunchApp();
                // The GUI has to start, unlock settings, and register the pipe.
                await OpenAsync(30000).ConfigureAwait(false);
            }

            lock (_stateGate)
                return _session ?? throw new IOException("The app closed the pipe during connection.");
        }
        finally
        {
            _connectGate.Release();
        }
    }

    private async Task OpenAsync(int timeoutMilliseconds)
    {
        Exception? lastError = null;
        foreach (var name in options.PipeNames)
        {
            var pipe = new NamedPipeClientStream(
                ".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                await pipe.ConnectAsync(timeoutMilliseconds / options.PipeNames.Count + 1, stopping).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                stopping.ThrowIfCancellationRequested();
                lastError = ex;
                continue;
            }

            var session = new PipeSession(pipe);
            var disposed = false;
            lock (_stateGate)
            {
                if (_disposed)
                {
                    disposed = true;
                }
                else
                {
                    _session = session;
                    Interlocked.Exchange(ref _freshConnection, 1);
                }
            }

            if (disposed)
            {
                try { session.Writer.Dispose(); } catch { }
                try { session.Reader.Dispose(); } catch { }
                await session.Pipe.DisposeAsync().ConfigureAwait(false);
                ObjectDisposedException.ThrowIf(true, this);
            }
            _ = Task.Run(() => ReadLoopAsync(session));
            return;
        }

        throw lastError ?? new IOException($"Could not connect to {options.DescribePipes()}.");
    }

    private void LaunchApp()
    {
        stopping.ThrowIfCancellationRequested();
        if (options.Launcher is { } launcher)
        {
            launcher(options.AppPath);
            return;
        }
        if (!File.Exists(options.AppPath))
            throw new FileNotFoundException($"{options.Identity.DisplayName} executable not found.", options.AppPath);

        using var _ = Process.Start(new ProcessStartInfo
        {
            FileName = options.AppPath,
            WorkingDirectory = Path.GetDirectoryName(options.AppPath) ?? Environment.CurrentDirectory,
            UseShellExecute = true,
        });
    }

    private async Task ReadLoopAsync(PipeSession session)
    {
        Exception ended = new IOException("The app closed the pipe before replying.");
        try
        {
            while (await session.Reader.ReadLineAsync(stopping).ConfigureAwait(false) is { } line)
            {
                if (line.Length == 0)
                    continue;

                JsonNode? message = JsonNode.Parse(line);
                var key = message is null ? null : RequestKey(message);
                if (key is not null && session.Pending.TryRemove(key, out var reply))
                    reply.TrySetResult(line);
                else if (message is JsonObject notification && notification["id"] is null)
                    await forwardNotification(line).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            ended = ex;
        }
        finally
        {
            Reset(ended, session);
        }
    }

    private static string? RequestKey(JsonNode message) => message switch
    {
        JsonObject single => single["id"]?.ToJsonString(),
        JsonArray batch => batch.OfType<JsonObject>()
            .Select(entry => entry["id"])
            .FirstOrDefault(id => id is not null)?
            .ToJsonString(),
        _ => null,
    };

    private void Reset(Exception reason, PipeSession? expectedSession = null)
    {
        PipeSession? session;
        lock (_stateGate)
        {
            if (expectedSession is not null && !ReferenceEquals(expectedSession, _session))
                return;
            session = _session;
            _session = null;
        }

        if (session is null)
            return;
        // Close the pipe first to unblock any active WriteLineAsync/ReadLineAsync, then
        // synchronize Writer disposal under _writeGate so concurrent writers never hit an
        // unretried InvalidOperationException on StreamWriter.
        try { session.Pipe.Dispose(); } catch { /* torn down */ }
        try { session.Reader.Dispose(); } catch { /* torn down */ }
        var acquiredWriteGate = false;
        try
        {
            _writeGate.Wait();
            acquiredWriteGate = true;
            try { session.Writer.Dispose(); } catch { /* torn down */ }
        }
        catch (ObjectDisposedException)
        {
            try { session.Writer.Dispose(); } catch { /* torn down */ }
        }
        finally
        {
            if (acquiredWriteGate)
            {
                try { _writeGate.Release(); } catch (ObjectDisposedException) { /* torn down */ }
            }
        }
        foreach (var pending in session.Pending.ToArray())
        {
            if (session.Pending.TryRemove(pending.Key, out var reply))
                reply.TrySetException(reason);
        }
    }

    public void Dispose()
    {
        lock (_stateGate)
            _disposed = true;
        Reset(new ObjectDisposedException(nameof(PipeConnection)));
        _connectGate.Dispose();
        _writeGate.Dispose();
    }
}
