using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace JeekTools.Agents.Acp;

/// <summary>
/// Line-delimited UTF-8 JSON-RPC 2.0 transport over a local child process's stdin/stdout.
/// </summary>
public sealed class StdioAcpTransport : IAcpTransport
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private readonly Process _process;
    private readonly StreamWriter _writer;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly Lock _stderrGate = new();
    private readonly Queue<string> _stderrLines = new();
    private readonly Task _stdoutLoop;
    private readonly Task _stderrLoop;
    private int _exitFired;
    private int _disposed;

    public event Action<JsonObject>? MessageReceived;
    public event Action<string>? StderrReceived;
    public event Action<int>? Exited;

    private StdioAcpTransport(Process process)
    {
        _process = process;
        _writer = new StreamWriter(process.StandardInput.BaseStream, Utf8NoBom, leaveOpen: true)
        {
            NewLine = "\n",
            AutoFlush = true
        };
        _stdoutLoop = Task.Run(ReadStdoutAsync);
        _stderrLoop = Task.Run(ReadStderrAsync);
    }

    public static StdioAcpTransport Start(
        string fileName,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var startInfo = BuildStartInfo(fileName, arguments, workingDirectory, environment);
        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        if (!process.Start())
            throw new InvalidOperationException($"Failed to start ACP process: {fileName}");
        return new StdioAcpTransport(process);
    }

    private static ProcessStartInfo BuildStartInfo(
        string fileName,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string>? environment)
    {
        var startInfo = new ProcessStartInfo
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8NoBom,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        var isBatch = OperatingSystem.IsWindows()
            && (fileName.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                || fileName.EndsWith(".bat", StringComparison.OrdinalIgnoreCase));
        if (isBatch)
        {
            startInfo.FileName = Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe";
            startInfo.ArgumentList.Add("/d");
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add(fileName);
        }
        else
        {
            startInfo.FileName = fileName;
        }

        foreach (var arg in arguments)
            startInfo.ArgumentList.Add(arg);

        if (environment != null)
        {
            foreach (var (key, value) in environment)
            {
                if (string.IsNullOrWhiteSpace(key))
                    continue;
                startInfo.Environment[key] = value.Contains('%')
                    ? Environment.ExpandEnvironmentVariables(value)
                    : value;
            }
        }

        return startInfo;
    }

    public async Task SendAsync(JsonObject message, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(StdioAcpTransport));

        var json = message.ToJsonString();
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(StdioAcpTransport));
            await _writer.WriteLineAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false);
            await _writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public string GetRecentStderr(int maxChars = 1200)
    {
        lock (_stderrGate)
        {
            if (_stderrLines.Count == 0)
                return "";
            var joined = string.Join('\n', _stderrLines);
            return joined.Length <= maxChars ? joined : joined[^maxChars..];
        }
    }

    private async Task ReadStdoutAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var line = await _process.StandardOutput.ReadLineAsync(_cts.Token).ConfigureAwait(false);
                if (line is null)
                    break;
                var trimmed = line.Trim();
                if (trimmed.Length == 0)
                    continue;
                try
                {
                    if (JsonNode.Parse(trimmed) is JsonObject obj)
                        MessageReceived?.Invoke(obj);
                    else
                        AppendStderr(trimmed);
                }
                catch (JsonException)
                {
                    AppendStderr(trimmed);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (IOException) { }
        finally
        {
            await NotifyExitAsync().ConfigureAwait(false);
        }
    }

    private async Task ReadStderrAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var line = await _process.StandardError.ReadLineAsync(_cts.Token).ConfigureAwait(false);
                if (line is null)
                    break;
                if (line.Length == 0)
                    continue;
                AppendStderr(line);
                StderrReceived?.Invoke(line);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (IOException) { }
    }

    private void AppendStderr(string line)
    {
        lock (_stderrGate)
        {
            _stderrLines.Enqueue(line);
            while (_stderrLines.Count > 40)
                _stderrLines.Dequeue();
        }
    }

    private async Task NotifyExitAsync()
    {
        if (Interlocked.Exchange(ref _exitFired, 1) != 0)
            return;

        var code = -1;
        try
        {
            if (!_process.HasExited)
            {
                using var waitCts = new CancellationTokenSource(500);
                await _process.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
            }
            if (_process.HasExited)
                code = _process.ExitCode;
        }
        catch
        {
            // Ignore exit race during shutdown.
        }

        Exited?.Invoke(code);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _cts.Cancel();

        try
        {
            await _writeGate.WaitAsync(TimeSpan.FromMilliseconds(300)).ConfigureAwait(false);
            try { _writer.Dispose(); }
            catch { }
            finally { _writeGate.Release(); }
        }
        catch
        {
            try { _writer.Dispose(); } catch { }
        }

        try { _process.StandardInput.Close(); } catch { }

        try
        {
            if (!_process.HasExited)
            {
                using var grace = new CancellationTokenSource(350);
                try { await _process.WaitForExitAsync(grace.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Best-effort cleanup.
        }

        try { await Task.WhenAll(_stdoutLoop, _stderrLoop).WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); }
        catch { }

        try { _process.Dispose(); } catch { }
        _writeGate.Dispose();
        _cts.Dispose();
    }
}
