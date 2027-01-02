using Smoke.Extensions;
using Smoke.Graphics.Abstractions;
using Smoke.Mathematics;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Smoke.Hosting;

/// <summary>A handle to one entity of a scene. Copies share the same transform.</summary>
/// <remarks>Once <see cref="GameScene.Remove"/> takes the entity out, every copy of the handle throws on use instead of reaching another entity.</remarks>
public readonly struct Entity : IEquatable<Entity>
{
    internal GameScene Owner { get; }
    internal int Index { get; }
    internal int Generation { get; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Entity(GameScene owner, int index, int generation) => (Owner, Index, Generation) = (owner, index, generation);

    /// <summary>Whether the entity is in a scene. False for a default value and after removal, when the other members cannot be used.</summary>
    public bool IsValid => Owner is { } owner && owner.Contains(this);

    /// <summary>The index, once checked that the entity was not removed.</summary>
    private int LiveIndex
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            Owner.EnsureLive(Index, Generation);
            return Index;
        }
    }

    /// <summary>The world-space position. Must be finite.
    /// Can change at any time, including after the scene is sealed. The change appears on the next draw and moves attached parts too.</summary>
    public Vector3 Position
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Owner.GetPosition(LiveIndex);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        set => Owner.SetPosition(LiveIndex, value);
    }

    /// <summary>
    /// World rotation of the entity and its attached parts, stored normalized. Defaults to <see cref="Quaternion.Identity"/>.
    /// The first non-default orientation or scale set after sealing may allocate once.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The quaternion is non-finite or has a near-zero norm.</exception>
    public Quaternion Orientation
    {
        get => Owner.GetOrientation(LiveIndex);
        set => Owner.SetOrientation(LiveIndex, value);
    }

    /// <summary>
    /// Multiplier applied over each part's <see cref="MeshVisual.Scale"/> and attachment offset. Defaults to <see cref="Vector3.One"/>.
    /// The first non-default orientation or scale set after sealing may allocate once.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">An axis is non-finite or not positive.</exception>
    public Vector3 Scale
    {
        get => Owner.GetScale(LiveIndex);
        set => Owner.SetScale(LiveIndex, value);
    }

    /// <summary>Whether the entity and its attached parts are drawn. True when created. Toggle it to show and hide objects during play.</summary>
    public bool Visible
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Owner.IsVisible(LiveIndex);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        set => Owner.SetVisible(LiveIndex, value);
    }

    /// <summary>
    /// Starts a new motion history on the next draw, so motion blur and temporal filtering do not connect the old place to the new one.
    /// Call it after a teleport or respawn. It covers the entity and its attached parts.
    /// The first call after sealing may allocate once.
    /// </summary>
    public void ResetMotion() => Owner.ResetMotion(LiveIndex);

    public bool Equals(Entity other) =>
        ReferenceEquals(Owner, other.Owner) && Index == other.Index && Generation == other.Generation;
    public override bool Equals(object? obj) => obj is Entity other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(RuntimeHelpers.GetHashCode(Owner), Index);
    public static bool operator ==(Entity left, Entity right) => left.Equals(right);
    public static bool operator !=(Entity left, Entity right) => !left.Equals(right);
}

/// <summary>A skinned mesh, its model-space bounds and optional textures for <see cref="GameScene.AddSkinned"/>.</summary>
/// <param name="Mesh">The geometry and joint weights. Entities added with the same mesh and textures are drawn as instances.</param>
/// <param name="BoundsMin">The smallest corner that any pose reaches.</param>
/// <param name="BoundsMax">The largest corner that any pose reaches. The renderer culls with these bounds, so a pose outside them can vanish at the screen edge.</param>
/// <param name="Images">The images referenced by <paramref name="Textures"/>.</param>
/// <param name="Textures">The textures referenced by the mesh materials.</param>
public readonly record struct SkinnedVisual(
    SkinnedMeshData Mesh,
    Vector3 BoundsMin,
    Vector3 BoundsMax,
    ReadOnlyMemory<RgbaTextureImage> Images = default,
    ReadOnlyMemory<MeshTexture> Textures = default);

/// <summary>Read-only geometry and entity-relative placement of one visual part belonging to an <see cref="Entity"/>.</summary>
public readonly record struct EntityPart(
    string MeshName,
    Vector3 Offset,
    Vector3 Scale,
    BoundingBox3 LocalBounds);

/// <summary>Scene that batches entities by shared mesh for instanced rendering. Entities can come and go at any time.</summary>
/// <remarks>
/// <see cref="Add"/>, <see cref="Attach"/> and <see cref="Remove"/> also work while the game runs, and show on the next draw. New visuals can take a few more, see <see cref="UploadBudget"/>.
/// Use the scene from its owning thread. The first entity with a new mesh or texture uploads it, which can take longer than a frame:
/// add one during loading, or call <see cref="Preload(in MeshVisual, int)"/>.
/// </remarks>
public sealed partial class GameScene
{
    private readonly record struct Part(int Root, Vector3 Offset, int BatchIndex, int InstanceIndex, int Next);

    private record struct EntityTransform(Quaternion Orientation, Vector3 Scale)
    {
        /// <summary>The next draw starts a new motion history instead of continuing from the last submitted pose.</summary>
        public bool Cut;
    }

