namespace Smoke.Assets;

/// <summary>Warms deduplicated assets across a bounded pool of background workers.</summary>
public sealed class AssetPrefetchQueue(IEqualityComparer<string> comparer, Action<string> load, int maxWorkers = 0) : IDisposable
{
    // The queue and the deduplication set must change atomically when a forecast is replaced.
    // Workers release this lock before calling the loader.
    private readonly Lock _gate = new();
    private readonly HashSet<string> _scheduled = new(comparer);
    private readonly Queue<string> _queue = new();
    public int MaxWorkers { get; } = maxWorkers > 0 ? maxWorkers : Math.Clamp(Environment.ProcessorCount / 4, 2, 4);
    private int _activeWorkers;
    private bool _disposed;

    public bool Schedule(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_gate)
        {
            if (_disposed || !_scheduled.Add(key))
                return false;
            _queue.Enqueue(key);
            return true;
        }
    }

    /// <summary>
    /// Discards queued requests and returns their count. A worker that has taken a key retains it
    /// until loading completes. Discarded keys can be scheduled again in a new priority order.
    /// </summary>
    public int CancelPending()
    {
        lock (_gate)
        {
            var count = _queue.Count;
            while (_queue.TryDequeue(out var key))
                _scheduled.Remove(key);
            return count;
        }
    }

    public void Start()
    {
        lock (_gate)
        {
            var workers = Math.Min(_queue.Count, MaxWorkers - _activeWorkers);
            for (var i = 0; i < workers; i++)
            {
                _activeWorkers++;
                ThreadPool.UnsafeQueueUserWorkItem(static queue => queue.Drain(), this, preferLocal: false);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _queue.Clear();
            _scheduled.Clear();
        }
    }

    private void Drain()
    {
        while (true)
        {
            string key;
            lock (_gate)
            {
                if (_queue.Count == 0)
                {
                    // Publish the free worker slot before a producer can enqueue and call Start.
                    _activeWorkers--;
                    return;
                }
                key = _queue.Dequeue();
            }
            try
            {
                load(key);
            }
            catch
            {
                // A foreground user owns error reporting and retry.
            }
            finally
            {
                lock (_gate)
                    _scheduled.Remove(key);
            }
        }
    }
}
