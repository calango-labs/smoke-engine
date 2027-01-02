using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using Smoke.Mathematics;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Smoke.Graphics.Vulkan;

public sealed unsafe partial class VulkanViewportRenderer
{
    private readonly Dictionary<MeshBatchHandle, MeshBatch> _meshBatches = [];
    // While the first scene is uploaded in steps (DeferSceneUploads) the batches wait here, out of every draw and culling loop.
    private readonly Dictionary<MeshBatchHandle, MeshBatch> _deferredMeshBatches = [];
    private MeshBatch[] _orderedBatches = [];
    private float[] _orderedBatchDistances = [];
    private int _orderedBatchCount;

    private bool TryGetMeshBatch(MeshBatchHandle handle, out MeshBatch batch) =>
        _meshBatches.TryGetValue(handle, out batch!) || _deferredMeshBatches.TryGetValue(handle, out batch!);
    private int _nextMeshBatch;
    private int _morphBatchCount;

    internal bool HasMorphDirectMemory() =>
        HasMemoryType(MemoryPropertyFlags.DeviceLocalBit | MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit);

    internal void CreateMorphVertexBuffer(ulong size, MemoryPropertyFlags memoryProperties, ref GpuBuffer buffer) =>
        CreateBuffer(size, BufferUsageFlags.VertexBufferBit | BufferUsageFlags.TransferDstBit, memoryProperties, ref buffer, suballocate: false);

    internal void WriteMorphVertexBuffer(in GpuBuffer buffer, ReadOnlySpan<byte> data) =>
        WriteGeometryBuffer(in buffer, data);

    internal void DestroyMorphVertexBuffer(in GpuBuffer buffer)
    {
        if (buffer.Handle.Handle != 0)
            DestroyBuffer(in buffer);
    }

    private void UpdateMorphBatchesForFrame(int frameSlot)
    {
        foreach (var batch in _meshBatches.Values)
        {
            if (batch.MorphState is { } morph && batch.Geometry is { } geometry)
                geometry.MorphVertexBuffer = morph.UpdateForFrame(frameSlot);
        }
        foreach (var batch in _skinnedBatches.Values)
        {
            if (batch.MorphState is { } morph && batch.Geometry is { } geometry)
                geometry.MorphVertexBuffer = morph.UpdateForFrame(frameSlot);
        }
    }

    /// <summary>Number of meshes with recorded draws in the last successful present, including the primary mesh.</summary>
    public int LastPresentedMeshBatchCount { get; private set; }

