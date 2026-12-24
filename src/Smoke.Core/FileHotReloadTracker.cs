using System.Diagnostics;

namespace Smoke.Core;

/// <summary>
/// Debounced file-change watcher whose <see cref="TryConsumeChanged"/> polling path allocates zero heap bytes.
/// </summary>
public sealed class FileHotReloadTracker : IDisposable
{
    private readonly FileSystemWatcher? _watcher;
    private readonly int _debounceMilliseconds;
    private long _pendingTimestamp;
    private bool _disposed;

    /// <summary>Watches <paramref name="pathOrDirectory"/> for changes matching <paramref name="filter"/>.</summary>
    public FileHotReloadTracker(string pathOrDirectory, string filter = "*", int debounceMilliseconds = 150)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pathOrDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(filter);
        ArgumentOutOfRangeException.ThrowIfNegative(debounceMilliseconds);

        _debounceMilliseconds = debounceMilliseconds;
        var fullPath = Path.GetFullPath(pathOrDirectory);
        string watchDir;
        string watchFilter;
        if (File.Exists(fullPath) || (!Directory.Exists(fullPath) && Path.HasExtension(fullPath)))
        {
            watchDir = Path.GetDirectoryName(fullPath) ?? fullPath;
            watchFilter = Path.GetFileName(fullPath);
        }
        else
        {
            watchDir = fullPath;
            watchFilter = filter;
        }

        if (Directory.Exists(watchDir))
        {
            _watcher = new FileSystemWatcher(watchDir, watchFilter)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime | NotifyFilters.Size,
                IncludeSubdirectories = false,
                EnableRaisingEvents = true
            };
            _watcher.Changed += OnWatcherEvent;
            _watcher.Created += OnWatcherEvent;
            _watcher.Renamed += OnRenamedEvent;
        }
    }

    /// <summary>Records a change signal so the next settled poll returns <see langword="true"/>.</summary>
    public void NotifyChange() => Interlocked.Exchange(ref _pendingTimestamp, Stopwatch.GetTimestamp() | 1L);

    /// <summary>
    /// Returns <see langword="true"/> once after the debounce window has elapsed since the most recent change.
    /// Allocates zero heap memory.
    /// </summary>
    public bool TryConsumeChanged()
    {
        if (_disposed)
            return false;

        var pending = Interlocked.Read(ref _pendingTimestamp);
        if (pending == 0)
            return false;

        if (_debounceMilliseconds > 0 && Stopwatch.GetElapsedTime(pending).TotalMilliseconds < _debounceMilliseconds)
            return false;

        return Interlocked.CompareExchange(ref _pendingTimestamp, 0, pending) == pending;
    }

    private void OnWatcherEvent(object sender, FileSystemEventArgs e) => NotifyChange();
    private void OnRenamedEvent(object sender, RenamedEventArgs e) => NotifyChange();

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_watcher is not null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Changed -= OnWatcherEvent;
            _watcher.Created -= OnWatcherEvent;
            _watcher.Renamed -= OnRenamedEvent;
            _watcher.Dispose();
        }
    }
}
