namespace Smoke.Persistence;

/// <summary>
/// Manages ordered off-thread world save commits via <see cref="SaveCoordinator{TSnapshot}"/>
/// and asynchronous reloads after pending writes.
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

    /// <summary>Asynchronously drains any pending save write before loading the save file if present.</summary>
    public async ValueTask<TSnapshot?> TryLoadAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_lastSaveTask is { IsCompleted: false } pending)
            await pending.WaitAsync(cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        return File.Exists(SavePath) ? _load(SavePath) : null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        await _coordinator.DisposeAsync().ConfigureAwait(false);
    }
}
