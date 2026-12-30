using Smoke.Graphics.Abstractions;
using System.Runtime.CompilerServices;

namespace Smoke.Hosting;

/// <summary>Lifecycle state of a slot inside a <see cref="SceneResidencyController"/>.</summary>
public enum ResidentSceneState : byte
{
    Empty = 0,
    Preparing = 1,
    Prepared = 2,
    Active = 3,
    Unloading = 4,
    Faulted = 5
}

/// <summary>Policy applied by <see cref="SceneResidencyController.Replace"/> when keeping source and target resident simultaneously would exceed batch capacity.</summary>
public enum ResidencyBudgetOverflowPolicy : byte
{
    /// <summary>Reject the transition before modifying the active source scene.</summary>
    Reject = 0,

    /// <summary>Unload the source scene before committing the target scene (explicit low-memory transition).</summary>
    EvictSourceFirst = 1
}

/// <summary>Generational handle identifying one resident scene slot owned by a <see cref="SceneResidencyController"/>.</summary>
public readonly struct ResidentSceneHandle : IEquatable<ResidentSceneHandle>
{
    internal SceneResidencyController? Owner { get; }
    internal int Slot { get; }
    internal uint Generation { get; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ResidentSceneHandle(SceneResidencyController owner, int slot, uint generation) =>
        (Owner, Slot, Generation) = (owner, slot, generation);

    public bool IsValid => Owner is not null && Generation != 0;

    public bool Equals(ResidentSceneHandle other) =>
        ReferenceEquals(Owner, other.Owner) && Slot == other.Slot && Generation == other.Generation;

    public override bool Equals(object? obj) => obj is ResidentSceneHandle other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(RuntimeHelpers.GetHashCode(Owner), Slot, Generation);
    public static bool operator ==(ResidentSceneHandle left, ResidentSceneHandle right) => left.Equals(right);
    public static bool operator !=(ResidentSceneHandle left, ResidentSceneHandle right) => !left.Equals(right);
}

/// <summary>Consumer-built CPU scene payload ready to be committed to a renderer.</summary>
public sealed class PreparedScene
{
    public PreparedScene(GameScene scene, SceneLayerController? layers = null, Action? onUnload = null)
    {
        ArgumentNullException.ThrowIfNull(scene);
        Scene = scene;
        Layers = layers;
        OnUnload = onUnload;
    }

    public GameScene Scene { get; }
    public SceneLayerController? Layers { get; }
    internal Action? OnUnload { get; }
}

/// <summary>
/// Opt-in multi-scene residency controller that manages independent <see cref="GameScene"/> instances
/// (persistent and additive areas) with generational handles, off-tick CPU preparation, atomic frame-boundary
/// commit/replace, batch-budget enforcement, and safe deferred GPU resource retirement.
/// </summary>
public sealed class SceneResidencyController
{
    private struct SlotRecord
    {
        public uint Generation;
        public ResidentSceneState State;
        public string? SceneId;
        public bool IsPersistent;
        public GameScene? Scene;
        public SceneLayerController? Layers;
        public Action? OnUnload;
        public int RegisteredBatchCount;
        public CancellationTokenSource? PrepareCts;
        public Exception? LastError;
    }

    private readonly SlotRecord[] _slots;
    private readonly int[] _activeSlotIndices;
    private readonly Dictionary<string, int> _activeOrPreparingById = new(StringComparer.Ordinal);
    private int _activeCount;
    private int _occupiedCount;
    private int _totalRegisteredBatches;
    private bool _disposed;

    public SceneResidencyController(int maxResidentScenes = 16, int maxTotalBatches = int.MaxValue)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxResidentScenes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTotalBatches);

        _slots = new SlotRecord[maxResidentScenes];
        _activeSlotIndices = new int[maxResidentScenes];
        MaxResidentScenes = maxResidentScenes;
        MaxTotalBatches = maxTotalBatches;
    }

    public int MaxResidentScenes { get; }
    public int MaxTotalBatches { get; }
    public int ActiveCount => _activeCount;
    public int OccupiedCount => _occupiedCount;
    public int TotalRegisteredBatches => _totalRegisteredBatches;

    public bool IsHandleValid(ResidentSceneHandle handle) => TryGetSlot(handle, out _);

    public ResidentSceneState GetState(ResidentSceneHandle handle) =>
        TryGetSlot(handle, out int slot) ? _slots[slot].State : ResidentSceneState.Empty;

    public bool TryGetScene(ResidentSceneHandle handle, out GameScene? scene)
    {
        if (TryGetSlot(handle, out int slot) && _slots[slot].Scene is { } s)
        {
            scene = s;
            return true;
        }
        scene = null;
        return false;
    }

    public bool TryGetLayers(ResidentSceneHandle handle, out SceneLayerController? layers)
    {
        if (TryGetSlot(handle, out int slot) && _slots[slot].Layers is { } l)
        {
            layers = l;
            return true;
        }
        layers = null;
        return false;
    }

    public bool TryGetError(ResidentSceneHandle handle, out Exception? error)
    {
        if (TryGetSlot(handle, out int slot) && _slots[slot].LastError is { } ex)
        {
            error = ex;
            return true;
        }
        error = null;
        return false;
    }

    public bool TryFindById(string sceneId, out ResidentSceneHandle handle)
    {
        if (!string.IsNullOrEmpty(sceneId) && _activeOrPreparingById.TryGetValue(sceneId, out int slot))
        {
            handle = new ResidentSceneHandle(this, slot, _slots[slot].Generation);
            return true;
        }
        handle = default;
        return false;
    }

    /// <summary>Registers a synchronously built scene in <see cref="ResidentSceneState.Prepared"/> state without touching the renderer.</summary>
    public ResidentSceneHandle Prepare(string sceneId, PreparedScene prepared, bool isPersistent = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sceneId);
        ArgumentNullException.ThrowIfNull(prepared);

        if (_activeOrPreparingById.ContainsKey(sceneId))
            throw new InvalidOperationException($"Scene '{sceneId}' is already preparing or resident.");

        int slot = AllocateSlot();
        prepared.Scene.Seal();
        ref var rec = ref _slots[slot];
        rec.Generation = NextGeneration(rec.Generation);
        rec.State = ResidentSceneState.Prepared;
        rec.SceneId = sceneId;
        rec.IsPersistent = isPersistent;
        rec.Scene = prepared.Scene;
        rec.Layers = prepared.Layers;
        rec.OnUnload = prepared.OnUnload;
        rec.RegisteredBatchCount = 0;
        rec.PrepareCts = null;
        rec.LastError = null;

        _activeOrPreparingById.Add(sceneId, slot);
        _occupiedCount++;
        return new ResidentSceneHandle(this, slot, rec.Generation);
    }

    /// <summary>
    /// Runs consumer CPU scene preparation asynchronously off-tick, transitioning the slot from
    /// <see cref="ResidentSceneState.Preparing"/> to <see cref="ResidentSceneState.Prepared"/>.
    /// Cancelled or late completions never publish state into reused or unloaded slots.
    /// </summary>
    public async ValueTask<ResidentSceneHandle> PrepareAsync(
        string sceneId,
        Func<CancellationToken, ValueTask<PreparedScene>> prepareData,
        bool isPersistent = false,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sceneId);
        ArgumentNullException.ThrowIfNull(prepareData);
        cancellationToken.ThrowIfCancellationRequested();

        if (_activeOrPreparingById.ContainsKey(sceneId))
            throw new InvalidOperationException($"Scene '{sceneId}' is already preparing or resident.");

        int slot = AllocateSlot();
        uint generation = NextGeneration(_slots[slot].Generation);
        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        ref var rec = ref _slots[slot];
        rec.Generation = generation;
        rec.State = ResidentSceneState.Preparing;
        rec.SceneId = sceneId;
        rec.IsPersistent = isPersistent;
        rec.Scene = null;
        rec.Layers = null;
        rec.OnUnload = null;
        rec.RegisteredBatchCount = 0;
        rec.PrepareCts = linkedCts;
        rec.LastError = null;

        _activeOrPreparingById.Add(sceneId, slot);
        _occupiedCount++;
        var handle = new ResidentSceneHandle(this, slot, generation);

        var token = linkedCts.Token;
        PreparedScene? prepared = null;
        try
        {
            prepared = await prepareData(token).ConfigureAwait(false);
            ArgumentNullException.ThrowIfNull(prepared);
            token.ThrowIfCancellationRequested();
            prepared.Scene.Seal();
        }
        catch (OperationCanceledException)
        {
            prepared?.OnUnload?.Invoke();
            ReleaseIfStillOwned(slot, generation, ResidentSceneState.Empty, error: null);
            throw;
        }
        catch (Exception ex)
        {
            if (IsSlotStillOwned(slot, generation))
            {
                ref var slotRef = ref _slots[slot];
                slotRef.State = ResidentSceneState.Faulted;
                slotRef.LastError = ex;
                slotRef.PrepareCts?.Dispose();
                slotRef.PrepareCts = null;
            }
            throw;
        }

        // Guard against late completion after unload, cancel, or controller disposal.
        if (_disposed || !IsSlotStillOwned(slot, generation) || _slots[slot].State != ResidentSceneState.Preparing)
        {
            prepared.OnUnload?.Invoke();
            throw new OperationCanceledException("Scene preparation completed after the slot was cancelled or unloaded.");
        }

        ref var commitSlot = ref _slots[slot];
        commitSlot.Scene = prepared.Scene;
        commitSlot.Layers = prepared.Layers;
        commitSlot.OnUnload = prepared.OnUnload;
        commitSlot.State = ResidentSceneState.Prepared;
        commitSlot.PrepareCts?.Dispose();
        commitSlot.PrepareCts = null;
        return handle;
    }

    /// <summary>
    /// Commits a <see cref="ResidentSceneState.Prepared"/> scene to <paramref name="renderer"/> on the renderer thread.
    /// Uses additive registration so active camera and other scenes remain untouched.
    /// </summary>
    public void Commit(ResidentSceneHandle handle, IViewportRenderer renderer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(renderer);
        int slot = RequireSlot(handle, nameof(handle));
        ref var rec = ref _slots[slot];
        if (rec.State != ResidentSceneState.Prepared || rec.Scene is null)
            throw new InvalidOperationException($"Cannot commit scene in state {rec.State}.");

        int requiredBatches = rec.Scene.BatchCount;
        if ((long)_totalRegisteredBatches + requiredBatches > MaxTotalBatches)
            throw new InvalidOperationException(
                $"Committing scene '{rec.SceneId}' ({requiredBatches} batches) would exceed MaxTotalBatches ({MaxTotalBatches}; current={_totalRegisteredBatches}).");

        try
        {
            rec.Scene.InitializeAdditive(renderer);
        }
        catch (Exception ex)
        {
            rec.State = ResidentSceneState.Faulted;
            rec.LastError = ex;
            throw;
        }

        rec.RegisteredBatchCount = requiredBatches;
        _totalRegisteredBatches += requiredBatches;
        rec.State = ResidentSceneState.Active;
        _activeSlotIndices[_activeCount++] = slot;
    }

    /// <summary>
    /// Atomically replaces an active non-persistent <paramref name="source"/> scene with a prepared
    /// <paramref name="preparedTarget"/> scene on the renderer thread.
    /// Under <see cref="ResidencyBudgetOverflowPolicy.Reject"/>, commits target before unloading source
    /// so no blank frame occurs and source remains intact if target fails.
    /// </summary>
    public void Replace(
        ResidentSceneHandle source,
        ResidentSceneHandle preparedTarget,
        IViewportRenderer renderer,
        ResidencyBudgetOverflowPolicy overflowPolicy = ResidencyBudgetOverflowPolicy.Reject)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(renderer);
        int sourceSlot = RequireSlot(source, nameof(source));
        int targetSlot = RequireSlot(preparedTarget, nameof(preparedTarget));
        if (sourceSlot == targetSlot)
            throw new ArgumentException("Source and target handles refer to the same resident scene.", nameof(preparedTarget));

        ref var src = ref _slots[sourceSlot];
        ref var dst = ref _slots[targetSlot];
        if (src.State != ResidentSceneState.Active)
            throw new InvalidOperationException($"Source scene must be Active to replace (was {src.State}).");
        if (src.IsPersistent)
            throw new InvalidOperationException($"Cannot replace persistent scene '{src.SceneId}'.");
        if (dst.State != ResidentSceneState.Prepared || dst.Scene is null)
            throw new InvalidOperationException($"Target scene must be Prepared to replace (was {dst.State}).");

        int targetBatches = dst.Scene.BatchCount;
        bool fitsSimultaneously = (long)_totalRegisteredBatches + targetBatches <= MaxTotalBatches;

        if (!fitsSimultaneously)
        {
            if (overflowPolicy == ResidencyBudgetOverflowPolicy.Reject)
            {
                throw new InvalidOperationException(
                    $"Replacing '{src.SceneId}' with '{dst.SceneId}' requires {targetBatches} additional batches simultaneously, exceeding MaxTotalBatches ({MaxTotalBatches}).");
            }

            long batchesAfterEvict = (long)_totalRegisteredBatches - src.RegisteredBatchCount + targetBatches;
            if (batchesAfterEvict > MaxTotalBatches)
            {
                throw new InvalidOperationException(
                    $"Target scene '{dst.SceneId}' ({targetBatches} batches) exceeds MaxTotalBatches ({MaxTotalBatches}) even after evicting '{src.SceneId}'.");
            }

            Unload(source, renderer);
            Commit(preparedTarget, renderer);
            return;
        }

        // Commit target first so source remains usable if target fails and no blank frame occurs.
        Commit(preparedTarget, renderer);
        Unload(source, renderer);
    }

    /// <summary>
    /// Unloads a scene (whether Preparing, Prepared, Active, or Faulted), retiring its GPU batches via
    /// normal deferred retirement and clearing all managed references so GC can reclaim exclusive data.
    /// Returns <see langword="false"/> if the handle is already stale/unloaded.
    /// </summary>
    public bool Unload(ResidentSceneHandle handle, IViewportRenderer? renderer = null)
    {
        if (!TryGetSlot(handle, out int slot))
            return false;

        ref var rec = ref _slots[slot];
        if (rec.State == ResidentSceneState.Unloading || rec.State == ResidentSceneState.Empty)
            return false;

        var previousState = rec.State;
        rec.State = ResidentSceneState.Unloading;

        if (rec.PrepareCts is { } cts)
        {
            rec.PrepareCts = null;
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }

        if (previousState == ResidentSceneState.Active)
            RemoveActiveSlotIndex(slot);

        var scene = rec.Scene;
        var onUnload = rec.OnUnload;
        var sceneId = rec.SceneId;
        int registeredBatches = rec.RegisteredBatchCount;

        // Clear all managed references before releasing slot.
        rec.Scene = null;
        rec.Layers = null;
        rec.OnUnload = null;
        rec.SceneId = null;
        rec.IsPersistent = false;
        rec.RegisteredBatchCount = 0;
        rec.LastError = null;
        rec.State = ResidentSceneState.Empty;
        rec.Generation = NextGeneration(rec.Generation);

        if (sceneId is not null)
            _activeOrPreparingById.Remove(sceneId);
        _occupiedCount--;
        _totalRegisteredBatches = Math.Max(0, _totalRegisteredBatches - registeredBatches);

        try
        {
            if (scene is not null && scene.IsAttachedToRenderer && renderer is not null)
                scene.ReleaseRendererResources(renderer);
        }
        finally
        {
            onUnload?.Invoke();
        }

        return true;
    }

    /// <summary>
    /// Unloads all non-persistent scenes, preserving persistent scenes intact.
    /// </summary>
    public int UnloadNonPersistent(IViewportRenderer? renderer = null)
    {
        int count = 0;
        for (int i = 0; i < _slots.Length; i++)
        {
            if (_slots[i].State != ResidentSceneState.Empty && !_slots[i].IsPersistent)
            {
                if (Unload(new ResidentSceneHandle(this, i, _slots[i].Generation), renderer))
                    count++;
            }
        }
        return count;
    }

    /// <summary>
    /// Re-attaches all currently <see cref="ResidentSceneState.Active"/> scenes to a newly recreated renderer.
    /// </summary>
    public void ReattachToRenderer(IViewportRenderer newRenderer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(newRenderer);

        _totalRegisteredBatches = 0;
        for (int i = 0; i < _activeCount; i++)
        {
            int slot = _activeSlotIndices[i];
            ref var rec = ref _slots[slot];
            if (rec.Scene is { } scene)
            {
                scene.InitializeAdditive(newRenderer);
                rec.RegisteredBatchCount = scene.BatchCount;
                _totalRegisteredBatches += rec.RegisteredBatchCount;
            }
        }
    }

    /// <summary>
    /// Draws dirty updates for all <see cref="ResidentSceneState.Active"/> scenes without allocations.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void DrawActive(IViewportRenderer renderer)
    {
        int count = _activeCount;
        var indices = _activeSlotIndices;
        var slots = _slots;
        for (int i = 0; i < count; i++)
        {
            slots[indices[i]].Scene!.Draw(renderer);
        }
    }

    /// <summary>
    /// Unloads all resident and preparing scenes cleanly. Safe to call repeatedly.
    /// </summary>
    public void Shutdown(IViewportRenderer? renderer = null)
    {
        if (_disposed)
            return;
        _disposed = true;

        for (int i = 0; i < _slots.Length; i++)
        {
            if (_slots[i].State != ResidentSceneState.Empty)
                Unload(new ResidentSceneHandle(this, i, _slots[i].Generation), renderer);
        }
    }

    private int AllocateSlot()
    {
        for (int i = 0; i < _slots.Length; i++)
        {
            if (_slots[i].State == ResidentSceneState.Empty)
                return i;
        }
        throw new InvalidOperationException($"SceneResidencyController capacity ({MaxResidentScenes}) reached.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryGetSlot(ResidentSceneHandle handle, out int slot)
    {
        if (ReferenceEquals(handle.Owner, this) &&
            (uint)handle.Slot < (uint)_slots.Length &&
            handle.Generation != 0 &&
            _slots[handle.Slot].Generation == handle.Generation &&
            _slots[handle.Slot].State != ResidentSceneState.Empty)
        {
            slot = handle.Slot;
            return true;
        }
        slot = -1;
        return false;
    }

    private int RequireSlot(ResidentSceneHandle handle, string paramName)
    {
        if (!TryGetSlot(handle, out int slot))
            throw new ArgumentException("Expected a valid resident scene handle owned by this controller.", paramName);
        return slot;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsSlotStillOwned(int slot, uint generation) =>
        _slots[slot].Generation == generation && _slots[slot].State != ResidentSceneState.Empty;

    private void ReleaseIfStillOwned(int slot, uint generation, ResidentSceneState targetState, Exception? error)
    {
        if (!IsSlotStillOwned(slot, generation))
            return;

        ref var rec = ref _slots[slot];
        if (rec.PrepareCts is { } cts)
        {
            rec.PrepareCts = null;
            cts.Dispose();
        }
        if (rec.SceneId is not null)
            _activeOrPreparingById.Remove(rec.SceneId);
        rec.SceneId = null;
        rec.Scene = null;
        rec.Layers = null;
        rec.OnUnload = null;
        rec.IsPersistent = false;
        rec.RegisteredBatchCount = 0;
        rec.LastError = error;
        rec.State = targetState;
        rec.Generation = NextGeneration(rec.Generation);
        _occupiedCount--;
    }

    private void RemoveActiveSlotIndex(int slot)
    {
        for (int i = 0; i < _activeCount; i++)
        {
            if (_activeSlotIndices[i] == slot)
            {
                // Preserve deterministic order of remaining active scenes.
                for (int j = i + 1; j < _activeCount; j++)
                    _activeSlotIndices[j - 1] = _activeSlotIndices[j];
                _activeCount--;
                return;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint NextGeneration(uint current)
    {
        uint next = unchecked(current + 1u);
        return next == 0u ? 1u : next;
    }
}