    internal class BatchGroup(
        MeshData mesh,
        ReadOnlyMemory<RgbaTextureImage> images,
        ReadOnlyMemory<MeshTexture> textures,
        Vector3 boundsMin,
        Vector3 boundsMax)
    {
        public MeshData Mesh { get; } = mesh;
        public ReadOnlyMemory<RgbaTextureImage> Images { get; } = images;
        public ReadOnlyMemory<MeshTexture> Textures { get; } = textures;
        public Vector3 BoundsMin { get; protected set; } = boundsMin;
        public Vector3 BoundsMax { get; protected set; } = boundsMax;
        /// <summary>One slot per instance. The slots of removed entities stay, hidden, until another entity takes them.</summary>
        public List<ViewportMeshInstance> Instances { get; } = [];
        public MeshBatchHandle Handle { get; set; }
        /// <summary>The slots that the renderer has. Zero while the batch is not uploaded.</summary>
        public int SubmittedCount { get; protected set; }
        public int FreeCount => _free?.Count ?? 0;
        private List<int>? _free;

        /// <summary>Places the instance in a free slot, or in a new one, and returns its index.</summary>
        public int AddInstance(in ViewportMeshInstance instance)
        {
            int slot;
            if (_free is { Count: > 0 } free)
            {
                slot = free[^1];
                free.RemoveAt(free.Count - 1);
                Instances[slot] = instance;
            }
            else
            {
                slot = Instances.Count;
                Instances.Add(instance);
            }
            ResetSlot(slot);
            return slot;
        }

        /// <summary>Hides the slot and offers it to later instances.</summary>
        public void FreeInstance(int slot)
        {
            Instances[slot] = Instances[slot] with { Visible = false };
            (_free ??= []).Add(slot);
        }

        /// <summary>Adds hidden slots until <paramref name="count"/> are free.</summary>
        public void Reserve(int count)
        {
            while (FreeCount < count)
            {
                int slot = Instances.Count;
                Instances.Add(new ViewportMeshInstance(Vector3.Zero, Quaternion.Identity, Vector3.One) { Visible = false });
                ResetSlot(slot);
                (_free ??= []).Add(slot);
            }
        }

        /// <summary>Takes over every slot of a batch that this one replaces.</summary>
        public void TakeInstances(BatchGroup source)
        {
            Instances.AddRange(source.Instances);
            _free = source._free;
        }

        /// <summary>Prepares per-instance data for a new occupant.</summary>
        protected virtual void ResetSlot(int slot) { }

        /// <summary>Whether an entity with this visual can join the batch.</summary>
        public virtual bool Matches(in MeshVisual visual) =>
            visual.LodBatchFactory is null && SharesMaterials(in visual);

        /// <summary>Whether the batch draws this visual, whatever the properties that each entity keeps when its visual is replaced.</summary>
        public virtual bool Draws(in MeshVisual visual) => Matches(in visual);

        /// <summary>Gives <paramref name="visual"/> the properties that the entities of this batch keep.</summary>
        public virtual MeshVisual Adapt(in MeshVisual visual) => visual;

        protected bool SharesMaterials(in MeshVisual visual) =>
            ReferenceEquals(Mesh, visual.Mesh) && Images.Equals(visual.Images) && Textures.Equals(visual.Textures);

        public virtual void Upload(IViewportRenderer renderer)
        {
            Handle = renderer.AddMeshBatch(Mesh, CollectionsMarshal.AsSpan(Instances), Images, Textures);
            SubmittedCount = Instances.Count;
        }

        /// <summary>Whether the renderer holds an older set of slots or bounds.</summary>
        public virtual bool IsStale => SubmittedCount < Instances.Count;

        /// <summary>Gives the renderer the slots added since the upload, without uploading the mesh again where it can.</summary>
        public void Grow(IViewportRenderer renderer)
        {
            if (!TryReplaceInstances(renderer))
            {
                Remove(renderer);
                Upload(renderer);
            }
            SubmittedCount = Instances.Count;
        }

        protected virtual bool TryReplaceInstances(IViewportRenderer renderer) =>
            renderer.ReplaceMeshBatchInstances(Handle, CollectionsMarshal.AsSpan(Instances));

        /// <summary>Does nothing while the batch waits for its upload, which sends every instance.</summary>
        public virtual void SetInstance(IViewportRenderer renderer, int index, in ViewportMeshInstance instance)
        {
            if (Handle.IsValid)
                renderer.SetMeshBatchInstance(Handle, index, instance);
        }

        /// <summary>Forgets the handle, then removes the batch. Returns whether the renderer had it.</summary>
        public virtual bool Remove(IViewportRenderer renderer)
        {
            var handle = Handle;
            Handle = default;
            SubmittedCount = 0;
            return handle.IsValid && renderer.RemoveMeshBatch(handle);
        }
    }

    /// <summary>
    /// Draws each instance in one of several meshes. Every level is a renderer batch with all the instances, limited to the
    /// distances where that level applies. The <see cref="BatchGroup.Instances"/> keep the draw distance of the whole entity.
    /// </summary>
    private sealed class LodBatchGroup : BatchGroup
    {
        private readonly ReadOnlyMemory<MeshLod> _lods;
        private readonly float _centerOffset;
        private readonly ReadOnlyMemory<float> _fixedDistances;
        private readonly float[] _startDistances;
        private readonly MeshBatchHandle[] _handles;

        public LodBatchGroup(in MeshVisual visual, Vector3 boundsMin, Vector3 boundsMax)
            : base(visual.Mesh, visual.Images, visual.Textures, boundsMin, boundsMax)
        {
            _lods = visual.Lods;
            _handles = new MeshBatchHandle[_lods.Length];
            _fixedDistances = visual.LodDistances;
            _startDistances = new float[_lods.Length];
            // The renderer measures to the origin of the instance, which can be nearer than the center of the bounds.
            float radius = Vector3.Distance(boundsMin, boundsMax) * 0.5f;
            _centerOffset = ((boundsMin + boundsMax) * 0.5f).Length();
            for (int i = 0; i < _startDistances.Length; i++)
                _startDistances[i] = radius * MeshDistanceRange.ReferenceFocalLength / _lods.Span[i].ScreenSize;
        }