    /// <summary>Previews resident batches with an orbit camera fitted to their world bounds.</summary>
    /// <remarks>Releases the primary mesh. Call SetMesh to enable the primary mesh again.</remarks>
    public void SetBatchPreview(string name, Vector3 boundsMin, Vector3 boundsMax)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        FitBounds(boundsMin, boundsMax);
        RetireGeometry(_geometry);
        _geometry = null;
        _primaryMeshEnabled = false;
        _pendingMesh = null;
        _meshInstances = null;
        _meshMaterials = default;
        _primaryHasSoftParticles = false;
        _primaryIsPureTranslucent = false;
        _meshPrimitives = default;
        _meshBounds = default;
        _followCamera = null;
        _customCamera = null;
        MeshName = name;
        _uploadedMesh = new(name, 0, 0);
    }

    /// <summary>Updates the world bounds that directional shadows cover, and that the preview camera frames.</summary>
    public void SetSceneBounds(Vector3 boundsMin, Vector3 boundsMax)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        FitBounds(boundsMin, boundsMax);
        _shadowCascadeCache.InvalidateAll();
    }

    /// <summary>Adds a resident mesh with explicit poses to the same camera and render pass as the primary mesh.</summary>
    /// <remarks>Call on the renderer thread. The batch keeps its own poses and survives primary mesh replacement and resize.
    /// Keep the supplied texture data unchanged until the first render if called before initialization.</remarks>
    public MeshBatchHandle AddMeshBatch(MeshData mesh, ReadOnlySpan<ViewportMeshInstance> poses,
        ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(mesh);
        if (poses.IsEmpty)
            throw new ArgumentException("A mesh batch requires at least one pose.", nameof(poses));
        ValidateTextureBindings(mesh, images.Span, textures.Span);

        var instances = new ViewportMeshInstance[poses.Length];
        for (var index = 0; index < instances.Length; index++)
            instances[index] = ValidateInstance(poses[index], nameof(poses));
        var handle = new MeshBatchHandle(checked(++_nextMeshBatch));
        var batch = new MeshBatch(mesh, GetMeshBounds(mesh), instances, images, textures);
        if (mesh.MorphTargets is { } morphTargets)
        {
            batch.MorphState = new VulkanMorphBatchState(this, mesh, morphTargets, MaxFramesInFlight);
            _morphBatchCount++;
        }
        if (_externalLoading && DeferSceneUploads)
        {
            _deferredMeshBatches.Add(handle, batch);
            _loadQueue.Add(handle);
        }
        else
        {
            if (_device.Handle != 0)
            {
                try
                {
                    UploadBatch(batch);
                }
                catch
                {
                    DisposeBatchMorphState(batch);
                    throw;
                }
            }
            AddResidentBatch(handle, batch);
        }
        if (HasShadowCaster(instances))
            _shadowCascadeCache.InvalidateAll();
        return handle;
    }

    /// <summary>
    /// Adds a resident LOD mesh batch that shares GPU textures and material descriptors with <paramref name="sourceBatch"/>,
    /// avoiding duplicate VRAM texture uploads.
    /// </summary>
    public MeshBatchHandle AddMeshBatchSharedMaterials(MeshBatchHandle sourceBatch, MeshData mesh, ReadOnlySpan<ViewportMeshInstance> poses)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(mesh);
        if (poses.IsEmpty)
            throw new ArgumentException("A mesh batch requires at least one pose.", nameof(poses));
        if (!_meshBatches.ContainsKey(sourceBatch) && !_deferredMeshBatches.ContainsKey(sourceBatch))
            throw new ArgumentOutOfRangeException(nameof(sourceBatch), "The source mesh batch does not exist.");

        var instances = new ViewportMeshInstance[poses.Length];
        for (var index = 0; index < instances.Length; index++)
            instances[index] = ValidateInstance(poses[index], nameof(poses));
        var handle = new MeshBatchHandle(checked(++_nextMeshBatch));
        var batch = new MeshBatch(mesh, GetMeshBounds(mesh), instances, default, default, sourceBatch);
        if (mesh.MorphTargets is { } morphTargets)
        {
            batch.MorphState = new VulkanMorphBatchState(this, mesh, morphTargets, MaxFramesInFlight);
            _morphBatchCount++;
        }
        if (_externalLoading && DeferSceneUploads)
        {
            _deferredMeshBatches.Add(handle, batch);
            _loadQueue.Add(handle);
        }
        else
        {
            if (_device.Handle != 0)
            {
                try
                {
                    UploadBatch(batch);
                }
                catch
                {
                    DisposeBatchMorphState(batch);
                    throw;
                }
            }
            AddResidentBatch(handle, batch);
        }
        if (HasShadowCaster(instances))
            _shadowCascadeCache.InvalidateAll();
        return handle;
    }

    public void SetMeshBatchMorphWeights(MeshBatchHandle batchHandle, ReadOnlySpan<float> weights)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!TryGetMeshBatch(batchHandle, out var batch))
            throw new ArgumentOutOfRangeException(nameof(batchHandle), "The mesh batch does not exist.");
        if (batch.MorphState is null)
            throw new InvalidOperationException("The mesh batch does not have morph targets.");
        if (batch.MorphState.SetWeights(weights) && HasShadowCaster(batch.Instances))
            _shadowCascadeCache.InvalidateAll();
    }

    public void SetGrassCardCullRange(MeshBatchHandle batchHandle, MeshDistanceRange range)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (TryGetMeshBatch(batchHandle, out var batch))
            batch.GrassCardCullRange = range;
    }

    /// <summary>Sets alternate geometry for the outermost directional shadow cascade only.</summary>
    public bool SetDistantShadowMesh(MeshBatchHandle batchHandle, MeshData? mesh)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!TryGetMeshBatch(batchHandle, out var batch))
            return false;
        if (mesh is null)
        {
            RetireGeometry(batch.DistantShadowGeometry);
            batch.DistantShadowGeometry = null;
            batch.DistantShadowMesh = null;
            return true;
        }

        if (mesh.Materials.Length != batch.Materials.Length)
            throw new ArgumentException("Distant shadow geometry must have the same material slots as its color mesh.", nameof(mesh));
        for (var i = 0; i < mesh.Materials.Length; i++)
        {
            if (mesh.Materials.Span[i].AlphaMode != batch.Materials.Span[i].AlphaMode)
                throw new ArgumentException("Distant shadow geometry must preserve each material alpha mode.", nameof(mesh));
        }
        var colorBounds = batch.Bounds;
        var shadowBounds = GetMeshBounds(mesh);
        const float boundsTolerance = 0.001f;
        if (shadowBounds.Min.X < colorBounds.Min.X - boundsTolerance || shadowBounds.Min.Y < colorBounds.Min.Y - boundsTolerance ||
            shadowBounds.Min.Z < colorBounds.Min.Z - boundsTolerance || shadowBounds.Max.X > colorBounds.Max.X + boundsTolerance ||
            shadowBounds.Max.Y > colorBounds.Max.Y + boundsTolerance || shadowBounds.Max.Z > colorBounds.Max.Z + boundsTolerance)
            throw new ArgumentException("Distant shadow geometry must fit within its color mesh bounds.", nameof(mesh));

        MeshResources? replacement = null;
        if (UseCoarseDistantTerrainShadows && _device.Handle != 0 && batch.Geometry is { } source)
        {
            replacement = UploadGeometry(mesh.Vertices.Span, MemoryMarshal.AsBytes(mesh.Indices.Span),
                mesh.Materials.Span, default, default, sharedMaterials: source);
        }
        RetireGeometry(batch.DistantShadowGeometry);
        batch.DistantShadowGeometry = replacement;
        batch.DistantShadowMesh = mesh;
        return true;
    }

    /// <summary>
    /// Replaces every pose of a resident batch, keeping its mesh, textures and GPU buffers. The new set may be any length, empty
    /// included (nothing is drawn). Rebuilding a field of instances this way costs the CPU-side culling arrays only, where removing
    /// and adding a batch uploads the geometry again and waits for it on discrete GPUs.
    /// </summary>
    /// <remarks>Call on the renderer thread, between frames.</remarks>
    public bool ReplaceMeshBatchInstances(MeshBatchHandle batchHandle, ReadOnlySpan<ViewportMeshInstance> poses)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!TryGetMeshBatch(batchHandle, out var batch))
            throw new ArgumentOutOfRangeException(nameof(batchHandle));
        var hadShadowCaster = HasShadowCaster(batch.Instances);
        batch.Resize(poses.Length);
        var instances = batch.Instances;
        for (var index = 0; index < instances.Length; index++)
            instances[index] = ValidateInstance(poses[index], nameof(poses));
        PrepareInstanceBounds(in batch.Bounds, instances, batch.TransformedBounds);
        batch.RefreshSimdBounds();
        batch.SelectionReuse.Invalidate();
        if (hadShadowCaster || HasShadowCaster(instances))
            _shadowCascadeCache.InvalidateAll();
        return true;
    }

    /// <summary>Updates a resident batch pose without replacing its mesh.</summary>
    public void SetMeshBatchInstance(MeshBatchHandle batchHandle, int index, ViewportMeshInstance instance)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!TryGetMeshBatch(batchHandle, out var batch))
            throw new ArgumentOutOfRangeException(nameof(batchHandle));
        if ((uint)index >= (uint)batch.Instances.Length)
            throw new ArgumentOutOfRangeException(nameof(index));
        var previous = batch.Instances[index];
        if ((previous.Dent != instance.Dent || previous.DeformationLatticeSlot != instance.DeformationLatticeSlot) &&
            (previous.CastsShadow || instance.CastsShadow))
            _shadowCascadeCache.InvalidateAll();
        SetPreparedInstance(in batch.Bounds, ref batch.Instances[index], ref batch.TransformedBounds[index], instance);
        _computePost.Motion.Track(batch.InstanceStorage, index, previous);
        batch.SimdBounds?.Set(index, in batch.TransformedBounds[index]);
        batch.SelectionReuse.Invalidate();
    }

    /// <summary>Retires a batch and its Vulkan resources after its last submitted draw completes.</summary>
    public bool RemoveMeshBatch(MeshBatchHandle batchHandle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!TryGetMeshBatch(batchHandle, out var batch))
            return false;
        var hadShadowCaster = HasShadowCaster(batch.Instances);
        if (batch.MorphState is not null)
        {
            if (batch.Geometry is { } morphedGeometry)
                morphedGeometry.MorphBufferOwner = batch.MorphState;
            else
                batch.MorphState.Dispose();
            batch.MorphState = null;
            _morphBatchCount--;
        }
        if (ReleaseBatchGeometry(batch) is { } retired)
            RetireGeometry(retired);
        RetireGeometry(batch.DistantShadowGeometry);
        if (hadShadowCaster)
            _shadowCascadeCache.InvalidateAll();
        if (!_meshBatches.Remove(batchHandle))
            return _deferredMeshBatches.Remove(batchHandle);
        if (batch.HasSoftParticleMaterial)
            _softParticleBatchCount--;
        return true;
    }

    private static bool HasShadowCaster(ReadOnlySpan<ViewportMeshInstance> instances)
    {
        for (var i = 0; i < instances.Length; i++)
        {
            if (instances[i].Visible && instances[i].CastsShadow)
                return true;
        }
        return false;
    }

    private static MeshResources? ReleaseBatchGeometry(MeshBatch batch)
    {
        var geometry = batch.Geometry;
        batch.Geometry = null;
        if (geometry is null || --geometry.StaticBatchUses != 0)
            return null;
        if (batch.LodKey is { } key)
            batch.LodOwner!.SharedLods!.Remove(key);
        return geometry;
    }

    private void DisposeBatchMorphState(MeshBatch batch)
    {
        if (batch.MorphState is null)
            return;
        batch.MorphState.Dispose();
        batch.MorphState = null;
        _morphBatchCount--;
    }

    private void UploadBatch(MeshBatch batch)
    {
        var pending = batch.Pending!.Value;
        if (batch.SharedMaterialsSourceBatch is MeshBatchHandle sourceHandle && TryGetMeshBatch(sourceHandle, out var sourceBatch))
        {
            if (sourceBatch.Geometry is null && sourceBatch.Pending is not null)
                UploadBatch(sourceBatch);
            if (sourceBatch.Geometry is { } sourceGeometry)
            {
                // Identity, not equal material slots, establishes that the vertices and indices match.
                // Each child still owns its poses, culling scratch and shadow selection.
                // Morphed batches must own their own MeshResources so their MorphVertexBuffer is never shared.
                if (batch.MorphState is not null)
                {
                    batch.Geometry = UploadGeometry(
                        pending.Mesh.Vertices.Span, MemoryMarshal.AsBytes(pending.Mesh.Indices.Span),
                        pending.Mesh.Materials.Span, default, default, sharedMaterials: sourceGeometry,
                        bounds: batch.Bounds, ownerBatch: batch);
                    PrepareMeshMetadata(batch.Geometry, pending.Mesh);
                }
                else if (sourceBatch.MorphState is null && sourceBatch.SourceMesh is { } weak && weak.TryGetTarget(out var original) &&
                    ReferenceEquals(original, pending.Mesh))
                {
                    batch.Geometry = sourceGeometry;
                    sourceGeometry.StaticBatchUses++;
                }
                else
                {
                    batch.LodOwner = sourceBatch;
                    batch.LodKey = pending.Mesh;
                    var lods = sourceBatch.SharedLods ??= new(ReferenceEqualityComparer.Instance);
                    if (lods.TryGetValue(pending.Mesh, out var geometry))
                    {
                        batch.Geometry = geometry;
                        geometry.StaticBatchUses++;
                    }
                    else
                    {
                        batch.Geometry = UploadGeometry(
                            pending.Mesh.Vertices.Span, MemoryMarshal.AsBytes(pending.Mesh.Indices.Span),
                            pending.Mesh.Materials.Span, default, default, sharedMaterials: sourceGeometry);
                        PrepareMeshMetadata(batch.Geometry, pending.Mesh);
                        lods.Add(pending.Mesh, batch.Geometry);
                    }
                }
                batch.Pending = null;
                if (UseCoarseDistantTerrainShadows)
                    UploadDistantShadowMesh(batch);
                return;
            }
        }
        batch.Geometry = UploadGeometry(pending.Mesh.Vertices.Span,
            MemoryMarshal.AsBytes(pending.Mesh.Indices.Span), pending.Mesh.Materials.Span,
            pending.Images.Span, pending.Textures.Span, bounds: batch.Bounds, ownerBatch: batch);
        PrepareMeshMetadata(batch.Geometry, pending.Mesh);
        batch.Pending = null;
        if (UseCoarseDistantTerrainShadows)
            UploadDistantShadowMesh(batch);
    }

    private void UpdateDistantShadowMeshes(bool enabled)
    {
        if (_device.Handle == 0)
            return;
        foreach (var batch in _meshBatches.Values)
            UpdateDistantShadowMesh(batch, enabled);
        foreach (var batch in _deferredMeshBatches.Values)
            UpdateDistantShadowMesh(batch, enabled);
    }

    private void UpdateDistantShadowMesh(MeshBatch batch, bool enabled)
    {
        if (enabled)
        {
            if (batch.Geometry is not null)
                UploadDistantShadowMesh(batch);
        }
        else
        {
            RetireGeometry(batch.DistantShadowGeometry);
            batch.DistantShadowGeometry = null;
        }
    }

    private void UploadDistantShadowMesh(MeshBatch batch)
    {
        if (batch.DistantShadowGeometry is not null || batch.DistantShadowMesh is not { } mesh || batch.Geometry is not { } source)
            return;
        batch.DistantShadowGeometry = UploadGeometry(
            mesh.Vertices.Span, MemoryMarshal.AsBytes(mesh.Indices.Span),
            mesh.Materials.Span, default, default, sharedMaterials: source);
    }

    private static ViewFrustum.TransformedBox[] PrepareBatchBounds(in BoundingBox3 bounds, ReadOnlySpan<ViewportMeshInstance> instances)
    {
        var prepared = new ViewFrustum.TransformedBox[instances.Length];
        PrepareInstanceBounds(in bounds, instances, prepared);
        return prepared;
    }

    /// <summary>
    /// A resident mesh with its poses and the culling arrays sized to them. The arrays only grow: a batch whose poses are replaced
    /// (<see cref="ReplaceMeshBatchInstances"/>) reuses them, and <see cref="Count"/> says how many entries are live.
    /// </summary>
    private sealed class MeshBatch
    {
        private ViewportMeshInstance[] _instances;
        private ViewFrustum.TransformedBox[] _transformedBounds;
        private int _count;

        public MeshBatch(MeshData mesh, BoundingBox3 bounds, ViewportMeshInstance[] instances,
            ReadOnlyMemory<RgbaTextureImage> images, ReadOnlyMemory<MeshTexture> textures,
            MeshBatchHandle? sharedMaterialsSourceBatch = null)
        {
            Pending = (mesh, images, textures);
            if (sharedMaterialsSourceBatch is null)
                SourceMesh = new(mesh);
#if SMOKE_UPLOAD_DIAGNOSTICS
            DiagnosticName = mesh.Name;
            MemoryCategory = mesh.MemoryCategory;
#endif
            SharedMaterialsSourceBatch = sharedMaterialsSourceBatch;
            Bounds = bounds;
            Primitives = mesh.Primitives;
            Materials = mesh.Materials;
            HasBlendMaterial = HasBlend(mesh.Materials.Span);
            HasOpaqueMaterial = !IsOnlyBlend(mesh.Materials.Span);
            HasSoftParticleMaterial = HasSoftParticle(mesh.Materials.Span);
            _instances = instances;
            _count = instances.Length;
            _transformedBounds = PrepareBatchBounds(in bounds, instances);
            Selection = new int[_count];
            SortDistances = new float[_count];
            ShadowCandidates = new int[_count];
            CasterSelection = new int[_count * MaxShadowCascades];
        }

        public (MeshData Mesh, ReadOnlyMemory<RgbaTextureImage> Images, ReadOnlyMemory<MeshTexture> Textures)? Pending;
        // Do not pin the source vertex arrays after upload. LOD entries live only while in use.
        public readonly WeakReference<MeshData>? SourceMesh;
        public Dictionary<MeshData, MeshResources>? SharedLods;
        public MeshBatch? LodOwner;
        public MeshData? LodKey;
#if SMOKE_UPLOAD_DIAGNOSTICS
        public readonly string DiagnosticName;
        public readonly MeshMemoryCategory MemoryCategory;
#endif
        public readonly MeshBatchHandle? SharedMaterialsSourceBatch;
        public readonly BoundingBox3 Bounds;
        public MeshDistanceRange? GrassCardCullRange;
        public readonly ReadOnlyMemory<MeshPrimitive> Primitives;
        public readonly ReadOnlyMemory<MeshMaterial> Materials;
        /// <summary>Whether any material is alpha-blended (drawn again in the blend pass); fixed for the mesh.</summary>
        public readonly bool HasBlendMaterial;
        /// <summary>Whether any material is opaque or alpha-masked (drawn in the opaque pass); fixed for the mesh.</summary>
        public readonly bool HasOpaqueMaterial;
        public bool IsPureTranslucent => HasBlendMaterial && !HasOpaqueMaterial;
        /// <summary>Whether any blended material uses depth-buffer soft particle fading; fixed for the mesh.</summary>
        public readonly bool HasSoftParticleMaterial;
        public int PackedFirstInstance;
        public BatchSimdBounds? SimdBounds;
        public readonly SelectionReuse SelectionReuse = new();
        public int[] Selection;
        public float[] SortDistances;
        public int[] ShadowCandidates;
        public int[] CasterSelection;
        public readonly int[] CasterCounts = new int[MaxShadowCascades];
        public int[] LocalShadowCasterSelection = [];
        public readonly int[] LocalShadowCasterCounts = new int[LocalShadowAtlasLayout.MaxShadowLights];
        public int VisibleCount;
        public bool HasPartialOpacity;
        public int GpuCullCommandIndex = -1;
        public int GpuCullBatchIndex = -1;
        public int GpuCullCommandCount;
        public int ShadowCandidateCount;
        public int CasterCount;
        public int LocalCasterCount;
        public MeshResources? Geometry;
        public VulkanMorphBatchState? MorphState;
        public MeshData? DistantShadowMesh;
        public MeshResources? DistantShadowGeometry;

        public int Count => _count;
        public ViewportMeshInstance[] InstanceStorage => _instances;
        public Span<ViewportMeshInstance> Instances => _instances.AsSpan(0, _count);
        public Span<ViewFrustum.TransformedBox> TransformedBounds => _transformedBounds.AsSpan(0, _count);

        /// <summary>Sets the number of poses, growing the arrays only past their largest size so far.</summary>
        public void Resize(int count)
        {
            if (count > _instances.Length)
            {
                var capacity = Math.Max(count, _instances.Length + _instances.Length / 2);
                _instances = new ViewportMeshInstance[capacity];
                _transformedBounds = new ViewFrustum.TransformedBox[capacity];
                Selection = new int[capacity];
                SortDistances = new float[capacity];
                ShadowCandidates = new int[capacity];
                CasterSelection = new int[capacity * MaxShadowCascades];
            }
            _count = count;
            VisibleCount = 0;
            ShadowCandidateCount = 0;
            CasterCount = 0;
            LocalCasterCount = 0;
            Array.Clear(CasterCounts);
            Array.Clear(LocalShadowCasterCounts);
            var requiredLocal = _count * LocalShadowAtlasLayout.MaxShadowLights;
            if (LocalShadowCasterSelection.Length > 0 && LocalShadowCasterSelection.Length < requiredLocal)
                LocalShadowCasterSelection = new int[_instances.Length * LocalShadowAtlasLayout.MaxShadowLights];
        }

        /// <summary>Rebuilds the SIMD bounds after the poses changed (they are created on first use for large batches).</summary>
        public void RefreshSimdBounds() => SimdBounds?.Refill(TransformedBounds);

        public Span<int> GetCascadeCasters(int cascade) =>
            CasterSelection.AsSpan(cascade * _count, _count);

        public Span<int> GetLocalCascadeCasters(int localSlot)
        {
            var required = _count * LocalShadowAtlasLayout.MaxShadowLights;
            if (LocalShadowCasterSelection.Length < required)
                LocalShadowCasterSelection = new int[required];
            return LocalShadowCasterSelection.AsSpan(localSlot * _count, _count);
        }

        public ReadOnlySpan<int> GetSelectedLocalCasters(int localSlot) =>
            LocalShadowCasterSelection.Length == 0
                ? default
                : LocalShadowCasterSelection.AsSpan(localSlot * _count, LocalShadowCasterCounts[localSlot]);

        public ReadOnlySpan<int> GetSelectedCasters(int cascade) =>
            CasterSelection.AsSpan(cascade * _count, CasterCounts[cascade]);

        private static bool HasBlend(ReadOnlySpan<MeshMaterial> materials)
        {
            foreach (ref readonly var material in materials)
            {
                if (material.UsesTranslucentPass)
                    return true;
            }
            return false;
        }

        public static bool IsOnlyBlend(ReadOnlySpan<MeshMaterial> materials)
        {
            if (materials.IsEmpty)
                return false;
            foreach (ref readonly var material in materials)
            {
                if (!material.UsesTranslucentPass)
                    return false;
            }
            return true;
        }

        public static bool HasSoftParticle(ReadOnlySpan<MeshMaterial> materials)
        {
            foreach (ref readonly var material in materials)
            {
                if (material.AlphaMode == MaterialAlphaMode.Blend &&
                    float.IsFinite(material.SoftParticleDistance) &&
                    material.SoftParticleDistance > 0f)
                    return true;
            }
            return false;
        }
    }
}
