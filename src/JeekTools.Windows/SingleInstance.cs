using System.Diagnostics;
using System.IO.Pipes;

namespace JeekTools;

public sealed class SingleInstance : IDisposable
{
    private Mutex? _mutex;
    private readonly string _mutexName;
    private readonly string _pipeName;
    private CancellationTokenSource? _cancellationTokenSource;
    private int _disposed;

    public SingleInstance(string uniqueName)
    {
        _mutexName = $"{uniqueName}_SingleInstance_Mutex";
        _pipeName = $"{uniqueName}_SingleInstance_IPC_Pipe";

        _mutex = new Mutex(true, _mutexName, out var isNew);
        if (!isNew)
        {
            _mutex.Dispose();
            _mutex = null;
            IsRunning = true;
        }
    }

    public bool IsRunning { get; }

    public void SendMessage(string message)
    {
        try
        {
            using var pipeClient = new NamedPipeClientStream(
                ".",
                _pipeName,
                PipeDirection.Out,
                PipeOptions.CurrentUserOnly
            );
            pipeClient.Connect(1000);
            using var writer = new StreamWriter(pipeClient);
            writer.WriteLine(message);
            writer.Flush();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to send IPC message: {ex.Message}");
        }
    }

    public void StartIPCServer(Action<string>? onMessage)
    {
        var cts = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _cancellationTokenSource, cts);
        if (previous is not null)
        {
            try { previous.Cancel(); } catch { }
            previous.Dispose();
        }

        var token = cts.Token;
        _ = Task.Run(
            async () =>
            {
                try
                {
                    using var server = new NamedPipeServerStream(
                        _pipeName,
                        PipeDirection.In,
                        1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly
                    );

                    while (!token.IsCancellationRequested)
                    {
                        await server.WaitForConnectionAsync(token).ConfigureAwait(false);

                        try
                        {
                            using var reader = new StreamReader(server, leaveOpen: true);

                            while (server.IsConnected && !token.IsCancellationRequested)
                            {
                                var message = await reader.ReadLineAsync(token).ConfigureAwait(false);
                                if (message is null)
                                    break;

                                onMessage?.Invoke(message);
                            }
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            break;
                        }
                        catch (Exception)
                        {
                            // Ignore transient client disconnect errors.
                        }
                        finally
                        {
                            if (server.IsConnected)
                            {
                                try { server.Disconnect(); } catch { }
                            }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    // Expected on shutdown.
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"IPC Server error: {ex.Message}");
                }
            },
            CancellationToken.None
        );
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        var cts = Interlocked.Exchange(ref _cancellationTokenSource, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }

        var mutex = Interlocked.Exchange(ref _mutex, null);
        if (mutex is not null)
        {
            try
            {
                mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // Disposed on a different thread than the one that acquired the mutex;
                // closing the handle still releases ownership cleanly on shutdown.
            }
            finally
            {
                mutex.Dispose();
            }
        }
    }
}