        public override bool Matches(in MeshVisual visual) => Draws(in visual) && _fixedDistances.Span.SequenceEqual(visual.LodDistances.Span);

        public override bool Draws(in MeshVisual visual) => SharesMaterials(in visual) && _lods.Equals(visual.Lods);

        public override MeshVisual Adapt(in MeshVisual visual) =>
            visual.Lods.Length == _fixedDistances.Length ? visual with { LodDistances = _fixedDistances } : visual;

        public override void Upload(IViewportRenderer renderer)
        {
            var poses = new ViewportMeshInstance[Instances.Count];
            try
            {
                for (int level = 0; level <= _handles.Length; level++)
                {
                    for (int i = 0; i < poses.Length; i++)
                        poses[i] = AtLevel(Instances[i], level);
                    if (level == 0)
                        Handle = renderer.AddMeshBatch(Mesh, poses, Images, Textures);
                    else
                        _handles[level - 1] = renderer.AddMeshBatchSharedMaterials(Handle, _lods.Span[level - 1].Mesh, poses);
                }
                SubmittedCount = Instances.Count;
            }
            catch
            {
                try { Remove(renderer); }
                catch { /* Report the upload failure instead. */ }
                throw;
            }
        }

        protected override bool TryReplaceInstances(IViewportRenderer renderer)
        {
            var poses = new ViewportMeshInstance[Instances.Count];
            for (int level = 0; level <= _handles.Length; level++)
            {
                for (int i = 0; i < poses.Length; i++)
                    poses[i] = AtLevel(Instances[i], level);
                if (!renderer.ReplaceMeshBatchInstances(level == 0 ? Handle : _handles[level - 1], poses))
                    return false;
            }
            return true;
        }

        public override void SetInstance(IViewportRenderer renderer, int index, in ViewportMeshInstance instance)
        {
            if (!Handle.IsValid)
                return;
            renderer.SetMeshBatchInstance(Handle, index, AtLevel(in instance, 0));
            for (int i = 0; i < _handles.Length; i++)
                renderer.SetMeshBatchInstance(_handles[i], index, AtLevel(in instance, i + 1));
        }

        public override bool Remove(IViewportRenderer renderer)
        {
            for (int i = _handles.Length - 1; i >= 0; i--)
            {
                var handle = _handles[i];
                _handles[i] = default;
                if (handle.IsValid)
                    renderer.RemoveMeshBatch(handle);
            }
            return base.Remove(renderer);
        }

        private ViewportMeshInstance AtLevel(in ViewportMeshInstance instance, int level)
        {
            float scale = MathF.Max(instance.Scale.X, MathF.Max(instance.Scale.Y, instance.Scale.Z));
            float start = level == 0 ? 0f : StartOf(level - 1, scale);
            float end = level == _handles.Length ? float.PositiveInfinity : StartOf(level, scale);
            return instance with
            {
                DrawDistance = MeshDistanceRange.ForLevel(start, end, _centerOffset * scale, instance.DrawDistance.Maximum)
            };
        }

        private float StartOf(int lod, float scale) => _fixedDistances.IsEmpty ? _startDistances[lod] * scale : _fixedDistances.Span[lod];
    }

    internal delegate BatchGroup BatchFactory(GameScene scene, in MeshVisual visual, Vector3 boundsMin, Vector3 boundsMax);

    /// <summary>Only <see cref="MeshVisual.Lods"/> refers to this method, so trimming drops it from games without levels of detail.</summary>
    internal static BatchGroup CreateLodBatch(GameScene scene, in MeshVisual visual, Vector3 boundsMin, Vector3 boundsMax)
    {
        // Keeps the plain draw loop free of levels of detail.
        scene.ReserveTransforms();
        return new LodBatchGroup(in visual, boundsMin, boundsMax);
    }

