using Smoke.Graphics.Abstractions;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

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
/// commit/replace, batch-budget enforcement, renderer ownership enforcement, and safe deferred GPU resource retirement.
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
        public IViewportRenderer? OwnerRenderer;
        public int RegisteredBatchCount;
        public CancellationTokenSource? PrepareCts;
        public Exception? LastError;
    }

    private readonly Lock _sync = new();
    private readonly SlotRecord[] _slots;
    private readonly int[] _activeSlotIndices;
    private readonly GameScene?[] _drawScratch;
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
        _drawScratch = new GameScene?[maxResidentScenes];
        MaxResidentScenes = maxResidentScenes;
        MaxTotalBatches = maxTotalBatches;
    }

    public int MaxResidentScenes { get; }
    /// <summary>The limit checked when a scene is committed or replaced. Batches that a resident scene creates later do not count.</summary>
    public int MaxTotalBatches { get; }
    public int ActiveCount { get { lock (_sync) return _activeCount; } }
    public int OccupiedCount { get { lock (_sync) return _occupiedCount; } }
    public int TotalRegisteredBatches { get { lock (_sync) return _totalRegisteredBatches; } }

    public bool IsHandleValid(ResidentSceneHandle handle)
    {
        lock (_sync)
            return TryGetSlotUnsafe(handle, out _);
    }

    public ResidentSceneState GetState(ResidentSceneHandle handle)
    {
        lock (_sync)
            return TryGetSlotUnsafe(handle, out int slot) ? _slots[slot].State : ResidentSceneState.Empty;
    }

    public bool TryGetScene(ResidentSceneHandle handle, out GameScene? scene)
    {
        lock (_sync)
        {
            if (TryGetSlotUnsafe(handle, out int slot) && _slots[slot].Scene is { } s)
            {
                scene = s;
                return true;
            }
        }
        scene = null;
        return false;
    }

    public bool TryGetLayers(ResidentSceneHandle handle, out SceneLayerController? layers)
    {
        lock (_sync)
        {
            if (TryGetSlotUnsafe(handle, out int slot) && _slots[slot].Layers is { } l)
            {
                layers = l;
                return true;
            }
        }
        layers = null;
        return false;
    }

    public bool TryGetError(ResidentSceneHandle handle, out Exception? error)
    {
        lock (_sync)
        {
            if (TryGetSlotUnsafe(handle, out int slot) && _slots[slot].LastError is { } ex)
            {
                error = ex;
                return true;
            }
        }
        error = null;
        return false;
    }

    public bool TryFindById(string sceneId, out ResidentSceneHandle handle)
    {
        if (!string.IsNullOrEmpty(sceneId))
        {
            lock (_sync)
            {
                if (_activeOrPreparingById.TryGetValue(sceneId, out int slot))
                {
                    handle = new ResidentSceneHandle(this, slot, _slots[slot].Generation);
                    return true;
                }
            }
        }
        handle = default;
        return false;
    }

    /// <summary>Registers a synchronously built scene in <see cref="ResidentSceneState.Prepared"/> state without touching the renderer.</summary>
    public ResidentSceneHandle Prepare(string sceneId, PreparedScene prepared, bool isPersistent = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sceneId);
        ArgumentNullException.ThrowIfNull(prepared);

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_activeOrPreparingById.ContainsKey(sceneId))
                throw new InvalidOperationException($"Scene '{sceneId}' is already preparing or resident.");

            int slot = AllocateSlotUnsafe();
            prepared.Scene.Seal();
            ref var rec = ref _slots[slot];
            rec.Generation = NextGeneration(rec.Generation);
            rec.State = ResidentSceneState.Prepared;
            rec.SceneId = sceneId;
            rec.IsPersistent = isPersistent;
            rec.Scene = prepared.Scene;
            rec.Layers = prepared.Layers;
            rec.OnUnload = prepared.OnUnload;
            rec.OwnerRenderer = null;
            rec.RegisteredBatchCount = 0;
            rec.PrepareCts = null;
            rec.LastError = null;

            _activeOrPreparingById.Add(sceneId, slot);
            _occupiedCount++;
            return new ResidentSceneHandle(this, slot, rec.Generation);
        }
    }

    /// <summary>
    /// Runs consumer CPU scene preparation asynchronously off-tick, transitioning the slot from
    /// <see cref="ResidentSceneState.Preparing"/> to <see cref="ResidentSceneState.Prepared"/>.
    /// Cancelled or late completions never publish state into reused or unloaded slots.
    /// </summary>
    public ValueTask<ResidentSceneHandle> PrepareAsync(
        string sceneId,
        Func<CancellationToken, ValueTask<PreparedScene>> prepareData,
        bool isPersistent = false,
        CancellationToken cancellationToken = default)
    {
        var (_, task) = BeginPrepareAsync(sceneId, prepareData, isPersistent, cancellationToken);
        return new ValueTask<ResidentSceneHandle>(task);
    }

    /// <summary>
    /// Atomically reserves a slot and starts asynchronous CPU scene preparation, returning the exact
    /// generational <see cref="ResidentSceneHandle"/> owned by this operation before any await.
    /// Throws synchronously without reserving a slot if disposed, cancelled, duplicate, or at capacity.
    /// </summary>
    internal (ResidentSceneHandle ReservedHandle, Task<ResidentSceneHandle> Completion) BeginPrepareAsync(
        string sceneId,
        Func<CancellationToken, ValueTask<PreparedScene>> prepareData,
        bool isPersistent,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sceneId);
        ArgumentNullException.ThrowIfNull(prepareData);
        cancellationToken.ThrowIfCancellationRequested();

        ResidentSceneHandle handle;
        CancellationTokenSource linkedCts;

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_activeOrPreparingById.ContainsKey(sceneId))
                throw new InvalidOperationException($"Scene '{sceneId}' is already preparing or resident.");

            int slot = AllocateSlotUnsafe();
            uint generation = NextGeneration(_slots[slot].Generation);
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            ref var rec = ref _slots[slot];
            rec.Generation = generation;
            rec.State = ResidentSceneState.Preparing;
            rec.SceneId = sceneId;
            rec.IsPersistent = isPersistent;
            rec.Scene = null;
            rec.Layers = null;
            rec.OnUnload = null;
            rec.OwnerRenderer = null;
            rec.RegisteredBatchCount = 0;
            rec.PrepareCts = linkedCts;
            rec.LastError = null;

            _activeOrPreparingById.Add(sceneId, slot);
            _occupiedCount++;
            handle = new ResidentSceneHandle(this, slot, generation);
        }

        return (handle, CompletePrepareAsync(handle, linkedCts, prepareData));
    }

    private async Task<ResidentSceneHandle> CompletePrepareAsync(
        ResidentSceneHandle handle,
        CancellationTokenSource linkedCts,
        Func<CancellationToken, ValueTask<PreparedScene>> prepareData)
    {
        int slot = handle.Slot;
        uint generation = handle.Generation;
        var token = linkedCts.Token;
        PreparedScene? prepared = null;

        try
        {
            try
            {
                prepared = await prepareData(token).ConfigureAwait(false);
                ArgumentNullException.ThrowIfNull(prepared);
                token.ThrowIfCancellationRequested();
                prepared.Scene.Seal();
            }
            catch (OperationCanceledException)
            {
                ReleaseIfStillOwned(slot, generation);
                prepared?.OnUnload?.Invoke();
                throw;
            }
            catch (Exception ex)
            {
                lock (_sync)
                {
                    if (IsSlotStillOwnedUnsafe(slot, generation) && _slots[slot].State == ResidentSceneState.Preparing)
                    {
                        ref var slotRef = ref _slots[slot];
                        slotRef.State = ResidentSceneState.Faulted;
                        slotRef.LastError = ex;
                        slotRef.PrepareCts = null;
                    }
                }
                prepared?.OnUnload?.Invoke();
                throw;
            }

            // Guard against late completion after unload, cancel, or controller disposal.
            bool published = false;
            lock (_sync)
            {
                if (!_disposed && IsSlotStillOwnedUnsafe(slot, generation) && _slots[slot].State == ResidentSceneState.Preparing)
                {
                    ref var commitSlot = ref _slots[slot];
                    commitSlot.Scene = prepared.Scene;
                    commitSlot.Layers = prepared.Layers;
                    commitSlot.OnUnload = prepared.OnUnload;
                    commitSlot.State = ResidentSceneState.Prepared;
                    commitSlot.PrepareCts = null;
                    published = true;
                }
            }

            if (!published)
            {
                prepared.OnUnload?.Invoke();
                throw new OperationCanceledException("Scene preparation completed after the slot was cancelled or unloaded.");
            }

            return handle;
        }
        finally
        {
            linkedCts.Dispose();
        }
    }

    /// <summary>
    /// Commits a <see cref="ResidentSceneState.Prepared"/> scene to <paramref name="renderer"/> on the renderer thread.
    /// Uses additive registration so active camera and other scenes remain untouched.
    /// </summary>
    public void Commit(ResidentSceneHandle handle, IViewportRenderer renderer)
    {
        ArgumentNullException.ThrowIfNull(renderer);

        int slot;
        GameScene scene;
        int requiredBatches;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            slot = RequireSlotUnsafe(handle, nameof(handle));
            ref var rec = ref _slots[slot];
            if (rec.State != ResidentSceneState.Prepared || rec.Scene is null)
                throw new InvalidOperationException($"Cannot commit scene in state {rec.State}.");

            requiredBatches = rec.Scene.BatchCount;
            if ((long)_totalRegisteredBatches + requiredBatches > MaxTotalBatches)
                throw new InvalidOperationException(
                    $"Committing scene '{rec.SceneId}' ({requiredBatches} batches) would exceed MaxTotalBatches ({MaxTotalBatches}; current={_totalRegisteredBatches}).");

            scene = rec.Scene;
        }

        try
        {
            scene.InitializeAdditive(renderer);
        }
        catch (Exception ex)
        {
            lock (_sync)
            {
                if (IsSlotStillOwnedUnsafe(slot, handle.Generation))
                {
                    ref var rec = ref _slots[slot];
                    rec.State = ResidentSceneState.Faulted;
                    rec.LastError = ex;
                    rec.OwnerRenderer = null;
                }
            }
            throw;
        }

        lock (_sync)
        {
            if (!_disposed && IsSlotStillOwnedUnsafe(slot, handle.Generation) && _slots[slot].State == ResidentSceneState.Prepared)
            {
                ref var rec = ref _slots[slot];
                rec.OwnerRenderer = renderer;
                rec.RegisteredBatchCount = requiredBatches;
                _totalRegisteredBatches += requiredBatches;
                rec.State = ResidentSceneState.Active;
                _activeSlotIndices[_activeCount++] = slot;
                return;
            }
        }

        // Slot was concurrently unloaded or controller disposed while committing; release resources cleanly.
        scene.ReleaseRendererResources(renderer);
        throw new InvalidOperationException("Scene slot was unloaded or disposed before commit completed.");
    }

    /// <summary>
    /// Atomically replaces an active non-persistent <paramref name="source"/> scene with a prepared
    /// <paramref name="preparedTarget"/> scene on the renderer thread.
    /// Under <see cref="ResidencyBudgetOverflowPolicy.Reject"/>, commits target before unloading source
    /// so no blank frame occurs and source remains intact if target fails.
    /// Rejects before any mutation if <paramref name="source"/> is attached to a different renderer.
    /// </summary>
    public void Replace(
        ResidentSceneHandle source,
        ResidentSceneHandle preparedTarget,
        IViewportRenderer renderer,
        ResidencyBudgetOverflowPolicy overflowPolicy = ResidencyBudgetOverflowPolicy.Reject)
    {
        var error = ReplaceCore(source, preparedTarget, renderer, overflowPolicy);
        if (error is not null)
            ExceptionDispatchInfo.Capture(error).Throw();
    }

    internal Exception? ReplaceCore(ResidentSceneHandle source, ResidentSceneHandle preparedTarget,
        IViewportRenderer renderer, ResidencyBudgetOverflowPolicy overflowPolicy)
    {
        ArgumentNullException.ThrowIfNull(renderer);

        bool fitsSimultaneously;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            int sourceSlot = RequireSlotUnsafe(source, nameof(source));
            int targetSlot = RequireSlotUnsafe(preparedTarget, nameof(preparedTarget));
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

            var sourceOwner = src.OwnerRenderer ?? src.Scene?.AttachedRenderer;
            if (src.Scene is { IsAttachedToRenderer: true } && sourceOwner is not null && !ReferenceEquals(sourceOwner, renderer))
            {
                throw new InvalidOperationException(
                    $"Cannot replace scene '{src.SceneId}' using a different renderer than the one it was committed to.");
            }

            int targetBatches = dst.Scene.BatchCount;
            fitsSimultaneously = (long)_totalRegisteredBatches + targetBatches <= MaxTotalBatches;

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
            }
        }

        if (!fitsSimultaneously)
        {
            var cleanupError = RetireSource(source, renderer);
            try
            {
                Commit(preparedTarget, renderer);
            }
            catch (Exception activationError) when (cleanupError is not null)
            {
                throw new AggregateException(cleanupError, activationError);
            }
            return cleanupError;
        }

        // Commit target first so source remains usable if target fails and no blank frame occurs.
        Commit(preparedTarget, renderer);
        return RetireSource(source, renderer);
    }

    internal Exception? RetireSource(ResidentSceneHandle source, IViewportRenderer? renderer)
    {
        try
        {
            Unload(source, renderer);
            return null;
        }
        catch (Exception error) when (!IsHandleValid(source))
        {
            // Unload invalidates the generation before renderer cleanup and consumer callbacks.
            return error;
        }
    }

    /// <summary>
    /// Unloads a scene (whether Preparing, Prepared, Active, or Faulted), retiring its GPU batches via
    /// normal deferred retirement on its owning renderer and clearing all managed references so GC can reclaim exclusive data.
    /// When <paramref name="renderer"/> is <see langword="null"/>, releases using the renderer the scene was committed to.
    /// Throws <see cref="InvalidOperationException"/> without mutating state if a non-null <paramref name="renderer"/>
    /// does not match the scene's owning renderer.
    /// Returns <see langword="false"/> if the handle is already stale/unloaded.
    /// </summary>
    public bool Unload(ResidentSceneHandle handle, IViewportRenderer? renderer = null)
    {
        CancellationTokenSource? cts;
        GameScene? scene;
        Action? onUnload;
        IViewportRenderer? targetRenderer = null;
        bool needsRendererRelease;

        lock (_sync)
        {
            if (!TryGetSlotUnsafe(handle, out int slot))
                return false;

            ref var rec = ref _slots[slot];
            if (rec.State == ResidentSceneState.Unloading || rec.State == ResidentSceneState.Empty)
                return false;

            needsRendererRelease = rec.Scene is { IsAttachedToRenderer: true };
            if (needsRendererRelease)
            {
                var ownerRenderer = rec.OwnerRenderer ?? rec.Scene!.AttachedRenderer;
                if (renderer is not null && ownerRenderer is not null && !ReferenceEquals(renderer, ownerRenderer))
                {
                    throw new InvalidOperationException(
                        $"Cannot unload scene '{rec.SceneId}' using a different renderer than the one it was committed to.");
                }

                targetRenderer = renderer ?? ownerRenderer;
                if (targetRenderer is null)
                {
                    throw new InvalidOperationException(
                        $"Cannot unload attached scene '{rec.SceneId}' without its owning renderer.");
                }
            }

            var previousState = rec.State;
            rec.State = ResidentSceneState.Unloading;

            cts = rec.PrepareCts;
            rec.PrepareCts = null;

            if (previousState == ResidentSceneState.Active)
                RemoveActiveSlotIndexUnsafe(slot);

            scene = rec.Scene;
            onUnload = rec.OnUnload;
            var sceneId = rec.SceneId;
            int registeredBatches = rec.RegisteredBatchCount;

            // Clear all managed references before releasing slot.
            rec.Scene = null;
            rec.Layers = null;
            rec.OnUnload = null;
            rec.OwnerRenderer = null;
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
        }

        if (cts is not null)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        Exception? releaseError = null;
        try
        {
            if (needsRendererRelease && scene is not null && targetRenderer is not null)
                scene.ReleaseRendererResources(targetRenderer);
        }
        catch (Exception ex)
        {
            releaseError = ex;
        }

        Exception? callbackError = null;
        try
        {
            onUnload?.Invoke();
        }
        catch (Exception ex)
        {
            callbackError = ex;
        }

        if (releaseError is not null && callbackError is not null)
            throw new AggregateException(releaseError, callbackError);
        if (releaseError is not null)
            ExceptionDispatchInfo.Capture(releaseError).Throw();
        if (callbackError is not null)
            ExceptionDispatchInfo.Capture(callbackError).Throw();

        return true;
    }

    /// <summary>
    /// Unloads all non-persistent scenes, preserving persistent scenes intact.
    /// Rejects before any mutation if a non-null <paramref name="renderer"/> does not match an attached non-persistent scene's owner.
    /// If an <c>onUnload</c> callback throws, remaining non-persistent scenes are still unloaded before rethrowing.
    /// </summary>
    public int UnloadNonPersistent(IViewportRenderer? renderer = null)
    {
        List<ResidentSceneHandle>? targets = null;
        lock (_sync)
        {
            for (int i = 0; i < _slots.Length; i++)
            {
                ref var rec = ref _slots[i];
                if (rec.State != ResidentSceneState.Empty && !rec.IsPersistent)
                {
                    if (renderer is not null && rec.Scene is { IsAttachedToRenderer: true })
                    {
                        var ownerRenderer = rec.OwnerRenderer ?? rec.Scene.AttachedRenderer;
                        if (ownerRenderer is not null && !ReferenceEquals(renderer, ownerRenderer))
                        {
                            throw new InvalidOperationException(
                                $"Cannot unload scene '{rec.SceneId}' using a different renderer than the one it was committed to.");
                        }
                    }

                    (targets ??= []).Add(new ResidentSceneHandle(this, i, rec.Generation));
                }
            }
        }

        if (targets is null)
            return 0;

        int count = 0;
        List<Exception>? errors = null;
        for (int i = 0; i < targets.Count; i++)
        {
            try
            {
                if (Unload(targets[i], renderer))
                    count++;
            }
            catch (Exception ex)
            {
                (errors ??= []).Add(ex);
            }
        }

        if (errors is { Count: 1 })
            ExceptionDispatchInfo.Capture(errors[0]).Throw();
        if (errors is { Count: > 1 })
            throw new AggregateException(errors);

        return count;
    }

    /// <summary>
    /// Re-attaches all currently <see cref="ResidentSceneState.Active"/> scenes to a newly recreated renderer
    /// and updates their owning renderer reference.
    /// </summary>
    public void ReattachToRenderer(IViewportRenderer newRenderer)
    {
        ArgumentNullException.ThrowIfNull(newRenderer);

        List<(ResidentSceneHandle Handle, GameScene Scene)> active = [];
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            for (int i = 0; i < _activeCount; i++)
            {
                int slot = _activeSlotIndices[i];
                ref var rec = ref _slots[slot];
                if (rec.Scene is { } scene)
                    active.Add((new ResidentSceneHandle(this, slot, rec.Generation), scene));
            }
        }

        for (int i = 0; i < active.Count; i++)
        {
            var (handle, scene) = active[i];
            scene.InitializeAdditive(newRenderer);
            lock (_sync)
            {
                if (IsSlotStillOwnedUnsafe(handle.Slot, handle.Generation))
                {
                    ref var rec = ref _slots[handle.Slot];
                    rec.OwnerRenderer = newRenderer;
                    rec.RegisteredBatchCount = scene.BatchCount;
                }
            }
        }

        lock (_sync)
        {
            int total = 0;
            for (int i = 0; i < _activeCount; i++)
                total += _slots[_activeSlotIndices[i]].RegisteredBatchCount;
            _totalRegisteredBatches = total;
        }
    }

    /// <summary>
    /// Draws dirty updates for all <see cref="ResidentSceneState.Active"/> scenes without allocations
    /// and without holding internal locks during renderer calls.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void DrawActive(IViewportRenderer renderer)
    {
        int count;
        var scratch = _drawScratch;
        lock (_sync)
        {
            count = _activeCount;
            var indices = _activeSlotIndices;
            var slots = _slots;
            for (int i = 0; i < count; i++)
                scratch[i] = slots[indices[i]].Scene;
        }

        for (int i = 0; i < count; i++)
        {
            var scene = scratch[i];
            scratch[i] = null;
            scene?.Draw(renderer);
        }
    }

    /// <summary>
    /// Unloads all resident and preparing scenes cleanly. Safe to call repeatedly.
    /// Rejects before marking disposed if a non-null <paramref name="renderer"/> does not match an attached scene's owner.
    /// If an <c>onUnload</c> callback throws, all remaining scenes are still unloaded before rethrowing.
    /// </summary>
    public void Shutdown(IViewportRenderer? renderer = null)
    {
        List<ResidentSceneHandle>? targets = null;
        lock (_sync)
        {
            if (_disposed)
                return;

            for (int i = 0; i < _slots.Length; i++)
            {
                ref var rec = ref _slots[i];
                if (rec.State != ResidentSceneState.Empty)
                {
                    if (renderer is not null && rec.Scene is { IsAttachedToRenderer: true })
                    {
                        var ownerRenderer = rec.OwnerRenderer ?? rec.Scene.AttachedRenderer;
                        if (ownerRenderer is not null && !ReferenceEquals(renderer, ownerRenderer))
                        {
                            throw new InvalidOperationException(
                                $"Cannot shut down scene '{rec.SceneId}' using a different renderer than the one it was committed to.");
                        }
                    }

                    (targets ??= []).Add(new ResidentSceneHandle(this, i, rec.Generation));
                }
            }

            _disposed = true;
        }

        if (targets is null)
            return;

        List<Exception>? errors = null;
        for (int i = 0; i < targets.Count; i++)
        {
            try
            {
                Unload(targets[i], renderer);
            }
            catch (Exception ex)
            {
                (errors ??= []).Add(ex);
            }
        }

        if (errors is { Count: 1 })
            ExceptionDispatchInfo.Capture(errors[0]).Throw();
        if (errors is { Count: > 1 })
            throw new AggregateException(errors);
    }

    private int AllocateSlotUnsafe()
    {
        for (int i = 0; i < _slots.Length; i++)
        {
            if (_slots[i].State == ResidentSceneState.Empty)
                return i;
        }
        throw new InvalidOperationException($"SceneResidencyController capacity ({MaxResidentScenes}) reached.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryGetSlotUnsafe(ResidentSceneHandle handle, out int slot)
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

    private int RequireSlotUnsafe(ResidentSceneHandle handle, string paramName)
    {
        if (!TryGetSlotUnsafe(handle, out int slot))
            throw new ArgumentException("Expected a valid resident scene handle owned by this controller.", paramName);
        return slot;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsSlotStillOwnedUnsafe(int slot, uint generation) =>
        _slots[slot].Generation == generation && _slots[slot].State != ResidentSceneState.Empty;

    private void ReleaseIfStillOwned(int slot, uint generation)
    {
        lock (_sync)
        {
            if (!IsSlotStillOwnedUnsafe(slot, generation))
                return;

            ref var rec = ref _slots[slot];
            rec.PrepareCts = null;
            if (rec.SceneId is not null)
                _activeOrPreparingById.Remove(rec.SceneId);
            rec.SceneId = null;
            rec.Scene = null;
            rec.Layers = null;
            rec.OnUnload = null;
            rec.OwnerRenderer = null;
            rec.IsPersistent = false;
            rec.RegisteredBatchCount = 0;
            rec.LastError = null;
            rec.State = ResidentSceneState.Empty;
            rec.Generation = NextGeneration(rec.Generation);
            _occupiedCount--;
        }
    }

    private void RemoveActiveSlotIndexUnsafe(int slot)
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
