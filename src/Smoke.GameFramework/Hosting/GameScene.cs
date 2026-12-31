using Smoke.Extensions;
using Smoke.Graphics.Abstractions;
using Smoke.Mathematics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Smoke.Hosting;

/// <summary>A handle into one append-only scene. Copies share the same transform.</summary>
public readonly struct Entity : IEquatable<Entity>
{
    internal GameScene Owner { get; }
    internal int Index { get; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Entity(GameScene owner, int index) => (Owner, Index) = (owner, index);

    /// <summary>Whether this handle came from a scene. False for a default value, whose other members cannot be used.</summary>
    public bool IsValid => Owner is not null;

    /// <summary>The world-space position. Must be finite.
    /// Can change at any time, including after the scene is sealed. The change appears on the next draw and moves attached parts too.</summary>
    public Vector3 Position
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Owner.GetPosition(Index);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        set => Owner.SetPosition(Index, value);
    }

    /// <summary>Whether the entity and its attached parts are drawn. True when created. Toggle it to show and hide objects during play.</summary>
    public bool Visible
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Owner.IsVisible(Index);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        set => Owner.SetVisible(Index, value);
    }

    public bool Equals(Entity other) => ReferenceEquals(Owner, other.Owner) && Index == other.Index;
    public override bool Equals(object? obj) => obj is Entity other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(RuntimeHelpers.GetHashCode(Owner), Index);
    public static bool operator ==(Entity left, Entity right) => left.Equals(right);
    public static bool operator !=(Entity left, Entity right) => !left.Equals(right);
}

/// <summary>Read-only geometry and entity-relative placement of one visual part belonging to an <see cref="Entity"/>.</summary>
public readonly record struct EntityPart(
    string MeshName,
    Vector3 Offset,
    Vector3 Scale,
    BoundingBox3 LocalBounds);

/// <summary>Translation-only scene that batches entities by shared mesh for instanced rendering. Populate during Load.</summary>
public sealed class GameScene
{
    private readonly record struct Part(int Root, Vector3 Offset, int BatchIndex, int InstanceIndex, int Next);

    private sealed class BatchGroup(
        MeshData mesh,
        ReadOnlyMemory<RgbaTextureImage> images,
        ReadOnlyMemory<MeshTexture> textures,
        Vector3 boundsMin,
        Vector3 boundsMax)
    {
        public MeshData Mesh { get; } = mesh;
        public ReadOnlyMemory<RgbaTextureImage> Images { get; } = images;
        public ReadOnlyMemory<MeshTexture> Textures { get; } = textures;
        public Vector3 BoundsMin { get; } = boundsMin;
        public Vector3 BoundsMax { get; } = boundsMax;
        public List<ViewportMeshInstance> Instances { get; } = [];
        public MeshBatchHandle Handle { get; set; }
    }

    private readonly List<Vector3> _loadPositions = [];
    private Vector3[]? _positions;
    private readonly List<BatchGroup> _batches = [];
    private readonly Dictionary<MeshData, int> _defaultBatchByMesh = new(ReferenceEqualityComparer.Instance);
    private readonly List<Part> _parts = [];
    private readonly List<int> _firstPart = [];
    private readonly List<bool> _visible = [];
    private readonly List<int> _dirty = [];
    private bool[]? _queued;
    private IViewportRenderer? _attachedRenderer;

    /// <summary>The number of entities added, including hidden ones. Attached parts do not count.</summary>
    public int EntityCount => _visible.Count;
    public int BatchCount => _batches.Count;
    /// <summary>Whether loading has ended. A sealed scene rejects <see cref="Add"/> and <see cref="Attach"/>.</summary>
    public bool IsSealed => _queued is not null;
    /// <summary>Whether the scene is registered with a renderer.</summary>
    public bool IsAttachedToRenderer { get; private set; }
    internal IViewportRenderer? AttachedRenderer => _attachedRenderer;

    /// <summary>Whether <paramref name="entity"/> belongs to this scene.</summary>
    public bool Contains(Entity entity) =>
        ReferenceEquals(entity.Owner, this) && (uint)entity.Index < (uint)_visible.Count;

    /// <summary>Copies all entity handles in append-only creation order into <paramref name="destination"/>.</summary>
    public void CopyEntities(Span<Entity> destination)
    {
        int count = _visible.Count;
        if (destination.Length < count)
            throw new ArgumentException("Destination span is too small for the scene's entities.", nameof(destination));
        for (int i = 0; i < count; i++)
            destination[i] = new Entity(this, i);
    }

