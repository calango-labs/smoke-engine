using Smoke.Core;
using System.Diagnostics;

namespace Smoke.Hosting;

/// <summary>A new version of a watched value, ready to replace the one in use.</summary>
public sealed class AssetReload<T>
{
    internal AssetReload(string path, T previous, T current) => (Path, Previous, Current) = (path, previous, current);

    /// <summary>The full path of the file whose change started the reload.</summary>
    public string Path { get; }
    /// <summary>The value in use until now: the one given to <see cref="AssetReloader"/> or the last one applied.</summary>
    public T Previous { get; }
    /// <summary>The new value.</summary>
    public T Current { get; }
    /// <summary>A note for <see cref="AssetReloadReport.Warning"/>, such as a part of the file that needs a restart to take effect.</summary>
    public string? Warning { get; set; }
}

/// <summary>The outcome of one reload, for a log or an on-screen message.</summary>
/// <param name="Path">The full path of the file that changed.</param>
/// <param name="Error">Why the previous value stays in use. Null after a success.</param>
/// <param name="Warning">What the new value does not change in the running game, if anything.</param>
public readonly record struct AssetReloadReport(string Path, Exception? Error, string? Warning)
{
    /// <summary>Whether the new value is in use.</summary>
    public bool Succeeded => Error is null;

    /// <summary>One line with the path and the error or warning.</summary>
    public override string ToString() => Error is { } error
        ? $"Could not reload '{Path}': {error.Message}"
        : Warning is null ? $"Reloaded '{Path}'." : $"Reloaded '{Path}'. {Warning}";
}

/// <summary>
/// Development tool that loads files again when they change, while the game keeps running. Add it to the host and call Watch during Load.
/// </summary>
/// <remarks>
/// <para>
/// Files are read on a worker thread. The new value is applied on the thread that updates the game, which is also the renderer's, after the
/// fixed steps of a frame and before it is drawn. It also works while the simulation is paused and without a window.
/// </para>
/// <para>
/// A file that cannot be read is tried again for a short time, because another program can still be writing it. If that does not help, or
/// if applying it fails, the previous value stays in use and the error is reported. A file that changes while it is read is read again.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// // In Configure:
/// host.AddSubsystem(_reloader = new AssetReloader(report => Console.WriteLine(report)));
/// // In Load:
/// _reloader.Watch("zombies.json", _tuning, ReadTuning, reload => _tuning = reload.Current);
/// </code>
/// </example>
public sealed partial class AssetReloader : GameSubsystem
{
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(200);

    private readonly Action<AssetReloadReport>? _report;
    private readonly TimeSpan _retryTime;
    private readonly FileChangeWatcher _watcher;
    private readonly List<Entry> _entries = [];
    private int _activeEntries;
    private bool _disposed;

    /// <summary>Creates a reloader that watches nothing yet.</summary>
    /// <param name="report">Receives the outcome of every reload, on the thread that updates the game.</param>
    /// <param name="settleTime">How long a file must stay unchanged before it is read. 150 milliseconds when omitted.</param>
    /// <param name="retryTime">How long a file that cannot be read is tried again. 2 seconds when omitted.</param>
    public AssetReloader(Action<AssetReloadReport>? report = null, TimeSpan? settleTime = null, TimeSpan? retryTime = null)
    {
        _retryTime = retryTime ?? TimeSpan.FromSeconds(2);
        ArgumentOutOfRangeException.ThrowIfLessThan(_retryTime, TimeSpan.Zero, nameof(retryTime));
        _report = report;
        _watcher = new FileChangeWatcher(settleTime);
    }

    /// <summary>Before the other subsystems, so that they see new values in the same frame and the files are released even if loading fails.</summary>
    public override int ExecutionOrder => int.MinValue + 1;

    /// <summary>Loads one file again whenever it changes.</summary>
    /// <param name="path">The file. It does not have to exist yet.</param>
    /// <param name="current">The value in use, which becomes the first <see cref="AssetReload{T}.Previous"/>.</param>
    /// <param name="load">Reads the file on a worker thread. It must not touch the running game. For JSON, pass a generated JsonSerializerContext.</param>
    /// <param name="apply">Puts the new value to use. It should throw before it changes anything if it cannot.</param>
    public void Watch<T>(string path, T current, Func<string, T> load, Action<AssetReload<T>> apply)
    {
        ArgumentNullException.ThrowIfNull(load);
        Watch([path], current, () => load(path), apply);
    }