    /// <summary>Only <see cref="AddSkinned"/> constructs this type, so trimming drops it from games without characters.</summary>
    private sealed class SkinnedBatchGroup(in SkinnedVisual visual)
        : BatchGroup(visual.Mesh.Mesh, visual.Images, visual.Textures, visual.BoundsMin, visual.BoundsMax)
    {
        private readonly SkinnedMeshData _mesh = visual.Mesh;
        private List<Matrix4x4> _palettes = [];
        private SkinnedBatchHandle _handle;
        private bool _palettesChanged;
        private PaletteHistory? _history;
        private bool _boundsGrew;

        public override bool IsStale => base.IsStale || _boundsGrew;

        public override bool Matches(in MeshVisual visual) => false;

        /// <summary>Whether both draw the same mesh and textures. Bounds may differ, for example between models with other clips.</summary>
        public bool Matches(in SkinnedVisual visual) =>
            ReferenceEquals(_mesh, visual.Mesh) && Images.Equals(visual.Images) && Textures.Equals(visual.Textures);

        public void IncludeBounds(in SkinnedVisual visual)
        {
            var min = Vector3.Min(BoundsMin, visual.BoundsMin);
            var max = Vector3.Max(BoundsMax, visual.BoundsMax);
            _boundsGrew |= min != BoundsMin || max != BoundsMax;
            (BoundsMin, BoundsMax) = (min, max);
        }

        /// <summary>Creates a batch with the same instances and poses that draws another mesh with the same joints.</summary>
        public SkinnedBatchGroup WithVisual(in SkinnedVisual visual)
        {
            var batch = new SkinnedBatchGroup(in visual) { _palettes = _palettes, _history = _history };
            batch.TakeInstances(this);
            return batch;
        }

        /// <summary>Puts the palette of a new instance in its bind pose.</summary>
        protected override void ResetSlot(int slot)
        {
            int first = slot * _mesh.JointCount;
            if (first == _palettes.Count)
                CollectionsMarshal.SetCount(_palettes, first + _mesh.JointCount);
            CollectionsMarshal.AsSpan(_palettes).Slice(first, _mesh.JointCount).Fill(Matrix4x4.Identity);
            _history?.Reset(slot);
            _palettesChanged = true;
        }

        public Span<Matrix4x4> EditPalette(int index)
        {
            _palettesChanged = true;
            _history?.Edit(index);
            return CollectionsMarshal.AsSpan(_palettes).Slice(index * _mesh.JointCount, _mesh.JointCount);
        }

        /// <summary>Makes the pose of every instance the start of the step that begins.</summary>
        public void BeginStep()
        {
            _history ??= new PaletteHistory(_mesh.JointCount, Instances.Count, CollectionsMarshal.AsSpan(_palettes));
            // The last blend stopped short of the final pose, so that one is still to be drawn.
            _palettesChanged |= _history.BeginStep(CollectionsMarshal.AsSpan(_palettes));
        }

        public void EndSteps() => _history?.EndSteps();

        /// <summary>Draws the current pose of one instance until its next step.</summary>
        public void Snap(int index) => _history?.Snap(index);

        public void SubmitPalettes(IViewportRenderer renderer, float alpha)
        {
            if (alpha >= 1f)
                _palettesChanged |= _history?.SnapAll() ?? false;
            if (_history is not { IsBlending: true } history || !_handle.IsValid)
            {
                SubmitPalettes(renderer);
                return;
            }
            renderer.SetSkinnedMeshPalettes(_handle, history.Blend(CollectionsMarshal.AsSpan(_palettes), alpha));
            _palettesChanged = false;
        }

        public override void Upload(IViewportRenderer renderer)
        {
            _handle = renderer.AddSkinnedMeshBatch(_mesh, CollectionsMarshal.AsSpan(Instances), BoundsMin, BoundsMax, Images, Textures);
            SubmittedCount = Instances.Count;
            _boundsGrew = false;
            _palettesChanged = true;
            try
            {
                SubmitPalettes(renderer);
            }
            catch
            {
                try { Remove(renderer); }
                catch { /* Report the upload failure instead. */ }
                throw;
            }
        }

        protected override bool TryReplaceInstances(IViewportRenderer renderer)
        {
            if (!renderer.ReplaceSkinnedMeshBatchInstances(_handle, CollectionsMarshal.AsSpan(Instances), BoundsMin, BoundsMax))
                return false;
            _boundsGrew = false;
            _palettesChanged = true;
            return true;
        }

        public void SubmitPalettes(IViewportRenderer renderer)
        {
            if (!_palettesChanged || !_handle.IsValid)
                return;
            renderer.SetSkinnedMeshPalettes(_handle, CollectionsMarshal.AsSpan(_palettes));
            _palettesChanged = false;
        }

        public override void SetInstance(IViewportRenderer renderer, int index, in ViewportMeshInstance instance)
        {
            if (_handle.IsValid)
                renderer.SetSkinnedMeshInstance(_handle, index, instance);
        }

        public override bool Remove(IViewportRenderer renderer)
        {
            var handle = _handle;
            _handle = default;
            SubmittedCount = 0;
            return handle.IsValid && renderer.RemoveSkinnedMeshBatch(handle);
        }
    }

    private readonly List<Vector3> _loadPositions = [];
    private Vector3[]? _positions;
    private readonly List<BatchGroup> _batches = [];
    private readonly Dictionary<MeshData, int> _defaultBatchByMesh = new(ReferenceEqualityComparer.Instance);
    private readonly List<Part> _parts = [];
    private readonly List<int> _firstPart = [];
    private readonly List<bool> _visible = [];
    // Removing an entity advances the generation of its slot, so the handles to it stop matching.
    private readonly List<int> _generations = [];
    private readonly List<int> _dirty = [];
    private bool[]? _queued;
    private IViewportRenderer? _attachedRenderer;
    // Both stay null until a scene uses transforms. Part scales keep each visual's own scale, indexed like _parts.
    private List<EntityTransform>? _transforms;
    private List<Vector3>? _partScales;
    private List<SkinnedBatchGroup>? _skinnedBatches;

    /// <summary>The number of entities in the scene, including hidden ones. Removed entities and attached parts do not count.</summary>
    public int EntityCount => _visible.Count - (_freeRoots?.Count ?? 0);
    public int BatchCount => _batches.Count;
    /// <summary>Whether loading has ended. Later changes are kept for the next draw.</summary>
    public bool IsSealed => _queued is not null;
    /// <summary>Whether the scene is registered with a renderer.</summary>
    public bool IsAttachedToRenderer { get; private set; }
    internal IViewportRenderer? AttachedRenderer => _attachedRenderer;

    /// <summary>Whether <paramref name="entity"/> belongs to this scene and was not removed.</summary>
    public bool Contains(Entity entity) =>
        ReferenceEquals(entity.Owner, this) && _generations[entity.Index] == entity.Generation;

    /// <summary>
    /// Copies all entity handles into <paramref name="destination"/>, in creation order until an entity is removed.
    /// A later entity then takes the place of the removed one.
    /// </summary>
    public void CopyEntities(Span<Entity> destination)
    {
        if (destination.Length < EntityCount)
            throw new ArgumentException("Destination span is too small for the scene's entities.", nameof(destination));
        int write = 0;
        for (int i = 0; i < _visible.Count; i++)
        {
            // Every entity has its primary visual.
            if (_firstPart[i] >= 0)
                destination[write++] = HandleOf(i);
        }
    }

    private Entity HandleOf(int index) => new(this, index, _generations[index]);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void EnsureLive(int index, int generation)
    {
        if (_generations[index] != generation)
            ThrowRemoved();
    }

