using JeekTools.Agents.Acp;

namespace JeekTools.Agents;

public enum AgentStopReason { Replaced, UserStopped, Exited, Disposed }

/// <summary>Owns embedded sessions only. Transitions are serialized, cancellation never waits for the gate.</summary>
public sealed class AgentSessionController(AgentRuntime runtime) : IAsyncDisposable
{
    private AgentRuntime _runtime = runtime;
    private readonly SemaphoreSlim _gate = new(1);
    private readonly Lock _sync = new();
    private CancellationTokenSource? _pending;
    private long _generation;
    private bool _disposed;
    public AgentLaunchRequest? Selection { get; private set; }
    public IAgentTerminalSession? Session { get; private set; }
    public IAgentAcpSession? AcpSession { get; private set; }
    public bool IsRunning { get; private set; }
    public event Action<AgentStopReason, int?, string?>? Stopped;

    public void UpdateRuntime(AgentRuntime nextRuntime) => Volatile.Write(ref _runtime, nextRuntime);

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

        var entered = false;
        try
        {
            await _gate.WaitAsync(source.Token).ConfigureAwait(false);
            entered = true;

            if (generation != Volatile.Read(ref _generation)) return new(AgentLaunchStatus.Cancelled);
            Selection = request;
            await ReleaseAsync(AgentStopReason.Replaced).ConfigureAwait(false);
            source.Token.ThrowIfCancellationRequested();
            var result = await Volatile.Read(ref _runtime).OpenAsync(request, source.Token).ConfigureAwait(false);
            lock (_sync)
            {
                if (generation == _generation && !source.IsCancellationRequested)
                {
                    Session = result.Session;
                    AcpSession = result.AcpSession;
                    IsRunning = (result.Status == AgentLaunchStatus.TerminalCreated && result.Session is not null)
                        || (result.Status == AgentLaunchStatus.AcpCreated && result.AcpSession is not null);
                    if (Session is { } session)
                        session.Exited += code => _ = FinishExitAsync(session, code);
                    if (AcpSession is { } acpSession)
                        acpSession.Exited += code => _ = FinishAcpExitAsync(acpSession, code);
                    return result;
                }
            }
            if (result.Session != null) await result.Session.DisposeAsync().ConfigureAwait(false);
            if (result.AcpSession != null) await result.AcpSession.DisposeAsync().ConfigureAwait(false);
            return new(AgentLaunchStatus.Cancelled);
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            return new(AgentLaunchStatus.Cancelled);
        }
        catch (ObjectDisposedException) when (_disposed)
        {
            return new(AgentLaunchStatus.Cancelled);
        }
        finally
        {
            lock (_sync) if (_pending == source) _pending = null;
            if (entered)
            {
                try { _gate.Release(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    private async Task FinishExitAsync(IAgentTerminalSession session, int code)
    {
        try
        {
            if (code != 0) await Task.Delay(350).ConfigureAwait(false);
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (Session != session) return;
                var lines = session.GetRecentOutput().Split('\n', StringSplitOptions.TrimEntries)
                    .Where(line => line.Any(c => !char.IsWhiteSpace(c) && c is not '?' and not '.'));
                var detail = string.Join(" · ", lines.TakeLast(4));
                if (detail.Length > 360) detail = detail[..357] + "…";
                await ReleaseAsync(AgentStopReason.Exited, code, detail.Length == 0 ? null : detail).ConfigureAwait(false);
            }
            finally
            {
                try { _gate.Release(); }
                catch (ObjectDisposedException) { }
            }
        }
        catch (ObjectDisposedException)
        {
            // Controller already disposed.
        }
    }

    private async Task FinishAcpExitAsync(IAgentAcpSession session, int code)
    {
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (AcpSession != session) return;
                var lines = session.GetRecentStderr().Split('\n', StringSplitOptions.TrimEntries)
                    .Where(line => line.Length > 0);
                var detail = string.Join(" · ", lines.TakeLast(4));
                if (detail.Length > 360) detail = detail[..357] + "…";
                await ReleaseAsync(AgentStopReason.Exited, code, detail.Length == 0 ? null : detail).ConfigureAwait(false);
            }
            finally
            {
                try { _gate.Release(); }
                catch (ObjectDisposedException) { }
            }
        }
        catch (ObjectDisposedException)
        {
            // Controller already disposed.
        }
    }

    private async Task ReleaseAsync(AgentStopReason reason, int? code = null, string? detail = null)
    {
        var session = Session;
        var acpSession = AcpSession;
        Session = null;
        AcpSession = null;
        IsRunning = false;
        try { Stopped?.Invoke(reason, code, detail); }
        finally
        {
            if (session != null)
                await session.DisposeAsync().ConfigureAwait(false);
            if (acpSession != null)
                await acpSession.DisposeAsync().ConfigureAwait(false);
        }
    }

    public Task StopAsync() => StopAsync(false);

    public async ValueTask DisposeAsync()
    {
        await StopAsync(true).ConfigureAwait(false);
        _gate.Dispose();
    }

    private async Task StopAsync(bool dispose)
    {
        var generation = Advance(null, dispose);
        if (generation < 0) return;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (generation == Volatile.Read(ref _generation))
                await ReleaseAsync(dispose ? AgentStopReason.Disposed : AgentStopReason.UserStopped).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }
}
