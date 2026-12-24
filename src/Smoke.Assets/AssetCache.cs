using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;

namespace Smoke.Assets;

/// <summary>Lifecycle state of an entry tracked by <see cref="AssetCache{T}"/>.</summary>
public enum AssetLoadState : byte
{
    Unloaded = 0,
    Loading = 1,
    Ready = 2,
    Failed = 3
}

/// <summary>Generational handle referencing a cached asset in an <see cref="AssetCache{T}"/>.</summary>
public readonly record struct AssetHandle<T>(uint Index, uint Generation) where T : class
{
    public static AssetHandle<T> Invalid => default;
    public bool IsValid => Generation != 0;
}

/// <summary>Diagnostic snapshot of a single asset entry in <see cref="AssetCache{T}"/>.</summary>
public readonly record struct AssetRecordInfo(
    string Key,
    AssetLoadState State,
    int RefCount,
    long Version,
    string? Error);

/// <summary>
/// Unified, Native AOT-safe asset cache with generational handles, reference counting, asynchronous loading,
/// and timestamp-based hot-reload. Lookups via <see cref="TryGet"/> and <see cref="GetState"/> allocate zero bytes.
/// </summary>
public sealed class AssetCache<T> : IDisposable where T : class
{
    private struct Slot
    {
        public uint Generation;
        public string? Key;
        public T? Asset;
        public AssetLoadState State;
        public int RefCount;
        public long Version;
        public long LastWriteTicksUtc;
        public Exception? Error;
        public TaskCompletionSource<Exception?>? LoadCompletion;
    }

    private readonly Lock _sync = new();
    private readonly Dictionary<string, int> _keyToSlot;
    private readonly Stack<int> _freeSlots = new();
    private Slot[] _slots;
    private int _slotCount;
    private bool _disposed;

    public AssetCache(int initialCapacity = 32, StringComparer? keyComparer = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(initialCapacity);
        _slots = new Slot[initialCapacity];
        _keyToSlot = new Dictionary<string, int>(initialCapacity, keyComparer ?? StringComparer.OrdinalIgnoreCase);
    }

    public int ActiveCount
    {
        get
        {
            lock (_sync)
                return _keyToSlot.Count;
        }
    }

    /// <summary>
    /// Acquires a cached asset synchronously, invoking <paramref name="loader"/> only on cache miss.
    /// Waits for any pending load. Pair each successful acquisition with <see cref="Release"/>.
    /// </summary>
    public AssetHandle<T> Acquire(string key, Func<string, T> loader) => Acquire(key, loader, out _);

    /// <summary>Acquires a ready asset and reports whether this call started the load.</summary>
    public AssetHandle<T> Acquire(string key, Func<string, T> loader, out bool startedLoad)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(loader);