    /// <summary>Loads a value made from several files again whenever one of them changes, such as a character and its animation packs.</summary>
    /// <param name="paths">The files. They do not have to exist yet.</param>
    /// <param name="current">The value in use, which becomes the first <see cref="AssetReload{T}.Previous"/>.</param>
    /// <param name="load">Reads the files on a worker thread. It must not touch the running game.</param>
    /// <param name="apply">Puts the new value to use. It should throw before it changes anything if it cannot.</param>
    public void Watch<T>(ReadOnlySpan<string> paths, T current, Func<T> load, Action<AssetReload<T>> apply)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(load);
        ArgumentNullException.ThrowIfNull(apply);
        if (paths.IsEmpty)
            throw new ArgumentException("Expected at least one file.", nameof(paths));
        var fullPaths = new string[paths.Length];
        for (int i = 0; i < paths.Length; i++)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(paths[i], nameof(paths));
            fullPaths[i] = Path.GetFullPath(paths[i]);
        }
        foreach (var path in fullPaths)
            _watcher.WatchFile(path);
        _entries.Add(new Entry<T>(this, fullPaths, current, load, apply));
    }

    /// <summary>
    /// Starts and applies the reloads that are due. The host calls it every frame. Call it yourself, between simulation steps and on the
    /// renderer thread, only when no host runs this subsystem. It allocates nothing while no file changes.
    /// </summary>
    public void Poll()
    {
        if (_disposed)
            return;
        while (_watcher.TryGetChanged(out var path))
        {
            foreach (var entry in _entries)
                entry.Notify(path);
        }
        if (_activeEntries == 0)
            return;
        // Applying a value can add files or dispose this object.
        for (int i = 0; i < _entries.Count && !_disposed; i++)
            _entries[i].Advance();
    }

    protected override void OnUpdate(in FrameStepContext frame) => Poll();

    /// <summary>Stops watching. A file that is still being read is ignored.</summary>
    protected override void OnShutdown()
    {
        _disposed = true;
        _watcher.Dispose();
        foreach (var entry in _entries)
            entry.Abandon();
    }

    private abstract class Entry(string[] paths)
    {
        protected string[] Paths { get; } = paths;
        public abstract void Notify(string path);
        public abstract void Advance();
        public abstract void Abandon();
    }

    private sealed class Entry<T>(AssetReloader owner, string[] paths, T current, Func<T> load, Action<AssetReload<T>> apply) : Entry(paths)
    {
        private readonly record struct Attempt(T Value, Exception? Error, bool IsStale);

        private T _current = current;
        private string _changedPath = paths[0];
        private bool _isActive;
        private bool _isRequested;
        private long _requestTime;
        private long _attemptTime;
        private Task<Attempt>? _attempt;

        public override void Notify(string path)
        {
            if (!Array.Exists(Paths, candidate => string.Equals(candidate, path, StringComparison.OrdinalIgnoreCase)))
                return;
            _changedPath = path;
            _isRequested = true;
            _requestTime = Stopwatch.GetTimestamp();
            _attemptTime = 0;
            if (!_isActive)
                owner._activeEntries++;
            _isActive = true;
        }

        public override void Advance()
        {
            if (!_isActive)
                return;
            if (_attempt is { } attempt)
            {
                if (!attempt.IsCompleted)
                    return;
                _attempt = null;
                var result = attempt.Result;
                if (_isRequested || result.IsStale)
                {
                    Discard(result);
                    _isRequested = true;
                }
                else if (result.Error is { } error)
                {
                    _isRequested = Stopwatch.GetElapsedTime(_requestTime) < owner._retryTime;
                    if (!_isRequested)
                        Finish(new(_changedPath, error, null));
                }
                else
                {
                    Apply(result.Value);
                }
            }
            if (_isRequested && Stopwatch.GetElapsedTime(_attemptTime) >= RetryInterval)
            {
                _isRequested = false;
                _attemptTime = Stopwatch.GetTimestamp();
                _attempt = Task.Run(Load);
            }
        }

        public override void Abandon()
        {
            _attempt?.ContinueWith(static attempt => Discard(attempt.Result), TaskScheduler.Default);
            _attempt = null;
        }

        private void Apply(T value)
        {
            var reload = new AssetReload<T>(_changedPath, _current, value);
            try
            {
                apply(reload);
            }
            catch (Exception error)
            {
                Finish(new(_changedPath, error, null));
                return;
            }
            _current = value;
            Finish(new(_changedPath, null, reload.Warning));
        }

        private void Finish(AssetReloadReport report)
        {
            _isActive = false;
            owner._activeEntries--;
            owner._report?.Invoke(report);
        }

        private Attempt Load()
        {
            var before = ReadStamps();
            T value;
            try
            {
                value = load();
            }
            catch (Exception error)
            {
                return new(default!, error, IsStale: false);
            }
            return new(value, null, IsStale: !before.AsSpan().SequenceEqual(ReadStamps()));
        }

        private (long Length, DateTime Written)[] ReadStamps() => Array.ConvertAll(Paths, static path =>
        {
            try
            {
                var file = new FileInfo(path);
                return file.Exists ? (file.Length, file.LastWriteTimeUtc) : default;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return default;
            }
        });

        private static void Discard(in Attempt attempt)
        {
            if (attempt.Error is null)
                (attempt.Value as IDisposable)?.Dispose();
        }
    }
}
