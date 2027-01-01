namespace Smoke.Persistence;

/// <summary>
/// Coordinates ordered off-thread save writes to a single exclusively owned file path.
/// At most one save may be in progress and one pending; older monotonic sequence numbers are rejected.
/// </summary>
public sealed class SaveCoordinator<TSnapshot> : IAsyncDisposable where TSnapshot : class
{
    private static readonly HashSet<string> OwnedDestinations = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private static readonly Lock DestinationsLock = new();
    private readonly Lock _gate = new();
    private readonly string _destination;
    private readonly Func<string, TSnapshot, CancellationToken, Task> _writeAsync;
    private Task? _active;
    private Task? _pending;
    private Task? _disposal;
    private long _latestSequence = long.MinValue;

    public SaveCoordinator(string path, Func<string, TSnapshot, CancellationToken, Task> writeAsync)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(writeAsync);
        _destination = Path.GetFullPath(path);
        _writeAsync = writeAsync;

        lock (DestinationsLock)
        {
            if (!OwnedDestinations.Add(_destination))
                throw new InvalidOperationException("A save coordinator already owns this destination.");
        }
    }

    public string DestinationPath => _destination;

    /// <summary>Queues <paramref name="snapshot"/> with monotonic <paramref name="sequence"/> (e.g., simulation tick).</summary>
    public Task EnqueueAsync(TSnapshot snapshot, long sequence, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposal is not null, this);
            if (cancellationToken.IsCancellationRequested)
                return Task.FromCanceled(cancellationToken);
            if (sequence < _latestSequence)
                throw new InvalidOperationException("A newer snapshot was already accepted.");

            if (_active is { IsCompleted: true })
            {
                _active = _pending is { IsCompleted: false } ? _pending : null;
                _pending = null;
            }
            if (_pending is not null)
                throw new InvalidOperationException("The save queue is full.");

            var previous = _active;
            var write = Task.Run(() => WriteAfterAsync(previous, snapshot, cancellationToken));
            if (_active is null)
                _active = write;
            else
                _pending = write;
            _latestSequence = sequence;
            return write;
        }
    }

    /// <summary>Closes submissions, drains accepted saves, and releases destination ownership.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _disposal ??= DrainAsync(_pending ?? _active);
            _active = null;
            _pending = null;
            return new ValueTask(_disposal);
        }
    }

    private async Task WriteAfterAsync(Task? previous, TSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (previous is not null)
            await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        cancellationToken.ThrowIfCancellationRequested();
        await _writeAsync(_destination, snapshot, cancellationToken).ConfigureAwait(false);
    }

    private async Task DrainAsync(Task? tail)
    {
        if (tail is not null)
            await tail.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        lock (DestinationsLock)
            OwnedDestinations.Remove(_destination);
    }
}
