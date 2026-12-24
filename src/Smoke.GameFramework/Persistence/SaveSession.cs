namespace Smoke.Persistence;

/// <summary>
/// Manages ordered off-thread world save commits via <see cref="SaveCoordinator{TSnapshot}"/>
/// and synchronous reloads after pending writes.
/// </summary>
public sealed class SaveSession<TSnapshot> : IAsyncDisposable where TSnapshot : class
{
    private readonly SaveCoordinator<TSnapshot> _coordinator;
    private readonly Func<string, TSnapshot> _load;
    private Task? _lastSaveTask;
    private long _lastSequence = long.MinValue;
    private bool _disposed;

    public SaveSession(string savePath, Func<string, TSnapshot, CancellationToken, Task> write, Func<string, TSnapshot> load)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(savePath);
        SavePath = Path.GetFullPath(savePath);
        ArgumentNullException.ThrowIfNull(load);
        _load = load;
        _coordinator = new SaveCoordinator<TSnapshot>(SavePath, write);
    }

    public string SavePath { get; }

    public Task EnqueueSaveAsync(
        TSnapshot snapshot,
        long sequence,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(snapshot);

        // If a prior save was loaded or clock rewound, preserve strict monotonicity for SaveCoordinator.
        var monotonicSeq = _lastSequence == long.MinValue
            ? sequence
            : Math.Max(sequence, _lastSequence + 1);
        _lastSequence = monotonicSeq;

        var task = _coordinator.EnqueueAsync(snapshot, monotonicSeq, cancellationToken);
        _lastSaveTask = task;
        return task;
    }

    public bool TryLoad(out TSnapshot? snapshot)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // Drain any in-flight atomic replacement before opening the save file.
        if (_lastSaveTask is { IsCompleted: false } pending)
            pending.GetAwaiter().GetResult();

        if (!File.Exists(SavePath))
        {
            snapshot = null;
            return false;
        }

        snapshot = _load(SavePath);
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        await _coordinator.DisposeAsync().ConfigureAwait(false);
    }
}