    /// <summary>Returns the number of visual parts (primary visual plus attachments) owned by <paramref name="entity"/>.</summary>
    public int GetPartCount(Entity entity)
    {
        if (!Contains(entity))
            throw new ArgumentException("Expected an entity in this scene.", nameof(entity));
        int count = 0;
        for (int i = _firstPart[entity.Index]; i >= 0; i = _parts[i].Next)
            count++;
        return count;
    }

    /// <summary>Copies visual parts for <paramref name="entity"/> with the primary visual at index 0 followed by attachments in insertion order.</summary>
    public int CopyParts(Entity entity, Span<EntityPart> destination)
    {
        int count = GetPartCount(entity);
        if (destination.Length < count)
            throw new ArgumentException("Destination span is too small for the entity's parts.", nameof(destination));
        int writeIndex = count;
        for (int i = _firstPart[entity.Index]; i >= 0; i = _parts[i].Next)
        {
            var part = _parts[i];
            var batch = _batches[part.BatchIndex];
            var scale = batch.Instances[part.InstanceIndex].Scale;
            destination[--writeIndex] = new EntityPart(
                batch.Mesh.Name,
                part.Offset,
                scale,
                new BoundingBox3(batch.BoundsMin, batch.BoundsMax));
        }
        return count;
    }

    /// <summary>Adds a visible entity. Call it only while loading, and create in advance any objects that appear later.</summary>
    /// <param name="visual">The geometry and scale. Entities that share an untextured mesh are drawn as instances.</param>
    /// <param name="position">The world-space position.</param>
    /// <param name="color">A tint with components from 0 to 1. White when omitted.</param>
    /// <returns>A handle for moving and hiding the entity.</returns>
    /// <exception cref="InvalidOperationException">The scene is sealed.</exception>
    public Entity Add(MeshVisual visual, Vector3 position = default, Vector3? color = null)
    {
        EnsureLoading();
        ArgumentNullException.ThrowIfNull(visual.Mesh, nameof(visual));
        ArgumentOutOfRangeException.ThrowIfNotFinite(position);
        var tint = ValidateColor(color);

        int index = _loadPositions.Count;
        _loadPositions.Add(position);
        _visible.Add(true);
        _firstPart.Add(-1);
        AddPart(index, visual, position, Vector3.Zero, tint);
        return new Entity(this, index);
    }

    /// <summary>Attaches additional geometry that shares the root entity's transform and visibility.</summary>
    public void Attach(Entity root, MeshVisual visual, Vector3 offset = default, Vector3? color = null)
    {
        EnsureLoading();
        if (root.Owner != this)
            throw new ArgumentException("Expected an entity in this scene.", nameof(root));
        ArgumentNullException.ThrowIfNull(visual.Mesh, nameof(visual));
        ArgumentOutOfRangeException.ThrowIfNotFinite(offset);
        var tint = ValidateColor(color);

        AddPart(root.Index, visual, GetPosition(root.Index) + offset, offset, tint);
    }

    private void AddPart(int root, in MeshVisual visual, Vector3 worldPosition, Vector3 offset, Vector3 tint)
    {
        int batchIndex = GetOrCreateBatch(in visual);
        var batch = _batches[batchIndex];
        int instanceIndex = batch.Instances.Count;
        batch.Instances.Add(new ViewportMeshInstance(worldPosition, Quaternion.Identity, visual.Scale) { Tint = tint });
        _parts.Add(new Part(root, offset, batchIndex, instanceIndex, _firstPart[root]));
        _firstPart[root] = _parts.Count - 1;
    }

    private int GetOrCreateBatch(in MeshVisual visual)
    {
        bool hasTextures = !visual.Images.IsEmpty || !visual.Textures.IsEmpty;
        if (!hasTextures && _defaultBatchByMesh.TryGetValue(visual.Mesh, out int existingDefault))
            return existingDefault;

        var (boundsMin, boundsMax) = ComputeLocalBounds(visual.Mesh);
        int batchIndex = _batches.Count;
        _batches.Add(new BatchGroup(visual.Mesh, visual.Images, visual.Textures, boundsMin, boundsMax));
        if (!hasTextures)
            _defaultBatchByMesh.Add(visual.Mesh, batchIndex);
        return batchIndex;
    }