        AssetHandle<T> handle;
        TaskCompletionSource<Exception?>? completion;
        Exception? failure = null;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            startedLoad = !_keyToSlot.TryGetValue(key, out var slotIndex);
            if (startedLoad)
            {
                completion = StartLoadLocked(key, out handle);
            }
            else
            {
                ref var slot = ref _slots[slotIndex];
                slot.RefCount++;
                handle = new AssetHandle<T>((uint)slotIndex, slot.Generation);
                completion = slot.LoadCompletion;
                failure = slot.Error;
            }
        }

        if (!startedLoad)
        {
            failure = completion is null ? failure : completion.Task.GetAwaiter().GetResult();
            if (failure is not null)
            {
                Release(handle);
                ExceptionDispatchInfo.Throw(failure);
            }
            return handle;
        }

        try
        {
            var loaded = loader(key) ?? throw new InvalidOperationException($"Asset loader returned null for '{key}'.");
            CompleteLoad(handle, key, loaded, completion!);
            return handle;
        }
        catch (Exception ex)
        {
            FailLoad(handle, ex, completion!);
            Release(handle);
            throw;
        }
    }

    /// <summary>
    /// Acquires a handle immediately and loads the asset asynchronously on a cache miss.
    /// Concurrent acquisitions share the pending task. Inspect the handle for the result and release it even on failure.
    /// The caller that starts the load supplies the cancellation token for the shared operation.
    /// </summary>
    public (AssetHandle<T> Handle, Task LoadTask) AcquireAsync(
        string key,
        Func<string, CancellationToken, Task<T>> loader,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(loader);

        AssetHandle<T> handle;
        TaskCompletionSource<Exception?> completion;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_keyToSlot.TryGetValue(key, out var slotIndex))
            {
                ref var existing = ref _slots[slotIndex];
                existing.RefCount++;
                return (new AssetHandle<T>((uint)slotIndex, existing.Generation), existing.LoadCompletion?.Task ?? Task.CompletedTask);
            }

            completion = StartLoadLocked(key, out handle);
        }

        _ = LoadIntoSlotAsync(handle, key, loader, cancellationToken, completion);
        return (handle, completion.Task);
    }

    /// <summary>Increments the reference count for an existing valid handle.</summary>
    public bool TryAddRef(AssetHandle<T> handle)
    {
        if (!handle.IsValid)
            return false;

        lock (_sync)
        {
            if (_disposed || !IsValidHandleLocked(handle))
                return false;
            _slots[handle.Index].RefCount++;
            return true;
        }
    }

    /// <summary>
    /// Decrements the reference count for <paramref name="handle"/>. When the count reaches zero,
    /// the slot is invalidated and the cached asset is disposed if it implements <see cref="IDisposable"/>.
    /// </summary>
    public bool Release(AssetHandle<T> handle)
    {
        if (!handle.IsValid)
            return false;

        IDisposable? toDispose = null;
        lock (_sync)
        {
            if (_disposed || !IsValidHandleLocked(handle))
                return false;

            var index = (int)handle.Index;
            ref var slot = ref _slots[index];
            slot.RefCount--;
            if (slot.RefCount > 0)
                return true;

            if (slot.Key is not null)
                _keyToSlot.Remove(slot.Key);

            toDispose = slot.Asset as IDisposable;
            slot.Asset = null;
            slot.Key = null;
            slot.State = AssetLoadState.Unloaded;
            slot.Error = null;
            slot.LoadCompletion = null;
            slot.RefCount = 0;
            slot.LastWriteTicksUtc = 0;
            slot.Generation = NextGeneration(slot.Generation);
            _freeSlots.Push(index);
        }

        toDispose?.Dispose();
        return true;
    }

    /// <summary>Returns the current load state of <paramref name="handle"/> without allocating.</summary>
    public AssetLoadState GetState(AssetHandle<T> handle)
    {
        if (!handle.IsValid)
            return AssetLoadState.Unloaded;

        lock (_sync)
        {
            if (_disposed || !IsValidHandleLocked(handle))
                return AssetLoadState.Unloaded;
            return _slots[handle.Index].State;
        }
    }

    /// <summary>Returns the monotonic content version of <paramref name="handle"/> (incremented on initial load and hot-reload).</summary>
    public long GetVersion(AssetHandle<T> handle)
    {
        if (!handle.IsValid)
            return 0;

        lock (_sync)
        {
            if (_disposed || !IsValidHandleLocked(handle))
                return 0;
            return _slots[handle.Index].Version;
        }
    }

    /// <summary>Resolves a ready asset by handle without allocating.</summary>
    public bool TryGet(AssetHandle<T> handle, [NotNullWhen(true)] out T? asset)
    {
        if (!handle.IsValid)
        {
            asset = null;
            return false;
        }

        lock (_sync)
        {
            if (_disposed || !IsValidHandleLocked(handle))
            {
                asset = null;
                return false;
            }

            ref var slot = ref _slots[handle.Index];
            if (slot.State == AssetLoadState.Ready && slot.Asset is not null)
            {
                asset = slot.Asset;
                return true;
            }

            asset = null;
            return false;
        }
    }

    /// <summary>Looks up a handle by key without changing its reference count.</summary>
    public bool TryFindHandle(string key, out AssetHandle<T> handle)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        lock (_sync)
        {
            if (!_disposed && _keyToSlot.TryGetValue(key, out var index))
            {
                handle = new AssetHandle<T>((uint)index, _slots[index].Generation);
                return true;
            }
        }

        handle = AssetHandle<T>.Invalid;
        return false;
    }

    /// <summary>Returns diagnostic metadata for a valid handle.</summary>
    public bool TryGetInfo(AssetHandle<T> handle, out AssetRecordInfo info)
    {
        if (!handle.IsValid)
        {
            info = default;
            return false;
        }

        lock (_sync)
        {
            if (_disposed || !IsValidHandleLocked(handle))
            {
                info = default;
                return false;
            }

            ref var slot = ref _slots[handle.Index];
            info = new AssetRecordInfo(slot.Key ?? string.Empty, slot.State, slot.RefCount, slot.Version, slot.Error?.Message);
            return true;
        }
    }

    /// <summary>
    /// Hot-reloads an existing asset in place, keeping all live handles valid, incrementing <see cref="GetVersion"/>,
    /// and disposing the previous instance if it implements <see cref="IDisposable"/>.
    /// </summary>
    public bool Reload(string key, Func<string, T> loader)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(loader);

        int slotIndex;
        uint generation;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_keyToSlot.TryGetValue(key, out slotIndex) || _slots[slotIndex].State == AssetLoadState.Loading)
                return false;
            generation = _slots[slotIndex].Generation;
        }

        var replacement = loader(key) ?? throw new InvalidOperationException($"Asset loader returned null for '{key}'.");
        var writeTicks = TryGetFileWriteTicksUtc(key);
        IDisposable? previousDisposable = null;
        var applied = false;

        lock (_sync)
        {
            if (!_disposed && slotIndex < _slotCount && _slots[slotIndex].Generation == generation)
            {
                ref var slot = ref _slots[slotIndex];
                if (!ReferenceEquals(slot.Asset, replacement))
                    previousDisposable = slot.Asset as IDisposable;
                slot.Asset = replacement;
                slot.State = AssetLoadState.Ready;
                slot.Version++;
                slot.LastWriteTicksUtc = writeTicks;
                slot.Error = null;
                applied = true;
            }
            else
            {
                previousDisposable = replacement as IDisposable;
            }
        }

        previousDisposable?.Dispose();
        return applied;
    }

    /// <summary>
    /// Checks whether the backing file at <paramref name="filePath"/> changed since the last load and reloads in place if so.
    /// </summary>
    public bool TryReloadIfModified(string key, string filePath, Func<string, T> loader)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(loader);

        var currentTicks = TryGetFileWriteTicksUtc(filePath);
        if (currentTicks == 0)
            return false;

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_keyToSlot.TryGetValue(key, out var slotIndex))
                return false;
            if (_slots[slotIndex].LastWriteTicksUtc == currentTicks)
                return false;
        }

        var reloaded = Reload(key, loader);
        if (reloaded)
        {
            lock (_sync)
            {
                if (!_disposed && _keyToSlot.TryGetValue(key, out var slotIndex))
                    _slots[slotIndex].LastWriteTicksUtc = currentTicks;
            }
        }
        return reloaded;
    }

    public void Dispose()
    {
        List<IDisposable>? disposables = null;
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;

            for (var i = 0; i < _slotCount; i++)
            {
                if (_slots[i].Asset is IDisposable d)
                {
                    disposables ??= [];
                    disposables.Add(d);
                }
                _slots[i] = default;
            }

            _keyToSlot.Clear();
            _freeSlots.Clear();
            _slotCount = 0;
        }

        if (disposables is not null)
        {
            foreach (var d in disposables)
                d.Dispose();
        }
    }

    private async Task LoadIntoSlotAsync(
        AssetHandle<T> handle,
        string key,
        Func<string, CancellationToken, Task<T>> loader,
        CancellationToken cancellationToken,
        TaskCompletionSource<Exception?> completion)
    {
        try
        {
            var loaded = await loader(key, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Async asset loader returned null for '{key}'.");
            CompleteLoad(handle, key, loaded, completion);
        }
        catch (Exception ex)
        {
            FailLoad(handle, ex, completion);
        }
    }

    private TaskCompletionSource<Exception?> StartLoadLocked(string key, out AssetHandle<T> handle)
    {
        var completion = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var index = AllocateSlotLocked(key);
        ref var slot = ref _slots[index];
        slot.State = AssetLoadState.Loading;
        slot.RefCount = 1;
        slot.LoadCompletion = completion;
        handle = new AssetHandle<T>((uint)index, slot.Generation);
        return completion;
    }

    private void CompleteLoad(AssetHandle<T> handle, string key, T asset, TaskCompletionSource<Exception?> completion)
    {
        var writeTicks = TryGetFileWriteTicksUtc(key);
        lock (_sync)
        {
            if (!_disposed && IsValidHandleLocked(handle))
            {
                ref var slot = ref _slots[handle.Index];
                slot.Asset = asset;
                slot.State = AssetLoadState.Ready;
                slot.Version++;
                slot.LastWriteTicksUtc = writeTicks;
                slot.LoadCompletion = null;
                completion.SetResult(null);
                return;
            }
        }

        (asset as IDisposable)?.Dispose();
        completion.SetResult(null);
    }

    private void FailLoad(AssetHandle<T> handle, Exception error, TaskCompletionSource<Exception?> completion)
    {
        lock (_sync)
        {
            if (!_disposed && IsValidHandleLocked(handle))
            {
                ref var slot = ref _slots[handle.Index];
                slot.State = AssetLoadState.Failed;
                slot.Error = error;
                slot.LoadCompletion = null;
            }
            completion.SetResult(error);
        }
    }

    private int AllocateSlotLocked(string key)
    {
        int index;
        if (_freeSlots.Count > 0)
        {
            index = _freeSlots.Pop();
            if (_slots[index].Generation == 0)
                _slots[index].Generation = 1;
        }
        else
        {
            if (_slotCount == _slots.Length)
                Array.Resize(ref _slots, _slots.Length * 2);
            index = _slotCount++;
            _slots[index].Generation = 1;
        }

        _slots[index].Key = key;
        _slots[index].Asset = null;
        _slots[index].Error = null;
        _slots[index].Version = 0;
        _slots[index].LastWriteTicksUtc = 0;
        _keyToSlot.Add(key, index);
        return index;
    }

    private bool IsValidHandleLocked(AssetHandle<T> handle) =>
        handle.Index < (uint)_slotCount &&
        _slots[handle.Index].Generation == handle.Generation &&
        _slots[handle.Index].RefCount > 0;

    private static uint NextGeneration(uint generation) => generation == uint.MaxValue ? 1u : generation + 1u;

    private static long TryGetFileWriteTicksUtc(string path) =>
        File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks : 0;
}