    [DoesNotReturn]
    private static void ThrowRemoved() =>
        throw new InvalidOperationException("The entity was removed from its scene. Check Entity.IsValid before using a handle that may be old.");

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
            var scale = _partScales is { } partScales ? partScales[i] : batch.Instances[part.InstanceIndex].Scale;
            destination[--writeIndex] = new EntityPart(
                batch.Mesh.Name,
                part.Offset,
                scale,
                new BoundingBox3(batch.BoundsMin, batch.BoundsMax));
        }
        return count;
    }

    /// <summary>
    /// Adds a visible entity, during loading or while the game runs. <see cref="Remove"/> takes it out.
    /// For objects that come and go many times per second, such as bullets, <see cref="EntityPool"/> never allocates.
    /// </summary>
    /// <param name="visual">The geometry and scale. Entities that share a mesh and textures are drawn as instances.</param>
    /// <param name="position">The world-space position.</param>
    /// <param name="color">A tint with components from 0 to 1. White when omitted.</param>
    /// <returns>A handle for moving, hiding and removing the entity.</returns>
    public Entity Add(MeshVisual visual, Vector3 position = default, Vector3? color = null)
    {
        ArgumentNullException.ThrowIfNull(visual.Mesh, nameof(visual));
        ArgumentOutOfRangeException.ThrowIfNotFinite(position);
        var tint = ValidateColor(color);

        int batchIndex = GetOrCreateBatch(in visual);
        int index = AddRoot(position, visible: true, new EntityTransform(Quaternion.Identity, Vector3.One));
        AddPart(index, batchIndex, position, Vector3.Zero, visual.Scale, tint, DrawDistance(in visual), visual.CastsShadow);
        return HandleOf(index);
    }

    private int AddRoot(Vector3 position, bool visible, EntityTransform transform)
    {
        int index;
        if (_freeRoots is { Count: > 0 } free)
        {
            index = free[^1];
            free.RemoveAt(free.Count - 1);
            _visible[index] = visible;
            if (_transforms is { } transforms)
                transforms[index] = transform;
        }
        else
        {
            index = _visible.Count;
            _visible.Add(visible);
            _generations.Add(0);
            _firstPart.Add(-1);
            _transforms?.Add(transform);
            if (_positions is null)
            {
                _loadPositions.Add(default);
            }
            else if (index == _positions.Length)
            {
                int capacity = Math.Max(16, index * 2);
                Array.Resize(ref _positions, capacity);
                Array.Resize(ref _queued, capacity);
            }
        }
        if (_positions is null)
            _loadPositions[index] = position;
        else
            _positions[index] = position;
        _motion?.AddRoot(index);
        return index;
    }

    /// <summary>
    /// Adds a visible entity drawn with GPU skinning, in its bind pose until something animates it, during loading or while the game runs.
    /// The first use of a mesh during play waits for its upload, unless <see cref="Preload(in SkinnedVisual, int)"/> received it.
    /// Entities added with the same mesh and textures share one batch, culled with the bounds of all of them, and each keep their own pose.
    /// </summary>
    /// <remarks>
    /// The renderer can represent the motion of a skinned instance up to about 5.5% of its view depth per frame. A faster one is drawn
    /// without motion blur in that frame.
    /// </remarks>
    /// <param name="visual">The mesh, bounds and textures.</param>
    /// <param name="position">The world-space position.</param>
    /// <param name="color">A tint with components from 0 to 1. White when omitted.</param>
    /// <returns>A handle for moving, rotating, scaling and hiding the entity.</returns>
    public Entity AddSkinned(in SkinnedVisual visual, Vector3 position = default, Vector3? color = null)
    {
        Validate(in visual);
        ArgumentOutOfRangeException.ThrowIfNotFinite(position);
        var tint = ValidateColor(color);

        // Keeps the plain draw loop free of skins.
        ReserveTransforms();
        int batchIndex = GetOrCreateSkinnedBatch(in visual);
        int index = AddRoot(position, visible: true, new EntityTransform(Quaternion.Identity, Vector3.One));
        AddPart(index, batchIndex, position, Vector3.Zero, Vector3.One, tint);
        return HandleOf(index);
    }

    private static void Validate(in SkinnedVisual visual)
    {
        ArgumentNullException.ThrowIfNull(visual.Mesh, nameof(visual));
        ArgumentOutOfRangeException.ThrowIfNotFinite(visual.BoundsMin);
        ArgumentOutOfRangeException.ThrowIfNotFinite(visual.BoundsMax);
        if (Vector3.Min(visual.BoundsMin, visual.BoundsMax) != visual.BoundsMin)
            throw new ArgumentException("BoundsMin must not exceed BoundsMax.", nameof(visual));
    }

    private int GetOrCreateSkinnedBatch(in SkinnedVisual visual)
    {
        for (int i = 0; i < _batches.Count; i++)
        {
            if (_batches[i] is SkinnedBatchGroup existing && existing.Matches(in visual))
            {
                existing.IncludeBounds(in visual);
                return i;
            }
        }
        var batch = new SkinnedBatchGroup(in visual);
        _batches.Add(batch);
        (_skinnedBatches ??= []).Add(batch);
        return _batches.Count - 1;
    }

    /// <summary>Whether the entity was created by <see cref="AddSkinned"/>.</summary>
    internal bool IsSkinned(Entity entity) => _skinnedBatches is not null && FindSkin(entity.Index, out _) is not null;

    /// <summary>
    /// The joint palette of a skinned entity, one matrix per joint, submitted on the next draw. Write it at once and get it again
    /// for the next change: <see cref="AddSkinned"/> may move the storage.
    /// </summary>
    /// <exception cref="ArgumentException">The entity was not created by <see cref="AddSkinned"/> in this scene.</exception>
    /// <exception cref="InvalidOperationException">The entity was removed.</exception>
    public Span<Matrix4x4> EditPalette(Entity entity)
    {
        if (ReferenceEquals(entity.Owner, this))
        {
            EnsureLive(entity.Index, entity.Generation);
            if (FindSkin(entity.Index, out int instanceIndex) is { } batch)
                return batch.EditPalette(instanceIndex);
        }
        throw new ArgumentException("Expected an entity that this scene created with AddSkinned.", nameof(entity));
    }

    private SkinnedBatchGroup? FindSkin(int root, out int instanceIndex)
    {
        for (int i = _firstPart[root]; i >= 0; i = _parts[i].Next)
        {
            if (_batches[_parts[i].BatchIndex] is SkinnedBatchGroup batch)
            {
                instanceIndex = _parts[i].InstanceIndex;
                return batch;
            }
        }
        instanceIndex = -1;
        return null;
    }

    /// <summary>Attaches additional geometry that shares the root entity's transform and visibility, and is removed with it.</summary>
    public void Attach(Entity root, MeshVisual visual, Vector3 offset = default, Vector3? color = null)
    {
        if (!Contains(root))
            throw new ArgumentException("Expected an entity in this scene.", nameof(root));
        ArgumentNullException.ThrowIfNull(visual.Mesh, nameof(visual));
        ArgumentOutOfRangeException.ThrowIfNotFinite(offset);
        var tint = ValidateColor(color);

        AddPart(root.Index, GetOrCreateBatch(in visual), GetPosition(root.Index) + offset, offset, visual.Scale, tint, DrawDistance(in visual), visual.CastsShadow);
    }

    private static MeshDistanceRange DrawDistance(in MeshVisual visual) =>
        visual.MaxDrawDistance > 0f ? new MeshDistanceRange(0f, visual.MaxDrawDistance) : default;

    /// <summary>
    /// Fills <paramref name="destination"/> with hidden entities that repeat every part of <paramref name="prototype"/>,
    /// with its current position and transform, inside the prototype's own batches (textured ones included).
    /// </summary>
    internal void AddCopies(Entity prototype, Span<Entity> destination)
    {
        int source = prototype.Index;

        // Parts are linked newest first; copies replay them in insertion order.
        var sourceParts = new int[GetPartCount(prototype)];
        int write = sourceParts.Length;
        for (int i = _firstPart[source]; i >= 0; i = _parts[i].Next)
            sourceParts[--write] = i;

        var position = GetPosition(source);
        var transform = new EntityTransform(GetOrientation(source), GetScale(source));
        for (int copy = 0; copy < destination.Length; copy++)
        {
            int index = AddRoot(position, visible: false, transform);
            foreach (int partIndex in sourceParts)
            {
                var part = _parts[partIndex];
                var instance = _batches[part.BatchIndex].Instances[part.InstanceIndex];
                var scale = _partScales is { } partScales ? partScales[partIndex] : instance.Scale;
                AddPart(index, part.BatchIndex, position + part.Offset, part.Offset, scale, instance.Tint, instance.DrawDistance, instance.CastsShadow);
            }
            destination[copy] = HandleOf(index);
        }
    }

    private void AddPart(int root, int batchIndex, Vector3 worldPosition, Vector3 offset, Vector3 scale, Vector3 tint,
        MeshDistanceRange drawDistance = default, bool castsShadow = true)
    {
        int instanceIndex = _batches[batchIndex].AddInstance(new ViewportMeshInstance(worldPosition, Quaternion.Identity, scale)
        {
            Tint = tint,
            DrawDistance = drawDistance,
            CastsShadow = castsShadow,
            // The next draw shows it, so the renderer does not connect it to the motion of an earlier occupant of the slot.
            Visible = false
        });
        var part = new Part(root, offset, batchIndex, instanceIndex, _firstPart[root]);
        int index = _freePart;
        if (index >= 0)
        {
            _freePart = _parts[index].Next;
            _parts[index] = part;
            if (_partScales is { } partScales)
                partScales[index] = scale;
        }
        else
        {
            index = _parts.Count;
            _parts.Add(part);
            _partScales?.Add(scale);
        }
        _firstPart[root] = index;
        _structureChanged = true;
        MarkDirty(root);
    }

    private int GetOrCreateBatch(in MeshVisual visual)
    {
        bool isDefault = IsDefault(in visual);
        if (isDefault && _defaultBatchByMesh.TryGetValue(visual.Mesh, out int existingDefault))
            return existingDefault;
        if (!isDefault)
        {
            // Load-time scan over distinct batches, so untextured scenes carry no second lookup.
            for (int i = 0; i < _batches.Count; i++)
            {
                if (_batches[i].Matches(in visual))
                    return i;
            }
        }

        int batchIndex = _batches.Count;
        _batches.Add(CreateBatch(in visual));
        if (isDefault)
            _defaultBatchByMesh.Add(visual.Mesh, batchIndex);
        return batchIndex;
    }

    /// <summary>Whether <see cref="_defaultBatchByMesh"/> finds the batch of this visual.</summary>
    private static bool IsDefault(in MeshVisual visual) =>
        visual.LodBatchFactory is null && visual.Images.IsEmpty && visual.Textures.IsEmpty;

    private BatchGroup CreateBatch(in MeshVisual visual)
    {
        var (boundsMin, boundsMax) = ComputeLocalBounds(visual.Mesh);
        return visual.LodBatchFactory?.Invoke(this, in visual, boundsMin, boundsMax) ??
            new BatchGroup(visual.Mesh, visual.Images, visual.Textures, boundsMin, boundsMax);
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
            _motion?.Record(index);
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
                if (!Contains(entity))
                    throw new ArgumentException("Expected an entity in this scene.", nameof(entities));
                var pos = positions[i];
                ArgumentOutOfRangeException.ThrowIfNotFinite(pos);
                var index = entity.Index;
                ref var slot = ref sealedPositions[index];
                if (slot == pos) continue;
                slot = pos;
                if (!queued[index])
                    AddDirty(queued, index);
                _motion?.Record(index);
            }
            return;
        }

        var loadSpan = CollectionsMarshal.AsSpan(_loadPositions);
        for (var i = 0; i < entities.Length; i++)
        {
            var entity = entities[i];
            if (!Contains(entity))
                throw new ArgumentException("Expected an entity in this scene.", nameof(entities));
            var pos = positions[i];
            ArgumentOutOfRangeException.ThrowIfNotFinite(pos);
            loadSpan[entity.Index] = pos;
        }
    }

    internal Quaternion GetOrientation(int index) =>
        _transforms is { } transforms ? transforms[index].Orientation : Quaternion.Identity;

    internal Vector3 GetScale(int index) =>
        _transforms is { } transforms ? transforms[index].Scale : Vector3.One;

    internal void SetOrientation(int index, Quaternion orientation)
    {
        var current = GetOrientation(index);
        if (current == orientation) return;
        orientation = NormalizeOrientation(orientation);
        if (current == orientation) return;
        CollectionsMarshal.AsSpan(EnsureTransforms())[index].Orientation = orientation;
        MarkDirty(index);
        _motion?.Record(index);
    }

    internal void SetScale(int index, Vector3 scale)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(scale.X);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(scale.Y);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(scale.Z);
        if (GetScale(index) == scale) return;
        EnsurePartScales();
        CollectionsMarshal.AsSpan(EnsureTransforms())[index].Scale = scale;
        MarkDirty(index);
        _motion?.Record(index);
    }

    /// <summary>Allocates transform storage up front so later orientation and scale writes do not allocate.</summary>
    internal void ReserveTransforms()
    {
        EnsureTransforms();
        EnsurePartScales();
    }

    /// <summary>
    /// Writes back a transform read from this scene, bit for bit, for an entity that now represents another object.
    /// Its motion history restarts. Requires <see cref="ReserveTransforms"/>.
    /// </summary>
    internal void RestoreTransform(int index, Quaternion orientation, Vector3 scale)
    {
        ref var slot = ref CollectionsMarshal.AsSpan(_transforms!)[index];
        slot = new EntityTransform(orientation, scale) { Cut = true };
        MarkDirty(index);
        _motion?.Record(index);
    }

    internal void ResetMotion(int index)
    {
        CollectionsMarshal.AsSpan(EnsureTransforms())[index].Cut = true;
        MarkDirty(index);
    }

    private static Quaternion NormalizeOrientation(Quaternion value)
    {
        // Double precision keeps large finite components from overflowing the norm.
        double x = value.X, y = value.Y, z = value.Z, w = value.W;
        double lengthSquared = x * x + y * y + z * z + w * w;
        if (!double.IsFinite(lengthSquared) || lengthSquared < 1e-12)
            throw new ArgumentOutOfRangeException(nameof(value), value, "Orientation requires a finite quaternion with a non-zero norm.");
        double inverse = 1d / Math.Sqrt(lengthSquared);
        return new Quaternion((float)(x * inverse), (float)(y * inverse), (float)(z * inverse), (float)(w * inverse));
    }

    private List<EntityTransform> EnsureTransforms()
    {
        if (_transforms is { } existing) return existing;
        var transforms = new List<EntityTransform>(_visible.Count);
        CollectionsMarshal.SetCount(transforms, _visible.Count);
        CollectionsMarshal.AsSpan(transforms).Fill(new EntityTransform(Quaternion.Identity, Vector3.One));
        _motion?.AddTransforms(CollectionsMarshal.AsSpan(transforms));
        return _transforms = transforms;
    }

    // Must run before the first non-unit scale reaches an instance, while instances still hold the visual scale.
    private void EnsurePartScales()
    {
        if (_partScales is not null) return;
        var partScales = new List<Vector3>(_parts.Count);
        for (int i = 0; i < _parts.Count; i++)
        {
            var part = _parts[i];
            partScales.Add(part.Root < 0 ? Vector3.One : _batches[part.BatchIndex].Instances[part.InstanceIndex].Scale);
        }
        _partScales = partScales;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void SetVisible(int index, bool visible)
    {
        if (_visible[index] == visible) return;
        _visible[index] = visible;
        MarkDirty(index);
    }

    /// <summary>Ends loading. Every later change is then tracked for the next draw. <see cref="Initialize"/> also seals. Repeated calls do nothing.</summary>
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

        Vector3 min = new(float.MaxValue);
        Vector3 max = new(float.MinValue);
        for (int i = 0; i < _parts.Count; i++)
        {
            var part = _parts[i];
            if (part.Root < 0)
                continue;
            var batch = _batches[part.BatchIndex];
            var instance = ResolveCurrent(i);
            batch.Instances[part.InstanceIndex] = instance;
            if (configurePreview)
                IncludeInstanceBounds(in instance, batch, ref min, ref max);
        }

        // An empty scene can receive entities later, so it also takes over from the renderer's own mesh.
        if (configurePreview)
            renderer.SetBatchPreview("Scene", min.X > max.X ? Vector3.Zero : min, min.X > max.X ? Vector3.Zero : max);

        int registered = 0;
        try
        {
            for (int i = 0; i < _batches.Count; i++)
            {
                _batches[i].Upload(renderer);
                registered++;
            }
        }
        catch
        {
            for (int i = registered - 1; i >= 0; i--)
            {
                try { _batches[i].Remove(renderer); }
                catch { /* Best-effort rollback on partial upload failure. */ }
            }
            _attachedRenderer = null;
            IsAttachedToRenderer = false;
            throw;
        }

        _structureChanged = false;
        _hidden?.Clear();
        _dirty.Clear();
        Array.Clear(_queued!);
        _motion?.Forget();
        // The renderer has no earlier pose for these instances, so nothing is left to cut.
        foreach (ref var transform in CollectionsMarshal.AsSpan(_transforms))
            transform.Cut = false;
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
                try
                {
                    if (_batches[i].Remove(renderer))
                        removed++;
                }
                catch (Exception ex)
                {
                    (errors ??= []).Add(ex);
                }
            }
        }
        finally
        {
            _dirty.Clear();
            if (_queued is not null)
                Array.Clear(_queued);
            _motion?.Forget();
            _attachedRenderer = null;
            IsAttachedToRenderer = false;
        }

        if (errors is { Count: 1 })
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
        if (errors is { Count: > 1 })
            throw new AggregateException(errors);

        return removed;
    }

    private static void IncludeInstanceBounds(in ViewportMeshInstance instance, BatchGroup batch, ref Vector3 min, ref Vector3 max)
    {
        if (instance.Orientation != Quaternion.Identity)
        {
            IncludeRotatedBounds(in instance, batch.BoundsMin, batch.BoundsMax, ref min, ref max);
            return;
        }
        min = Vector3.Min(min, instance.Position + batch.BoundsMin * instance.Scale);
        max = Vector3.Max(max, instance.Position + batch.BoundsMax * instance.Scale);
    }

    private static void IncludeRotatedBounds(
        in ViewportMeshInstance instance,
        Vector3 boundsMin,
        Vector3 boundsMax,
        ref Vector3 min,
        ref Vector3 max)
    {
        for (int i = 0; i < 8; i++)
        {
            var corner = new Vector3(
                (i & 1) == 0 ? boundsMin.X : boundsMax.X,
                (i & 2) == 0 ? boundsMin.Y : boundsMax.Y,
                (i & 4) == 0 ? boundsMin.Z : boundsMax.Z);
            corner = instance.Position + Vector3.Transform(corner * instance.Scale, instance.Orientation);
            min = Vector3.Min(min, corner);
            max = Vector3.Max(max, corner);
        }
    }

    /// <summary>The current pose of a part, for work outside the draw loops.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private ViewportMeshInstance ResolveCurrent(int partIndex)
    {
        var part = _parts[partIndex];
        var current = _batches[part.BatchIndex].Instances[part.InstanceIndex];
        var position = GetPosition(part.Root);
        return _transforms is null
            ? Resolve(in part, current, position)
            : ResolveTransformed(partIndex, in part, current, position, _transforms[part.Root]);
    }

    private ViewportMeshInstance Resolve(in Part part, ViewportMeshInstance current, Vector3 position) =>
        current with { Position = position + part.Offset, Visible = _visible[part.Root] };

    private ViewportMeshInstance ResolveTransformed(int partIndex, in Part part, ViewportMeshInstance current,
        Vector3 position, EntityTransform transform)
    {
        var offset = part.Offset * transform.Scale;
        if (transform.Orientation != Quaternion.Identity)
            offset = Vector3.Transform(offset, transform.Orientation);
        return current with
        {
            Position = position + offset,
            Orientation = transform.Orientation,
            Scale = _partScales is { } partScales ? partScales[partIndex] * transform.Scale : current.Scale,
            Visible = _visible[part.Root]
        };
    }

    /// <summary>Sends entities that changed since the last call to the renderer. Smoke.Game calls this for its own scene. Use the renderer thread.</summary>
    /// <remarks>Draws the current state. Use <see cref="Draw(IViewportRenderer, float)"/> to blend the last fixed step.</remarks>
    public void Draw(IViewportRenderer renderer)
    {
        if (_structureChanged)
            SubmitStructure(renderer);
        if (_motion is { } motion)
        {
            motion.Draw(renderer, 1f);
            return;
        }

        if (_transforms is not null)
        {
            DrawTransformed(renderer);
            return;
        }

        for (int d = 0; d < _dirty.Count; d++)
        {
            int root = _dirty[d];
            for (int i = _firstPart[root]; i >= 0; i = _parts[i].Next)
            {
                var part = _parts[i];
                var batch = _batches[part.BatchIndex];
                var instance = Resolve(in part, batch.Instances[part.InstanceIndex], GetPosition(root));
                batch.Instances[part.InstanceIndex] = instance;
                if (batch.Handle.IsValid)
                    renderer.SetMeshBatchInstance(batch.Handle, part.InstanceIndex, instance);
            }
            _queued![root] = false;
        }
        _dirty.Clear();
    }

    // Kept apart from Draw so scenes that never rotate, scale or skin keep the short loop.
    private void DrawTransformed(IViewportRenderer renderer)
    {
        for (int d = 0; d < _dirty.Count; d++)
        {
            int root = _dirty[d];
            ref bool cut = ref CollectionsMarshal.AsSpan(_transforms!)[root].Cut;
            for (int i = _firstPart[root]; i >= 0; i = _parts[i].Next)
            {
                var part = _parts[i];
                var batch = _batches[part.BatchIndex];
                var previous = batch.Instances[part.InstanceIndex];
                var instance = ResolveTransformed(i, in part, previous, GetPosition(root), _transforms![root]);
                batch.Instances[part.InstanceIndex] = instance;
                // Hiding the old pose first tells the renderer that the new one is not a continuation of its motion.
                if (cut && previous.Visible && instance.Visible)
                    batch.SetInstance(renderer, part.InstanceIndex, instance with { Visible = false });
                batch.SetInstance(renderer, part.InstanceIndex, in instance);
            }
            cut = false;
            _queued![root] = false;
        }
        _dirty.Clear();
        if (_skinnedBatches is { } skinned)
        {
            for (int i = 0; i < skinned.Count; i++)
                skinned[i].SubmitPalettes(renderer);
        }
    }
}
