namespace JeekTools.Agents;

public enum AgentStopReason { Replaced, UserStopped, Exited, Disposed }

/// <summary>Owns embedded sessions only. Transitions are serialized, cancellation never waits for the gate.</summary>
public sealed class AgentSessionController(AgentRuntime runtime) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1);
    private readonly object _sync = new();
    private CancellationTokenSource? _pending;
    private long _generation;
    private bool _disposed;
    public AgentLaunchRequest? Selection { get; private set; }
    public IAgentTerminalSession? Session { get; private set; }
    public bool IsRunning { get; private set; }
    public event Action<AgentStopReason, int?, string?>? Stopped;

    private long Advance(CancellationTokenSource? next, bool dispose = false)
    {
        CancellationTokenSource? old;
        long generation;
        lock (_sync)
        {
            if (_disposed) return -1;
            _disposed = dispose;
            generation = ++_generation;
            old = _pending;
            _pending = next;
        }
        try { old?.Cancel(); }
        catch (ObjectDisposedException) { /* completed concurrently */ }
        return generation;
    }

    public async Task<AgentLaunchResult> StartAsync(AgentLaunchRequest request, CancellationToken token = default)
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(token);
        var generation = Advance(source);
        if (generation < 0) return new(AgentLaunchStatus.Cancelled);
        await _gate.WaitAsync();
        try
        {
            if (generation != Volatile.Read(ref _generation)) return new(AgentLaunchStatus.Cancelled);
            Selection = request;
            await ReleaseAsync(AgentStopReason.Replaced);
            source.Token.ThrowIfCancellationRequested();
            var result = await runtime.OpenAsync(request, source.Token);
            lock (_sync)
            {
                if (generation == _generation && !source.IsCancellationRequested)
                {
                    Session = result.Session;
                    IsRunning = result.Status is AgentLaunchStatus.TerminalCreated or AgentLaunchStatus.ExternalOpened;
                    if (Session is { } session)
                        session.Exited += code => _ = FinishExitAsync(session, code);
                    return result;
                }
            }
            if (result.Session != null) await result.Session.DisposeAsync();
            return new(AgentLaunchStatus.Cancelled);
        }
        catch (Exception) when (source.IsCancellationRequested) { return new(AgentLaunchStatus.Cancelled); }
        finally
        {
            lock (_sync) if (_pending == source) _pending = null;
            _gate.Release();
        }
    }

    private async Task FinishExitAsync(IAgentTerminalSession session, int code)
    {
        // Allow the terminal's reader to drain the final error lines, including late exit replay.
        if (code != 0) await Task.Delay(350).ConfigureAwait(false);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Session != session) return;
            var lines = session.GetRecentOutput().Split('\n', StringSplitOptions.TrimEntries)
                .Where(line => line.Any(c => !char.IsWhiteSpace(c) && c is not '?' and not '.'));
            var detail = string.Join(" · ", lines.TakeLast(4));
            if (detail.Length > 360) detail = detail[..357] + "…";
            await ReleaseAsync(AgentStopReason.Exited, code, detail.Length == 0 ? null : detail);
        }
        finally { _gate.Release(); }
    }

    private async Task ReleaseAsync(AgentStopReason reason, int? code = null, string? detail = null)
    {
        var session = Session;
        Session = null;
        IsRunning = false;
        try { Stopped?.Invoke(reason, code, detail); }
        finally { if (session != null) await session.DisposeAsync(); }
    }

    public Task StopAsync() => StopAsync(false);
    public ValueTask DisposeAsync() => new(StopAsync(true));

    private async Task StopAsync(bool dispose)
    {
        var generation = Advance(null, dispose);
        await _gate.WaitAsync();
        try
        {
            if (generation == Volatile.Read(ref _generation))
                await ReleaseAsync(dispose ? AgentStopReason.Disposed : AgentStopReason.UserStopped);
        }
        finally { _gate.Release(); }
    }
}
