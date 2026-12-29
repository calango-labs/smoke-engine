using System.Collections.Concurrent;

namespace Smoke.World;

/// <summary>
/// Reference-counted ownership pool for shared resources (e.g., models, textures) referenced by multiple
/// streamed regions. Coalesces concurrent loads of the same key, rolls back partial multi-key acquisitions,
/// and disposes each resource exactly once when its final reference is released.
/// </summary>
public sealed class SharedAssetLeasePool<TKey, TResource> : IAsyncDisposable
    where TKey : notnull
    where TResource : class, IDisposable
{
    private sealed class Entry
    {
        public int RefCount;
        public Task<TResource>? LoadTask;
        public TResource? Resource;
        public bool Disposed;
    }

    private readonly Func<TKey, CancellationToken, Task<TResource>> _load;
    private readonly Action<TResource>? _ownerThreadDispose;
    private readonly Dictionary<TKey, Entry> _entries;
    private readonly ConcurrentQueue<TResource> _deferredDisposals = new();
    private readonly Lock _gate = new();
    private bool _disposed;

    public SharedAssetLeasePool(
        Func<TKey, CancellationToken, Task<TResource>> load,
        IEqualityComparer<TKey>? comparer = null,
        Action<TResource>? ownerThreadDispose = null)
    {
        ArgumentNullException.ThrowIfNull(load);
        _load = load;
        _ownerThreadDispose = ownerThreadDispose;
        _entries = new Dictionary<TKey, Entry>(comparer);
    }

    public int TotalAcquisitions { get; private set; }
    public int TotalLoads { get; private set; }
    public int TotalReleases { get; private set; }
    public int TotalDisposals { get; private set; }

    public int ActiveResourceCount
    {
        get
        {
            lock (_gate)
                return _entries.Count;
        }
    }

    /// <summary>Acquires a reference to <paramref name="key"/>, coalescing concurrent loads.</summary>
    public async Task<TResource> AcquireAsync(TKey key, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Entry entry;
        Task<TResource> loadTask;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_entries.TryGetValue(key, out entry!))
            {
                entry.RefCount++;
                TotalAcquisitions++;
                loadTask = entry.LoadTask!;
            }
            else
            {
                entry = new Entry { RefCount = 1 };
                TotalAcquisitions++;
                TotalLoads++;
                loadTask = LoadCoreAsync(key, entry);
                entry.LoadTask = loadTask;
                _entries.Add(key, entry);
            }
        }

        try
        {
            var resource = await loadTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            return resource;
        }
        catch
        {
            Release(key);
            throw;
        }
    }

    /// <summary>
    /// Acquires all <paramref name="keys"/> atomically; if any key fails or cancels, releases only
    /// the references acquired by this call.
    /// </summary>
    public async Task<TResource[]> AcquireAllAsync(IReadOnlyList<TKey> keys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (keys.Count == 0)
            return [];

        var acquiredKeys = new List<TKey>(keys.Count);
        var resources = new TResource[keys.Count];
        try
        {
            for (var i = 0; i < keys.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                resources[i] = await AcquireAsync(keys[i], cancellationToken).ConfigureAwait(false);
                acquiredKeys.Add(keys[i]);
            }
            return resources;
        }
        catch
        {
            for (var i = acquiredKeys.Count - 1; i >= 0; i--)
                Release(acquiredKeys[i]);
            throw;
        }
    }

    /// <summary>Releases one reference to <paramref name="key"/>; disposes the resource once when count reaches zero.</summary>
    public void Release(TKey key)
    {
        TResource? toDispose = null;
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var entry))
                return;

            entry.RefCount--;
            TotalReleases++;
            if (entry.RefCount > 0)
                return;

            _entries.Remove(key);
            if (entry.Resource is not null && !entry.Disposed)
            {
                entry.Disposed = true;
                toDispose = entry.Resource;
            }
            else
            {
                entry.Disposed = true; // Signal LoadCoreAsync to dispose on completion
            }
        }

        if (toDispose is not null)
            DisposeResource(toDispose);
    }

    /// <summary>Drains deferred owner-thread disposals when an owner-thread disposer was configured.</summary>
    public int DrainDeferredDisposals()
    {
        var count = 0;
        while (_deferredDisposals.TryDequeue(out var resource))
        {
            if (_ownerThreadDispose is not null)
                _ownerThreadDispose(resource);
            else
                resource.Dispose();
            TotalDisposals++;
            count++;
        }
        return count;
    }

    public async ValueTask DisposeAsync()
    {
        List<Task> pending = [];
        List<TResource> immediate = [];
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            foreach (var entry in _entries.Values)
            {
                entry.Disposed = true;
                if (entry.Resource is not null)
                    immediate.Add(entry.Resource);
                else if (entry.LoadTask is { IsCompleted: false } task)
                    pending.Add(task);
            }
            _entries.Clear();
        }

        foreach (var r in immediate)
            DisposeResource(r);

        foreach (var task in pending)
        {
            try { await task.ConfigureAwait(false); }
            catch { /* Observed during disposal. */ }
        }

        DrainDeferredDisposals();
    }

    private async Task<TResource> LoadCoreAsync(TKey key, Entry entry)
    {
        TResource resource;
        try
        {
            resource = await _load(key, CancellationToken.None).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Shared asset loader returned null for key '{key}'.");
        }
        catch
        {
            lock (_gate)
            {
                if (_entries.TryGetValue(key, out var current) && ReferenceEquals(current, entry) && entry.RefCount <= 0)
                    _entries.Remove(key);
            }
            throw;
        }

        var disposeNow = false;
        lock (_gate)
        {
            if (entry.Disposed || entry.RefCount <= 0)
                disposeNow = true;
            else
                entry.Resource = resource;
        }

        if (disposeNow)
            DisposeResource(resource);

        return resource;
    }

    private void DisposeResource(TResource resource)
    {
        if (_ownerThreadDispose is not null)
        {
            _deferredDisposals.Enqueue(resource);
        }
        else
        {
            resource.Dispose();
            lock (_gate)
                TotalDisposals++;
        }
    }
}