    private static (Vector3 Min, Vector3 Max) ComputeLocalBounds(MeshData mesh)
    {
        var vertices = mesh.Vertices.Span;
        if (vertices.IsEmpty)
            return (Vector3.Zero, Vector3.Zero);
        Vector3 min = new(float.MaxValue);
        Vector3 max = new(float.MinValue);
        for (int i = 0; i < vertices.Length; i++)
        {
            var v = vertices[i];
            var p = new Vector3(v.X, v.Y, v.Z);
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
        }
        return (min, max);
    }

    private static Vector3 ValidateColor(Vector3? color)
    {
        var tint = color ?? Vector3.One;
        ArgumentOutOfRangeException.ThrowIfNotNormalized(tint.X);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(tint.Y);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(tint.Z);
        return tint;
    }

    private void EnsureLoading()
    {
        if (_queued is not null)
            throw new InvalidOperationException("Modify the scene during Load.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Vector3 GetPosition(int index)
    {
        var positions = _positions;
        return positions is not null ? positions[index] : _loadPositions[index];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool IsVisible(int index) => _visible[index];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void SetPosition(int index, Vector3 position)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(position);
        var positions = _positions;
        if (positions is not null)
        {
            ref var slot = ref positions[index];
            if (slot == position) return;
            slot = position;
            var queued = _queued!;
            if (!queued[index])
                AddDirty(queued, index);
            return;
        }
        SetLoadPosition(index, position);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void SetLoadPosition(int index, Vector3 position)
    {
        ref var slot = ref CollectionsMarshal.AsSpan(_loadPositions)[index];
        if (slot == position) return;
        slot = position;
    }

    /// <summary>Updates the positions of multiple entities belonging to this scene in a single batch.</summary>
    public void SetPositions(ReadOnlySpan<Entity> entities, ReadOnlySpan<Vector3> positions)
    {
        if (entities.Length != positions.Length)
            throw new ArgumentException("Entities and positions spans must have the same length.", nameof(positions));

        var sealedPositions = _positions;
        var queued = _queued;
        if (sealedPositions is not null && queued is not null)
        {
            for (var i = 0; i < entities.Length; i++)
            {
                var entity = entities[i];
                if (entity.Owner != this)
                    throw new ArgumentException("Expected an entity in this scene.", nameof(entities));
                var pos = positions[i];
                ArgumentOutOfRangeException.ThrowIfNotFinite(pos);
                var index = entity.Index;
                ref var slot = ref sealedPositions[index];
                if (slot == pos) continue;
                slot = pos;
                if (!queued[index])
                    AddDirty(queued, index);
            }
            return;
        }

        var loadSpan = CollectionsMarshal.AsSpan(_loadPositions);
        for (var i = 0; i < entities.Length; i++)
        {
            var entity = entities[i];
            if (entity.Owner != this)
                throw new ArgumentException("Expected an entity in this scene.", nameof(entities));
            var pos = positions[i];
            ArgumentOutOfRangeException.ThrowIfNotFinite(pos);
            loadSpan[entity.Index] = pos;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void SetVisible(int index, bool visible)
    {
        if (_visible[index] == visible) return;
        _visible[index] = visible;
        MarkDirty(index);
    }

    /// <summary>Ends loading. Entities can then move and change visibility, but not be added. <see cref="Initialize"/> also seals. Repeated calls do nothing.</summary>
    public void Seal()
    {
        if (_queued is not null) return;
        var count = _loadPositions.Count;
        _positions = _loadPositions.ToArray();
        _loadPositions.Clear();
        _loadPositions.TrimExcess();
        _queued = new bool[count];
        _dirty.EnsureCapacity(count);
    }

    // A moving entity can own several parts across batches. Submit each part once after all catch-up steps.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void MarkDirty(int index)
    {
        if (_queued is { } queued && !queued[index])
            AddDirty(queued, index);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void AddDirty(bool[] queued, int index)
    {
        queued[index] = true;
        _dirty.Add(index);
    }

    /// <summary>Seals the scene, uploads its meshes and frames the preview camera on it. Smoke.Game calls this for its own scene. Use the renderer thread.</summary>
    public void Initialize(IViewportRenderer renderer)
    {
        InitializeCore(renderer, configurePreview: true);
    }

    /// <summary>
    /// Registers this scene's batches with <paramref name="renderer"/> without calling
    /// <see cref="ISceneRenderQueue.SetBatchPreview"/>, preserving the active camera, primary mesh,
    /// and global renderer state for additive multi-scene composition.
    /// If any batch upload fails, all batches registered by this call are rolled back.
    /// </summary>
    public void InitializeAdditive(IViewportRenderer renderer)
    {
        InitializeCore(renderer, configurePreview: false);
    }

    private void InitializeCore(IViewportRenderer renderer, bool configurePreview)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        Seal();
        if (_batches.Count == 0)
        {
            _attachedRenderer = renderer;
            IsAttachedToRenderer = true;
            return;
        }

        Vector3 min = new(float.MaxValue);
        Vector3 max = new(float.MinValue);
        for (int i = 0; i < _parts.Count; i++)
        {
            var part = _parts[i];
            var batch = _batches[part.BatchIndex];
            var instance = Resolve(in part, batch.Instances[part.InstanceIndex]);
            batch.Instances[part.InstanceIndex] = instance;
            if (configurePreview)
            {
                min = Vector3.Min(min, instance.Position + batch.BoundsMin * instance.Scale);
                max = Vector3.Max(max, instance.Position + batch.BoundsMax * instance.Scale);
            }
        }

        if (configurePreview)
            renderer.SetBatchPreview("Scene", min, max);

        int registered = 0;
        try
        {
            for (int i = 0; i < _batches.Count; i++)
            {
                var batch = _batches[i];
                batch.Handle = renderer.AddMeshBatch(
                    batch.Mesh,
                    CollectionsMarshal.AsSpan(batch.Instances),
                    batch.Images,
                    batch.Textures);
                registered++;
            }
        }
        catch
        {
            for (int i = registered - 1; i >= 0; i--)
            {
                var handle = _batches[i].Handle;
                _batches[i].Handle = default;
                if (handle.IsValid)
                {
                    try { renderer.RemoveMeshBatch(handle); }
                    catch { /* Best-effort rollback on partial upload failure. */ }
                }
            }
            _attachedRenderer = null;
            IsAttachedToRenderer = false;
            throw;
        }

        _dirty.Clear();
        Array.Clear(_queued!);
        _attachedRenderer = renderer;
        IsAttachedToRenderer = true;
    }

    /// <summary>
    /// Removes all mesh batches owned by this scene from <paramref name="renderer"/> via normal
    /// deferred retirement (<see cref="ISceneRenderQueue.RemoveMeshBatch"/>). Safe to call repeatedly.
    /// Throws <see cref="InvalidOperationException"/> without mutating state if <paramref name="renderer"/>
    /// is not the renderer this scene is currently attached to.
    /// </summary>
    public int ReleaseRendererResources(IViewportRenderer renderer)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        if (_attachedRenderer is not null && !ReferenceEquals(_attachedRenderer, renderer))
        {
            throw new InvalidOperationException(
                "Cannot release scene renderer resources using a different renderer than the one it is attached to.");
        }

        int removed = 0;
        List<Exception>? errors = null;
        try
        {
            for (int i = 0; i < _batches.Count; i++)
            {
                var handle = _batches[i].Handle;
                _batches[i].Handle = default;
                if (handle.IsValid)
                {
                    try
                    {
                        if (renderer.RemoveMeshBatch(handle))
                            removed++;
                    }
                    catch (Exception ex)
                    {
                        (errors ??= []).Add(ex);
                    }
                }
            }
        }
        finally
        {
            _dirty.Clear();
            if (_queued is not null)
                Array.Clear(_queued);
            _attachedRenderer = null;
            IsAttachedToRenderer = false;
        }

        if (errors is { Count: 1 })
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
        if (errors is { Count: > 1 })
            throw new AggregateException(errors);

        return removed;
    }

    private ViewportMeshInstance Resolve(in Part part, ViewportMeshInstance current) =>
        current with { Position = GetPosition(part.Root) + part.Offset, Visible = _visible[part.Root] };

    /// <summary>Sends entities that changed since the last call to the renderer. Smoke.Game calls this for its own scene. Use the renderer thread.</summary>
    public void Draw(IViewportRenderer renderer)
    {
        for (int d = 0; d < _dirty.Count; d++)
        {
            int root = _dirty[d];
            for (int i = _firstPart[root]; i >= 0; i = _parts[i].Next)
            {
                var part = _parts[i];
                var batch = _batches[part.BatchIndex];
                var instance = Resolve(in part, batch.Instances[part.InstanceIndex]);
                batch.Instances[part.InstanceIndex] = instance;
                renderer.SetMeshBatchInstance(batch.Handle, part.InstanceIndex, instance);
            }
            _queued![root] = false;
        }
        _dirty.Clear();
    }
}
