using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using Smoke.Mathematics;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using VkBuffer = Silk.NET.Vulkan.Buffer;

namespace Smoke.Graphics.Vulkan;

/// <summary>GPU skinning work for a successful present. Ticks are CPU stopwatch ticks.</summary>
/// <remarks>
/// <see cref="Instances"/> counts color-pass poses. Palette counts include the palettes of shadow casters outside the
/// camera frustum. Casters reuse current palettes. PaletteBytes also includes previous poses and their roots.
/// </remarks>
public readonly record struct VulkanSkinningSubmission(int Instances, int PaletteMatrices, int PaletteBytes, long PackTicks);

public sealed unsafe partial class VulkanViewportRenderer
{
    // Matches vertex binding 1 in the skinned viewport pipeline.
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private readonly record struct GpuSkinnedInstance(Vector3 Position, Quaternion Orientation, Vector3 Scale, Vector4 Tint,
        uint PaletteOffset);

    private readonly Dictionary<SkinnedBatchHandle, SkinnedBatch> _skinnedBatches = [];
    private DescriptorSetLayout _paletteLayout => _paletteDescriptors.Layout;
    private DescriptorSet _paletteSet => _paletteDescriptors.CurrentSet;
    private PipelineLayout _skinnedPipelineLayout;
    private Pipeline _prelimSkinnedPipeline;
    private Pipeline _skinnedShadowPipeline;
    private Pipeline _skinnedMaskedShadowPipeline;
    private int _skinnedPackFrame;
    private GpuBuffer _skinnedInstanceBuffer => _skinnedInstanceRing.CurrentBuffer;

    public VulkanSkinningSubmission LastPresentedSkinning { get; private set; }

    /// <summary>
    /// Adds a skinned mesh drawn once per pose with its own joint palette. Returns a renderer-scoped batch ID shared
    /// with <see cref="AddMeshBatch"/>.
    /// </summary>
    /// <remarks>
    /// The bounds are a conservative model-space box for every animated pose, used for frustum culling. Skinned batches
    /// always draw with GPU instancing. Palettes start at identity, which renders the bind pose. Call on the renderer
    /// thread; keep the supplied texture data unchanged until the first render if called before initialization.
    /// </remarks>
    public SkinnedBatchHandle AddSkinnedMeshBatch(SkinnedMeshData mesh, ReadOnlySpan<ViewportMeshInstance> poses, Vector3 boundsMin, Vector3 boundsMax,
        ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(mesh);
        ValidateSkinnedPoses(poses, boundsMin, boundsMax);
        ValidateTextureBindings(mesh.Mesh, images.Span, textures.Span);

        var instances = new ViewportMeshInstance[poses.Length];
        for (var index = 0; index < instances.Length; index++)
            instances[index] = ValidateInstance(poses[index], nameof(poses));
        var handle = new SkinnedBatchHandle(checked(++_nextMeshBatch));
        var batch = new SkinnedBatch(mesh, instances, new BoundingBox3(boundsMin, boundsMax), images, textures);
        if (mesh.Mesh.MorphTargets is { } morphTargets)
        {
            batch.MorphState = new VulkanMorphBatchState(this, mesh.Mesh, morphTargets, MaxFramesInFlight);
            _morphBatchCount++;
        }
        if (instances.Length >= Vector<float>.Count)
            batch.SimdBounds = new BatchSimdBounds(batch.TransformedBounds);
        if (_device.Handle != 0)
        {
            try
            {
                UploadSkinnedBatch(batch);
            }
            catch
            {
                DisposeSkinnedBatchMorphState(batch);
                throw;
            }
        }
        _skinnedBatches.Add(handle, batch);
        IncludeShadowBounds(instances, batch.TransformedBounds);
        _shadowCascadeCache.InvalidateAll();
        return handle;
    }

    /// <summary>
    /// Adds a skinned mesh batch that shares GPU textures and material descriptors with <paramref name="sourceBatch"/>,
    /// avoiding duplicate VRAM uploads across outfit cache permutations.
    /// </summary>
    public SkinnedBatchHandle AddSkinnedMeshBatchSharedMaterials(SkinnedBatchHandle sourceBatch, SkinnedMeshData mesh,
        ReadOnlySpan<ViewportMeshInstance> poses, Vector3 boundsMin, Vector3 boundsMax)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(mesh);
        ValidateSkinnedPoses(poses, boundsMin, boundsMax);
        if (!_skinnedBatches.ContainsKey(sourceBatch))
            throw new ArgumentOutOfRangeException(nameof(sourceBatch), "The source skinned mesh batch does not exist.");

