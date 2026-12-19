namespace JeekTools;

/// <summary>
/// Watches a configuration directory for external edits and coalesces bursts of file-system
/// events over a quiet window (default 10 seconds) before delivering the deduplicated set of
/// changed file paths.
/// </summary>
public sealed class ConfigDirectoryWatcher : IDisposable
{
    private readonly Lock _gate = new();
    private readonly HashSet<string> _pendingPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Action<IReadOnlySet<string>> _onChanged;
    private readonly TimeSpan _debounce;
    private FileSystemWatcher? _watcher;
    private Timer? _timer;
    private bool _disposed;

    public ConfigDirectoryWatcher(
        Action<IReadOnlySet<string>> onChanged,
        TimeSpan? debounce = null)
    {
        _onChanged = onChanged;
        _debounce = debounce ?? TimeSpan.FromSeconds(10);
    }

    public string? WatchedDirectory { get; private set; }

    public void Watch(string directory)
    {
        var normalized = Path.GetFullPath(directory);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (string.Equals(WatchedDirectory, normalized, StringComparison.OrdinalIgnoreCase) && _watcher is not null)
                return;

            StopCore();
            if (!Directory.Exists(normalized))
                return;

            var watcher = new FileSystemWatcher(normalized)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                EnableRaisingEvents = true,
            };
            watcher.Changed += OnFsEvent;
            watcher.Created += OnFsEvent;
            watcher.Deleted += OnFsEvent;
            watcher.Renamed += OnRenamed;

            _watcher = watcher;
            WatchedDirectory = normalized;
        }
    }

    public void Stop()
    {
        lock (_gate)
            StopCore();
    }

    private void OnFsEvent(object sender, FileSystemEventArgs e) => RecordChange(e.FullPath);

    private void OnRenamed(object sender, RenamedEventArgs e)
    {
        RecordChange(e.OldFullPath);
        RecordChange(e.FullPath);
    }

    private void RecordChange(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
            return;

        // Ignore atomic-write temp files created by SharedDataFile.
        if (fullPath.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            return;

        lock (_gate)
        {
            if (_disposed || _watcher is null)
                return;

            _pendingPaths.Add(fullPath);
            _timer ??= new Timer(OnTimerTick, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _timer.Change(_debounce, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnTimerTick(object? state)
    {
        HashSet<string> batch;
        lock (_gate)
        {
            if (_disposed || _pendingPaths.Count == 0)
                return;
            batch = new HashSet<string>(_pendingPaths, StringComparer.OrdinalIgnoreCase);
            _pendingPaths.Clear();
        }

        _onChanged(batch);
    }

    private void StopCore()
    {
        if (_watcher is not null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Changed -= OnFsEvent;
            _watcher.Created -= OnFsEvent;
            _watcher.Deleted -= OnFsEvent;
            _watcher.Renamed -= OnRenamed;
            _watcher.Dispose();
            _watcher = null;
        }

        _timer?.Dispose();
        _timer = null;
        _pendingPaths.Clear();
        WatchedDirectory = null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            StopCore();
        }
    }
}