        var instances = new ViewportMeshInstance[poses.Length];
        for (var index = 0; index < instances.Length; index++)
            instances[index] = ValidateInstance(poses[index], nameof(poses));
        var handle = new SkinnedBatchHandle(checked(++_nextMeshBatch));
        var batch = new SkinnedBatch(mesh, instances, new BoundingBox3(boundsMin, boundsMax), default, default, sourceBatch);
        if (mesh.Mesh.MorphTargets is { } morphTargets)
        {
            batch.MorphState = new VulkanMorphBatchState(this, mesh.Mesh, morphTargets, MaxFramesInFlight);
            _morphBatchCount++;
        }
        if (instances.Length >= Vector<float>.Count)
            batch.SimdBounds = new BatchSimdBounds(batch.TransformedBounds);
        if (_device.Handle != 0)
        {
            try
            {
                UploadSkinnedBatch(batch);
            }
            catch
            {
                DisposeSkinnedBatchMorphState(batch);
                throw;
            }
        }
        _skinnedBatches.Add(handle, batch);
        IncludeShadowBounds(instances, batch.TransformedBounds);
        _shadowCascadeCache.InvalidateAll();
        return handle;
    }

    /// <summary>Copies one palette per pose, in pose order, with <see cref="SkinnedMeshData.JointCount"/> matrices each.</summary>
    /// <remarks>
    /// Entries map bind-space positions to the pose's model space in <c>System.Numerics</c> row-vector order. The renderer
    /// uploads the palettes of visible poses on the next frame.
    /// </remarks>
    public void SetSkinnedMeshPalettes(SkinnedBatchHandle batchHandle, ReadOnlySpan<Matrix4x4> palettes)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var batch = GetSkinnedBatch(batchHandle);
        if (palettes.Length != batch.Palettes.Length)
            throw new ArgumentException($"Expected {batch.Palettes.Length} palette matrices.", nameof(palettes));
        palettes.CopyTo(batch.Palettes);
    }

    public void SetSkinnedMeshMorphWeights(SkinnedBatchHandle batchHandle, ReadOnlySpan<float> weights)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var batch = GetSkinnedBatch(batchHandle);
        if (batch.MorphState is null)
            throw new InvalidOperationException("The skinned mesh batch does not have morph targets.");
        if (batch.MorphState.SetWeights(weights) && HasShadowCaster(batch.Instances))
            _shadowCascadeCache.InvalidateAll();
    }

    /// <summary>
    /// Replaces every pose and the bounds of a resident skinned batch, keeping its mesh, textures and GPU buffers.
    /// Poses that stay at their index keep their palette and motion history. New ones start at identity palettes.
    /// </summary>
    /// <remarks>Call on the renderer thread, between frames.</remarks>
    public bool ReplaceSkinnedMeshBatchInstances(SkinnedBatchHandle batchHandle, ReadOnlySpan<ViewportMeshInstance> poses,
        Vector3 boundsMin, Vector3 boundsMax)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var batch = GetSkinnedBatch(batchHandle);
        ValidateSkinnedPoses(poses, boundsMin, boundsMax);
        var instances = new ViewportMeshInstance[poses.Length];
        for (var index = 0; index < instances.Length; index++)
            instances[index] = ValidateInstance(poses[index], nameof(poses));
        batch.Replace(instances, new BoundingBox3(boundsMin, boundsMax));
        IncludeShadowBounds(instances, batch.TransformedBounds);
        _shadowCascadeCache.InvalidateAll();
        return true;
    }

    private static void ValidateSkinnedPoses(ReadOnlySpan<ViewportMeshInstance> poses, Vector3 boundsMin, Vector3 boundsMax)
    {
        if (poses.IsEmpty)
            throw new ArgumentException("A skinned mesh batch requires at least one pose.", nameof(poses));
        if (!IsFinite(boundsMin) || !IsFinite(boundsMax) ||
            boundsMax.X < boundsMin.X || boundsMax.Y < boundsMin.Y || boundsMax.Z < boundsMin.Z)
            throw new ArgumentOutOfRangeException(nameof(boundsMax), "Skinned mesh bounds must be finite and ordered.");
    }

    /// <summary>Updates one pose of a skinned batch.</summary>
    public void SetSkinnedMeshInstance(SkinnedBatchHandle batchHandle, int index, ViewportMeshInstance instance)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var batch = GetSkinnedBatch(batchHandle);
        if ((uint)index >= (uint)batch.Instances.Length)
            throw new ArgumentOutOfRangeException(nameof(index));
        SetPreparedInstance(in batch.Bounds, ref batch.Instances[index], ref batch.TransformedBounds[index], instance);
        if (instance.Visible)
            _shadowBounds.Include(in batch.TransformedBounds[index]);
        if (!instance.Visible || instance.Opacity == 0)
            batch.LastColorFrame[index] = 0;
        batch.SimdBounds?.Set(index, in batch.TransformedBounds[index]);
    }

    /// <summary>Retires a skinned batch and its Vulkan resources after its last submitted draw completes.</summary>
    public bool RemoveSkinnedMeshBatch(SkinnedBatchHandle batchHandle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_skinnedBatches.TryGetValue(batchHandle, out var batch))
            return false;
        if (batch.MorphState is not null)
        {
            if (batch.Geometry is { } morphedGeometry)
                morphedGeometry.MorphBufferOwner = batch.MorphState;
            else
                batch.MorphState.Dispose();
            batch.MorphState = null;
            _morphBatchCount--;
        }
        RetireGeometry(batch.Geometry, defer: true);
        _shadowCascadeCache.InvalidateAll();
        return _skinnedBatches.Remove(batchHandle);
    }

    private void DisposeSkinnedBatchMorphState(SkinnedBatch batch)
    {
        if (batch.MorphState is null)
            return;
        batch.MorphState.Dispose();
        batch.MorphState = null;
        _morphBatchCount--;
    }

    private SkinnedBatch GetSkinnedBatch(SkinnedBatchHandle batchHandle) =>
        _skinnedBatches.TryGetValue(batchHandle, out var batch)
            ? batch
            : throw new ArgumentOutOfRangeException(nameof(batchHandle), "The skinned mesh batch does not exist.");

    private void UploadSkinnedBatch(SkinnedBatch batch)
    {
        var pending = batch.Pending!.Value;
        var mesh = pending.Mesh.Mesh;
        MeshResources? shared = null;
        SkinnedBatch? sourceBatch = null;
        if (batch.SharedMaterialsSourceBatch is { } sourceHandle &&
            _skinnedBatches.TryGetValue(sourceHandle, out sourceBatch))
        {
            if (sourceBatch.Geometry is null && sourceBatch.Pending is not null)
                UploadSkinnedBatch(sourceBatch);
            shared = sourceBatch.Geometry;
        }

        var weights = pending.Mesh.Weights.Span;
        var packedWeights = System.Buffers.ArrayPool<CompressedSkinWeights>.Shared.Rent(weights.Length);
        try
        {
            var packedSlice = packedWeights.AsSpan(0, weights.Length);
            CompressedSkinWeights.Pack(weights, packedSlice);
            var indices = batch.Lods is null ? mesh.Indices.Span : SkinnedLods.JoinIndices(pending.Mesh);
            batch.Geometry = UploadGeometry(mesh.Vertices.Span, MemoryMarshal.AsBytes(indices),
                mesh.Materials.Span, pending.Images.Span, pending.Textures.Span, MemoryMarshal.AsBytes(packedSlice),
                sharedMaterials: shared, bounds: batch.Bounds, ownerSkinnedBatch: batch);
            PrepareMeshMetadata(batch.Geometry, mesh);
        }
        finally
        {
            System.Buffers.ArrayPool<CompressedSkinWeights>.Shared.Return(packedWeights);
        }

        if (shared is not null && sourceBatch is not null)
        {
            var sourceMaterials = sourceBatch.Materials.Span;
            var targetMaterials = batch.Materials.Span;
            for (var i = 0; i < targetMaterials.Length && i < batch.Geometry.MaterialDescriptors.Length; i++)
            {
                var matIdx = 0;
                for (var s = 0; s < sourceMaterials.Length; s++)
                {
                    if (sourceMaterials[s] == targetMaterials[i])
                    {
                        matIdx = s;
                        break;
                    }
                }
                if ((uint)matIdx < (uint)shared.MaterialDescriptors.Length)
                    batch.Geometry.MaterialDescriptors[i] = shared.MaterialDescriptors[matIdx];
            }
        }

        batch.Pending = null;
    }

    private void CreatePaletteLayout() => _paletteDescriptors.Create();

    private void EnsureSkinnedPipelines()
    {
        // The preliminary pipeline owns this slot until the asynchronous opaque variant is ready.
        if (_pipelines.SkinnedOpaque.Handle != 0 || _prelimSkinnedPipeline.Handle != 0 ||
            _device.Handle == 0 || _pipelineLayout.Handle == 0)
            return;

        var asyncCompiler = AsyncPipelineCompilationEnabled && _pipelineCreationCacheControlEnabled
            ? _asyncPipelineCompiler
            : null;
        // Skinned variants belong to the same swapchain. Starting a generation here cancels pending scene variants.
        var generation = asyncCompiler?.CurrentGeneration ?? 0;
        var fragmentShader = VulkanShaderLoader.CreateModule(_vk!, _device, "Smoke.Graphics.Vulkan.Shaders.viewport.frag.spv", overrideDirectory: _shaderOverrideDirectory);
        ShaderModule simpleFragmentShader = default;
        ShaderModule prelimFragmentShader = default;
        ShaderModule depthMaskFragmentShader = default;
        try
        {
            simpleFragmentShader = VulkanShaderLoader.CreateModule(_vk!, _device, VulkanAsyncPipelineCompiler.SimpleFragmentResource, overrideDirectory: _shaderOverrideDirectory);
            depthMaskFragmentShader = VulkanShaderLoader.CreateModule(_vk!, _device, "Smoke.Graphics.Vulkan.Shaders.viewport.depth.mask.frag.spv", overrideDirectory: _shaderOverrideDirectory);
            if (asyncCompiler is not null)
                prelimFragmentShader = VulkanShaderLoader.CreateModule(_vk!, _device, "Smoke.Graphics.Vulkan.Shaders.viewport.prelim.frag.spv", overrideDirectory: _shaderOverrideDirectory);
            var pushRange = new PushConstantRange
            {
                StageFlags = ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit,
                Offset = 0,
                Size = (uint)sizeof(SceneConstants)
            };
            CreateSkinnedPipeline(fragmentShader, simpleFragmentShader, prelimFragmentShader, depthMaskFragmentShader, pushRange, asyncCompiler, generation);
        }
        finally
        {
            _vk!.DestroyShaderModule(_device, fragmentShader, null);
            if (simpleFragmentShader.Handle != 0)
                _vk.DestroyShaderModule(_device, simpleFragmentShader, null);
            if (prelimFragmentShader.Handle != 0)
                _vk.DestroyShaderModule(_device, prelimFragmentShader, null);
            if (depthMaskFragmentShader.Handle != 0)
                _vk.DestroyShaderModule(_device, depthMaskFragmentShader, null);
        }
    }

    /// <summary>Creates the skinned variant of the instanced pipeline from the shared pipeline state.</summary>
    private void CreateSkinnedPipeline(
        ShaderModule fragmentShader,
        ShaderModule simpleFragmentShader,
        ShaderModule prelimFragmentShader,
        ShaderModule depthMaskFragmentShader,
        PushConstantRange pushRange,
        VulkanAsyncPipelineCompiler? asyncCompiler,
        int generation) =>
        VulkanSkinnedPipelines.Create(
            _vk!, _device, _pipelineCache, asyncCompiler, generation,
            _baseColorLayout, _shadowSetLayout, _paletteLayout, _bindlessTable.SetLayout,
            _hdrFormat, _depthFormat, _msaaSamples,
            fragmentShader, simpleFragmentShader, prelimFragmentShader, depthMaskFragmentShader,
            pushRange, (uint)sizeof(GpuSkinnedInstance),
            ref _skinnedPipelineLayout, out _prelimSkinnedPipeline, out _pipelines.SkinnedOpaque,
            out _pipelines.SkinnedBlend,
            out _pipelines.SkinnedDepthEqual, out _pipelines.SkinnedSimpleOpaque, out _pipelines.SkinnedSimpleDepthEqual,
            out _pipelines.SkinnedDepthOnly, out _pipelines.SkinnedDepthMask,
            ref _skinnedShadowPipeline, ref _skinnedMaskedShadowPipeline,
            CreateShadowPipeline,
            _shaderOverrideDirectory);

    private void DestroySkinnedPipeline() =>
        VulkanSkinnedPipelines.DestroyAll(
            _vk!, _device,
            ref _prelimSkinnedPipeline,
            ref _pipelines.SkinnedOpaque, ref _pipelines.SkinnedBlend, ref _pipelines.SkinnedDepthEqual,
            ref _pipelines.SkinnedSimpleOpaque, ref _pipelines.SkinnedSimpleDepthEqual,
            ref _pipelines.SkinnedDepthOnly, ref _pipelines.SkinnedDepthMask,
            ref _skinnedShadowPipeline, ref _skinnedMaskedShadowPipeline,
            ref _skinnedPipelineLayout);

    private int SelectSkinnedInstances(ViewFrustum? frustum, Vector3 eye, bool shadowsEnabled, ref int candidates,
        ref bool visibleTransmission,
        SoftwareOcclusionBuffer? occlusionBuffer = null, in Matrix4x4 worldToClip = default,
        in InstanceOpacityContext opacityContext = default)
    {
        // The loading screen shows the sky and a progress bar only.
        if (_loadingFrame)
            return 0;
        var total = 0;
        var sortFrontToBack = FrontToBackSortingEnabled;
        foreach (var batch in _skinnedBatches.Values)
        {
            batch.VisibleCount = SelectVisibleInstances(batch.Instances, batch.Bounds, frustum, eye, batch.Selection,
                shadowsEnabled ? batch.ShadowCandidates : default, out var batchCandidates, out batch.ShadowCandidateCount,
                batch.TransformedBounds, batch.SimdBounds, occlusionBuffer: occlusionBuffer, worldToClip: worldToClip,
                opacityContext: opacityContext);
            if (batch.VisibleCount > 0)
            {
                visibleTransmission |= batch.Geometry?.HasTransmissiveMaterials == true;
                SortSelectionAndAnalyze(batch.Instances, in batch.Bounds, batch.TransformedBounds,
                    batch.Selection.AsSpan(0, batch.VisibleCount), batch.SortDistances,
                    eye, sortFrontToBack, out _, out batch.HasPartialOpacity,
                    opacityContext: opacityContext);
            }
            else
            {
                batch.HasPartialOpacity = false;
            }
            if (batch.Lods is { } lods)
            {
                lods.Update(batch.TransformedBounds, eye, opacityContext.FocalLength);
                lods.Group(batch.Selection.AsSpan(0, batch.VisibleCount), lods.VisibleCounts);
            }
            candidates += batchCandidates;
            total += batch.VisibleCount;
        }
        return total;
    }

    /// <summary>Selects skinned shadow casters with the same visibility flags and conservative bounds as the color pass.</summary>
    private int SelectSkinnedCasters(ReadOnlySpan<ViewFrustum> lightVolumes, uint dirtyMask)
    {
        var total = 0;
        var cascadeCount = lightVolumes.Length;
        foreach (var batch in _skinnedBatches.Values)
        {
            var batchTotal = 0;
            var candidates = batch.ShadowCandidates.AsSpan(0, batch.ShadowCandidateCount);
            for (var cascade = 0; cascade < cascadeCount; cascade++)
            {
                if ((dirtyMask & (1u << cascade)) == 0u)
                {
                    batch.CasterCounts[cascade] = 0;
                    continue;
                }
                var count = SelectShadowCasters(batch.Instances, in batch.Bounds, lightVolumes[cascade], candidates,
                    batch.GetCascadeCasters(cascade), batch.TransformedBounds, batch.SimdBounds);
                batch.CasterCounts[cascade] = count;
                batch.Lods?.Group(batch.GetCascadeCasters(cascade)[..count], batch.Lods.GetCascadeCounts(cascade));
                batchTotal += count;
            }
            for (var cascade = cascadeCount; cascade < MaxShadowCascades; cascade++)
                batch.CasterCounts[cascade] = 0;
            batch.CasterCount = batchTotal;
            total += batchTotal;
        }
        return total;
    }

    private int SelectSkinnedLocalCasters(ReadOnlySpan<ViewFrustum> lightVolumes)
    {
        var total = 0;
        var spotCount = lightVolumes.Length;
        foreach (var batch in _skinnedBatches.Values)
        {
            var batchTotal = 0;
            var candidates = batch.ShadowCandidates.AsSpan(0, batch.ShadowCandidateCount);
            for (var slot = 0; slot < spotCount; slot++)
            {
                var count = SelectShadowCasters(batch.Instances, in batch.Bounds, lightVolumes[slot], candidates,
                    batch.GetLocalCascadeCasters(slot), batch.TransformedBounds, batch.SimdBounds);
                batch.LocalShadowCasterCounts[slot] = count;
                batch.Lods?.Group(batch.GetLocalCascadeCasters(slot)[..count], batch.Lods.GetLocalCounts(slot));
                batchTotal += count;
            }
            for (var slot = spotCount; slot < LocalShadowAtlasLayout.MaxShadowLights; slot++)
                batch.LocalShadowCasterCounts[slot] = 0;
            batch.LocalCasterCount = batchTotal;
            total += batchTotal;
        }
        return total;
    }

    private void ClearSkinnedCasters()
    {
        foreach (var batch in _skinnedBatches.Values)
        {
            batch.CasterCount = 0;
            batch.CasterCounts.AsSpan().Clear();
            batch.LocalCasterCount = 0;
            batch.LocalShadowCasterCounts.AsSpan().Clear();
        }
    }

    /// <summary>
    /// Packs color-pass poses, then shadow casters per cascade and local spot shadow tiles, into the skinned instance buffer.
    /// A caster that is also drawn or cast into an earlier pass reuses its palette offset.
    /// </summary>
    private VulkanSkinningSubmission UploadSkinnedInstances(int visible, int casters, int cascadeCount, int localShadowCount,
        in InstanceOpacityContext opacityContext = default)
    {
        var start = Stopwatch.GetTimestamp();
        var frame = ++_skinnedPackFrame;
        var matrices = 0;
        var temporal = _taa.Active && _computePost.SingleSample;
        var historyMatrices = 0;
        foreach (var batch in _skinnedBatches.Values)
        {
            matrices += batch.VisibleCount * batch.JointCount;
            foreach (var selected in batch.Selection.AsSpan(0, batch.VisibleCount))
            {
                batch.PaletteFrame[selected] = frame;
                if (temporal && batch.HasHistory(selected, _submittedFrameCounter))
                    historyMatrices += batch.JointCount + 1;
            }
            for (var cascade = 0; cascade < cascadeCount; cascade++)
            {
                foreach (var selected in batch.GetSelectedCasters(cascade))
                {
                    if (batch.PaletteFrame[selected] != frame)
                    {
                        batch.PaletteFrame[selected] = frame;
                        matrices += batch.JointCount;
                    }
                }
            }
            for (var localSlot = 0; localSlot < localShadowCount; localSlot++)
            {
                foreach (var selected in batch.GetSelectedLocalCasters(localSlot))
                {
                    if (batch.PaletteFrame[selected] != frame)
                    {
                        batch.PaletteFrame[selected] = frame;
                        matrices += batch.JointCount;
                    }
                }
            }
        }
        var slot = _frameIndex;
        var instances = visible + casters;
        var mappedSkinnedInstances = _skinnedInstanceRing.AcquireMappedPointer(slot, instances, out _);
        var mappedPalette = _paletteRing.AcquireMappedPointer(slot, matrices + historyMatrices, out var paletteGrew);
        if (paletteGrew)
            WritePaletteDescriptor(slot);
        var uploadFrame = ++_skinnedPackFrame;
        var instance = 0;
        var paletteOffset = 0;
        var opacityActive = opacityContext.IsActive;
        foreach (var batch in _skinnedBatches.Values)
        {
            var joints = batch.JointCount;
            var hasTransformedBounds = batch.TransformedBounds.Length != 0;
            foreach (var selected in batch.Selection.AsSpan(0, batch.VisibleCount))
            {
                ref readonly var pose = ref batch.Instances[selected];
                var effectiveOpacity = opacityActive
                    ? ComputeEffectiveOpacity(
                        in pose,
                        in batch.Bounds,
                        hasTransformedBounds ? batch.TransformedBounds[selected] : default,
                        hasTransformedBounds,
                        grassCardCullRange: null,
                        in opacityContext)
                    : pose.Opacity;
                // Only color instances carry the history flags. Shadow draws reuse the plain current offset.
                uint historyFlag = 0;
                if (temporal)
                {
                    var previous = batch.PreviousPalettes.AsSpan(selected * joints, joints);
                    if (batch.HasHistory(selected, _submittedFrameCounter))
                    {
                        previous.CopyTo(new Span<Matrix4x4>(mappedPalette + paletteOffset, joints));
                        paletteOffset += joints;
                        var root = batch.PreviousRoots[selected];
                        // The shader consumes xyz only. Store the palette distance in the unused affine w.
                        root.M44 = joints;
                        mappedPalette[paletteOffset++] = root;
                        historyFlag = 0x80000000u;
                    }
                    else
                        historyFlag = 0x40000000u;
                    batch.Palettes.AsSpan(selected * joints, joints).CopyTo(previous);
                    batch.PreviousRoots[selected] = new Transform3(pose.Position, pose.Orientation, pose.Scale).ToMatrix();
                    batch.LastColorFrame[selected] = _submittedFrameCounter + 1;
                }
                mappedSkinnedInstances[instance++] = new GpuSkinnedInstance(pose.Position, pose.Orientation, pose.Scale,
                    new Vector4(pose.Tint, effectiveOpacity), historyFlag | (uint)paletteOffset);
                batch.PaletteFrame[selected] = uploadFrame;
                batch.PaletteOffsets[selected] = paletteOffset;
                batch.Palettes.AsSpan(selected * joints, joints).CopyTo(new Span<Matrix4x4>(mappedPalette + paletteOffset, joints));
                paletteOffset += joints;
            }
        }
        for (var cascade = 0; cascade < cascadeCount; cascade++)
        {
            foreach (var batch in _skinnedBatches.Values)
            {
                var joints = batch.JointCount;
                foreach (var selected in batch.GetSelectedCasters(cascade))
                {
                    ref readonly var pose = ref batch.Instances[selected];
                    if (batch.PaletteFrame[selected] != uploadFrame)
                    {
                        batch.PaletteFrame[selected] = uploadFrame;
                        batch.PaletteOffsets[selected] = paletteOffset;
                        batch.Palettes.AsSpan(selected * joints, joints).CopyTo(new Span<Matrix4x4>(mappedPalette + paletteOffset, joints));
                        paletteOffset += joints;
                    }
                    mappedSkinnedInstances[instance++] = new GpuSkinnedInstance(pose.Position, pose.Orientation, pose.Scale,
                        new Vector4(pose.Tint, pose.Opacity), (uint)batch.PaletteOffsets[selected]);
                }
            }
        }
        for (var localSlot = 0; localSlot < localShadowCount; localSlot++)
        {
            foreach (var batch in _skinnedBatches.Values)
            {
                var joints = batch.JointCount;
                foreach (var selected in batch.GetSelectedLocalCasters(localSlot))
                {
                    ref readonly var pose = ref batch.Instances[selected];
                    if (batch.PaletteFrame[selected] != uploadFrame)
                    {
                        batch.PaletteFrame[selected] = uploadFrame;
                        batch.PaletteOffsets[selected] = paletteOffset;
                        batch.Palettes.AsSpan(selected * joints, joints).CopyTo(new Span<Matrix4x4>(mappedPalette + paletteOffset, joints));
                        paletteOffset += joints;
                    }
                    mappedSkinnedInstances[instance++] = new GpuSkinnedInstance(pose.Position, pose.Orientation, pose.Scale,
                        new Vector4(pose.Tint, pose.Opacity), (uint)batch.PaletteOffsets[selected]);
                }
            }
        }
        return new VulkanSkinningSubmission(visible, matrices, (matrices + historyMatrices) * sizeof(Matrix4x4), Stopwatch.GetTimestamp() - start);
    }

    private void WritePaletteDescriptor(int slot) =>
        _paletteDescriptors.UpdateBuffer(slot, _paletteRing.GetBuffer(slot).Handle);

    private int RecordSkinnedCommands(SceneConstants sceneConstants, bool translucentPass, bool useDepthEqual,
        ref bool hasTranslucent, ref int drawnBatches, ref long submittedTriangles, OpaqueShader minimumShader = OpaqueShader.Full)
    {
        var draws = 0;
        var firstInstance = 0;
        var pushStages = ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit;
        var currentCull = (CullModeFlags)(-1);
        var defaultPipeline = translucentPass
            ? _pipelines.SkinnedBlend
            : useDepthEqual ? _pipelines.SkinnedDepthEqual : _pipelines.SkinnedOpaque;
        if (defaultPipeline.Handle == 0)
        {
            defaultPipeline = _prelimSkinnedPipeline;
            _asyncPipelineCompiler.RecordFallbackDraw();
        }
        var simplePipeline = translucentPass || minimumShader == OpaqueShader.Full
            ? default
            : useDepthEqual ? _pipelines.SkinnedSimpleDepthEqual : _pipelines.SkinnedSimpleOpaque;
        Pipeline boundPipeline = default;
        BindShadowAndPaletteSets();
        VkBuffer* vertexBuffers = stackalloc VkBuffer[3];
        ulong* offsets = stackalloc ulong[3] { 0, 0, 0 };
        foreach (var batch in _skinnedBatches.Values)
        {
            if (batch.VisibleCount == 0)
                continue;
            var geometry = batch.Geometry!;
            var materials = batch.Materials.Span;
            var batchPipeline = simplePipeline.Handle != 0 && geometry.OpaqueShader >= minimumShader ? simplePipeline : defaultPipeline;
            var batchDraws = false;
            for (var level = 0; level < batch.LevelCount; level++)
            {
                var levelInstances = batch.GetVisibleCount(level);
                if (levelInstances == 0)
                    continue;
                foreach (var primitive in batch.GetPrimitives(level))
                {
                    var material = materials[(int)primitive.MaterialIndex];
                    var isBlend = material.UsesTranslucentPass;
                    if (isBlend != translucentPass)
                    {
                        if (!translucentPass && isBlend)
                            hasTranslucent = true;
                        continue;
                    }
                    var targetPipeline = batchPipeline;
                    if (material.CustomShader.IsValid && _customMaterialPipelines is not null)
                    {
                        var colorMode = translucentPass
                            ? PipelineColorMode.Blend
                            : useDepthEqual && !_customMaterialPipelines.ModifiesVertexPosition(material.CustomShader)
                                ? PipelineColorMode.DepthEqual
                                : PipelineColorMode.Opaque;
                        if (_customMaterialPipelines.TryGetOrCreatePipeline(
                            _vk!, _device, _pipelineCache, material.CustomShader, PipelineVertexMode.Skinned, colorMode,
                            _hdrFormat, _depthFormat, _skinnedPipelineLayout, _msaaSamples, (uint)sizeof(GpuSkinnedInstance),
                            _shaderOverrideDirectory, out var customPipeline))
                        {
                            targetPipeline = customPipeline;
                        }
                    }
                    if (targetPipeline.Handle != boundPipeline.Handle)
                    {
                        _vk!.CmdBindPipeline(_commandBuffer, PipelineBindPoint.Graphics, targetPipeline);
                        boundPipeline = targetPipeline;
                    }
                    if (!batchDraws)
                    {
                        vertexBuffers[0] = geometry.ActiveVertexBuffer;
                        vertexBuffers[1] = _skinnedInstanceBuffer.Handle;
                        vertexBuffers[2] = geometry.SkinWeights.Handle;
                        _vk!.CmdBindVertexBuffers(_commandBuffer, 0, 3, vertexBuffers, offsets);
                        _vk.CmdBindIndexBuffer(_commandBuffer, geometry.Indices.Handle, 0, IndexType.Uint32);
                        batchDraws = true;
                    }
                    var desiredCull = (material.DoubleSided || material.AlphaMode == MaterialAlphaMode.Mask || isBlend)
                        ? CullModeFlags.None
                        : CullModeFlags.BackBit;
                    if (desiredCull != currentCull)
                    {
                        _vk!.CmdSetCullMode(_commandBuffer, desiredCull);
                        currentCull = desiredCull;
                    }
                    sceneConstants.BaseColor = Vector4.One;
                    sceneConstants.Metallic = material.Metallic;
                    sceneConstants.Roughness = material.Roughness;
                    sceneConstants.UseVertexNormals = primitive.HasVertexNormals ? 1f : 0f;
                    var descriptor = geometry.MaterialDescriptors[(int)primitive.MaterialIndex];
                    _vk!.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Graphics, _skinnedPipelineLayout, 0, 1, &descriptor, 0, null);
                    _vk.CmdPushConstants(_commandBuffer, _skinnedPipelineLayout, pushStages, 0, (uint)sizeof(SceneConstants), &sceneConstants);
                    _vk.CmdDrawIndexed(_commandBuffer, primitive.IndexCount, (uint)levelInstances, primitive.FirstIndex, 0, (uint)firstInstance);
                    submittedTriangles += (long)(primitive.IndexCount / 3) * levelInstances;
                    draws++;
                }
                firstInstance += levelInstances;
            }
            if (batchDraws && !translucentPass)
                drawnBatches++;
        }
        return draws;
    }

    private void RecordSkinnedDepthCommands(SceneConstants sceneConstants)
    {
        var firstInstance = 0;
        var pushStages = ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit;
        var currentCull = (CullModeFlags)(-1);
        Pipeline boundPipeline = default;
        BindShadowAndPaletteSets();
        VkBuffer* vertexBuffers = stackalloc VkBuffer[3];
        ulong* offsets = stackalloc ulong[3] { 0, 0, 0 };
        foreach (var batch in _skinnedBatches.Values)
        {
            if (batch.VisibleCount == 0)
                continue;
            var geometry = batch.Geometry!;
            vertexBuffers[0] = geometry.ActiveVertexBuffer;
            vertexBuffers[1] = _skinnedInstanceBuffer.Handle;
            vertexBuffers[2] = geometry.SkinWeights.Handle;
            _vk!.CmdBindVertexBuffers(_commandBuffer, 0, 3, vertexBuffers, offsets);
            _vk.CmdBindIndexBuffer(_commandBuffer, geometry.Indices.Handle, 0, IndexType.Uint32);
            var materials = batch.Materials.Span;
            for (var level = 0; level < batch.LevelCount; level++)
            {
                var levelInstances = batch.GetVisibleCount(level);
                if (levelInstances == 0)
                    continue;
                foreach (var primitive in batch.GetPrimitives(level))
                {
                    var material = materials[(int)primitive.MaterialIndex];
                    if (material.UsesTranslucentPass)
                        continue;
                    if (material.CustomShader.IsValid && _customMaterialPipelines?.ModifiesVertexPosition(material.CustomShader) == true)
                        continue;
                    var needsMask = material.AlphaMode == MaterialAlphaMode.Mask || batch.HasPartialOpacity;
                    var targetPipeline = needsMask ? _pipelines.SkinnedDepthMask : _pipelines.SkinnedDepthOnly;
                    if (targetPipeline.Handle != boundPipeline.Handle)
                    {
                        _vk.CmdBindPipeline(_commandBuffer, PipelineBindPoint.Graphics, targetPipeline);
                        boundPipeline = targetPipeline;
                    }
                    var desiredCull = (material.DoubleSided || material.AlphaMode == MaterialAlphaMode.Mask)
                        ? CullModeFlags.None
                        : CullModeFlags.BackBit;
                    if (desiredCull != currentCull)
                    {
                        _vk!.CmdSetCullMode(_commandBuffer, desiredCull);
                        currentCull = desiredCull;
                    }
                    sceneConstants.BaseColor = Vector4.One;
                    sceneConstants.Metallic = material.Metallic;
                    sceneConstants.Roughness = material.Roughness;
                    sceneConstants.UseVertexNormals = primitive.HasVertexNormals ? 1f : 0f;
                    if (needsMask)
                    {
                        var descriptor = geometry.MaterialDescriptors[(int)primitive.MaterialIndex];
                        _vk!.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Graphics, _skinnedPipelineLayout, 0, 1, &descriptor, 0, null);
                    }
                    _vk.CmdPushConstants(_commandBuffer, _skinnedPipelineLayout, pushStages, 0, (uint)sizeof(SceneConstants), &sceneConstants);
                    _vk.CmdDrawIndexed(_commandBuffer, primitive.IndexCount, (uint)levelInstances, primitive.FirstIndex, 0, (uint)firstInstance);
                }
                firstInstance += levelInstances;
            }
        }
    }

    private void BindShadowAndPaletteSets()
    {
        var sets = stackalloc DescriptorSet[3] { _shadowSet, _paletteSet, _bindlessTable.DescriptorSet };
        _vk!.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Graphics, _skinnedPipelineLayout, 1, 3, sets, 0, null);
    }

    /// <summary>Draws skinned casters into one shadow cascade or local spot atlas slot.</summary>
    private int RecordSkinnedShadowCommands(int index, bool isLocalAtlas, SceneConstants sceneConstants, ref int firstInstance)
    {
        var hasCasters = false;
        foreach (var batch in _skinnedBatches.Values)
        {
            var count = isLocalAtlas ? batch.LocalShadowCasterCounts[index] : batch.CasterCounts[index];
            if (count != 0)
            {
                hasCasters = true;
                break;
            }
        }
        if (!hasCasters)
            return 0;

        var draws = 0;
        Pipeline boundPipeline = default;
        BindShadowAndPaletteSets();
        sceneConstants.InstanceEnabled = 1f;
        _vk!.CmdPushConstants(_commandBuffer, _skinnedPipelineLayout, ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit, 0,
            (uint)sizeof(SceneConstants), &sceneConstants);
        VkBuffer* vertexBuffers = stackalloc VkBuffer[3];
        ulong* offsets = stackalloc ulong[3] { 0, 0, 0 };
        foreach (var batch in _skinnedBatches.Values)
        {
            var casterCount = isLocalAtlas ? batch.LocalShadowCasterCounts[index] : batch.CasterCounts[index];
            if (casterCount == 0)
                continue;
            var geometry = batch.Geometry!;
            vertexBuffers[0] = geometry.ActiveVertexBuffer;
            vertexBuffers[1] = _skinnedInstanceBuffer.Handle;
            vertexBuffers[2] = geometry.SkinWeights.Handle;
            _vk.CmdBindVertexBuffers(_commandBuffer, 0, 3, vertexBuffers, offsets);
            _vk.CmdBindIndexBuffer(_commandBuffer, geometry.Indices.Handle, 0, IndexType.Uint32);
            var materials = batch.Materials.Span;
            for (var level = 0; level < batch.LevelCount; level++)
            {
                var levelInstances = batch.GetCasterCount(index, isLocalAtlas, level);
                if (levelInstances == 0)
                    continue;
                foreach (var primitive in batch.GetPrimitives(level))
                {
                    var matIndex = (int)primitive.MaterialIndex;
                    if (materials[matIndex].AlphaMode == MaterialAlphaMode.Blend)
                        continue;
                    var isMasked = materials[matIndex].AlphaMode == MaterialAlphaMode.Mask;
                    var desired = isMasked ? _skinnedMaskedShadowPipeline : _skinnedShadowPipeline;
                    if (desired.Handle != boundPipeline.Handle)
                    {
                        _vk.CmdBindPipeline(_commandBuffer, PipelineBindPoint.Graphics, desired);
                        boundPipeline = desired;
                    }
                    if (isMasked)
                    {
                        var descriptor = geometry.MaterialDescriptors[matIndex];
                        _vk!.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Graphics, _skinnedPipelineLayout, 0, 1, &descriptor, 0, null);
                    }
                    _vk.CmdDrawIndexed(_commandBuffer, primitive.IndexCount, (uint)levelInstances, primitive.FirstIndex, 0, (uint)firstInstance);
                    draws++;
                }
                firstInstance += levelInstances;
            }
        }
        return draws;
    }

    private void DestroySkinningResources()
    {
        _skinnedInstanceRing.DestroyAll();
        _paletteRing.DestroyAll();
        _paletteDescriptors.Destroy();
    }

    private sealed class SkinnedBatch(SkinnedMeshData mesh, ViewportMeshInstance[] instances, BoundingBox3 bounds,
        ReadOnlyMemory<RgbaTextureImage> images, ReadOnlyMemory<MeshTexture> textures,
        SkinnedBatchHandle? sharedMaterialsSourceBatch = null)
    {
        public (SkinnedMeshData Mesh, ReadOnlyMemory<RgbaTextureImage> Images, ReadOnlyMemory<MeshTexture> Textures)? Pending =
            (mesh, images, textures);
#if SMOKE_UPLOAD_DIAGNOSTICS
        public readonly string DiagnosticName = mesh.Mesh.Name;
#endif
        public readonly SkinnedBatchHandle? SharedMaterialsSourceBatch = sharedMaterialsSourceBatch;
        public BoundingBox3 Bounds = bounds;
        public ViewFrustum.TransformedBox[] TransformedBounds = PrepareBatchBounds(in bounds, instances);
        public BatchSimdBounds? SimdBounds;
        public readonly int JointCount = mesh.JointCount;
        public readonly ReadOnlyMemory<MeshPrimitive> Primitives = mesh.Mesh.Primitives;
        public readonly SkinnedLods? Lods = mesh.Lods.IsEmpty ? null : new SkinnedLods(mesh, instances.Length);
        public readonly ReadOnlyMemory<MeshMaterial> Materials = mesh.Mesh.Materials;
        public ViewportMeshInstance[] Instances = instances;
        public Matrix4x4[] PreviousPalettes = new Matrix4x4[instances.Length * mesh.JointCount];
        public Matrix4x4[] PreviousRoots = new Matrix4x4[instances.Length];
        public ulong[] LastColorFrame = new ulong[instances.Length];

        public bool HasHistory(int index, ulong submitted) =>
            submitted != 0 && LastColorFrame[index] == submitted &&
            Vector3.DistanceSquared(Instances[index].Position, PreviousRoots[index].Translation) <= 16f;

        public Matrix4x4[] Palettes = CreateIdentityPalettes(instances.Length * mesh.JointCount);
        public int[] Selection = new int[instances.Length];
        public float[] SortDistances = new float[instances.Length];
        public int[] ShadowCandidates = new int[instances.Length];
        public int[] CasterSelection = new int[instances.Length * MaxShadowCascades];
        public readonly int[] CasterCounts = new int[MaxShadowCascades];
        public int[] LocalShadowCasterSelection = new int[instances.Length * LocalShadowAtlasLayout.MaxShadowLights];
        public readonly int[] LocalShadowCasterCounts = new int[LocalShadowAtlasLayout.MaxShadowLights];
        public int[] PaletteOffsets = new int[instances.Length];
        public int[] PaletteFrame = new int[instances.Length];
        public int VisibleCount;
        public bool HasPartialOpacity;
        public int ShadowCandidateCount;
        public int CasterCount;
        public int LocalCasterCount;
        public MeshResources? Geometry;
        public VulkanMorphBatchState? MorphState;

        /// <summary>Takes a new set of poses. What belongs to an index, such as its palette and history, stays with it.</summary>
        public void Replace(ViewportMeshInstance[] instances, BoundingBox3 bounds)
        {
            var count = instances.Length;
            if (count != Instances.Length)
            {
                var previousPalettes = Palettes.Length;
                Array.Resize(ref Palettes, count * JointCount);
                if (Palettes.Length > previousPalettes)
                    Palettes.AsSpan(previousPalettes).Fill(Matrix4x4.Identity);
                Array.Resize(ref PreviousPalettes, count * JointCount);
                Array.Resize(ref PreviousRoots, count);
                Array.Resize(ref LastColorFrame, count);
                Array.Resize(ref PaletteOffsets, count);
                Array.Resize(ref PaletteFrame, count);
                Selection = new int[count];
                SortDistances = new float[count];
                ShadowCandidates = new int[count];
                CasterSelection = new int[count * MaxShadowCascades];
                LocalShadowCasterSelection = new int[count * LocalShadowAtlasLayout.MaxShadowLights];
                Lods?.Resize(count);
                // The next selection fills these again.
                VisibleCount = ShadowCandidateCount = CasterCount = LocalCasterCount = 0;
                Array.Clear(CasterCounts);
                Array.Clear(LocalShadowCasterCounts);
            }
            Instances = instances;
            Bounds = bounds;
            TransformedBounds = PrepareBatchBounds(in bounds, instances);
            SimdBounds = count >= Vector<float>.Count ? new BatchSimdBounds(TransformedBounds) : null;
            for (var index = 0; index < count; index++)
            {
                if (!instances[index].Visible || instances[index].Opacity == 0)
                    LastColorFrame[index] = 0;
            }
        }

        // Without levels of detail, level 0 holds every instance.
        public int LevelCount => Lods?.LevelCount ?? 1;

        public ReadOnlySpan<MeshPrimitive> GetPrimitives(int level) => level == 0 ? Primitives.Span : Lods!.GetPrimitives(level);

        public int GetVisibleCount(int level) => Lods is null ? VisibleCount : Lods.VisibleCounts[level];

        public int GetCasterCount(int index, bool isLocalAtlas, int level) => Lods is null
            ? isLocalAtlas ? LocalShadowCasterCounts[index] : CasterCounts[index]
            : isLocalAtlas ? Lods.GetLocalCounts(index)[level] : Lods.GetCascadeCounts(index)[level];

        public Span<int> GetCascadeCasters(int cascade) =>
            CasterSelection.AsSpan(cascade * Instances.Length, Instances.Length);

        public ReadOnlySpan<int> GetSelectedCasters(int cascade) =>
            CasterSelection.AsSpan(cascade * Instances.Length, CasterCounts[cascade]);

        public Span<int> GetLocalCascadeCasters(int localSlot) =>
            LocalShadowCasterSelection.AsSpan(localSlot * Instances.Length, Instances.Length);

        public ReadOnlySpan<int> GetSelectedLocalCasters(int localSlot) =>
            LocalShadowCasterSelection.AsSpan(localSlot * Instances.Length, LocalShadowCasterCounts[localSlot]);

        private static Matrix4x4[] CreateIdentityPalettes(int count)
        {
            var palettes = new Matrix4x4[count];
            Array.Fill(palettes, Matrix4x4.Identity);
            return palettes;
        }
    }
}
