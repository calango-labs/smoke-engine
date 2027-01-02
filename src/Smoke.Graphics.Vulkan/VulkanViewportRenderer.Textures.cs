using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using Smoke.Mathematics;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;

namespace Smoke.Graphics.Vulkan;

public sealed unsafe partial class VulkanViewportRenderer
{
    private struct StreamableImageEntry
    {
        public RgbaTextureImage SourceImage;
        public int ImageIndex;
        public int OrchestratorSlot;
        public int CurrentTopMip;
        public bool ArrayView;
    }

    private struct StreamableImageBinding
    {
        public MeshResources? Resources;
        public int EntryIndex;
        public MeshBatch? Batch;
        public SkinnedBatch? SkinnedBatch;
        public BoundingBox3 FallbackBounds;
    }
    private DescriptorSetLayout _baseColorLayout;
    private bool _anisotropyEnabled;
    private float _maxAnisotropy = 1f;
    private bool _bcCompressionEnabled;
    private ulong _minUniformBufferOffsetAlignment = 64;

    private sealed class MeshResources(VulkanViewportRenderer owner, int imageCount, int materialCount) : IDisposable
    {
        // Independent pose sets can reference one immutable static mesh.
        public int StaticBatchUses = 1;
        public GpuBuffer Vertices;
        public Silk.NET.Vulkan.Buffer MorphVertexBuffer;
        public IDisposable? MorphBufferOwner;
        public Silk.NET.Vulkan.Buffer ActiveVertexBuffer => MorphVertexBuffer.Handle != 0 ? MorphVertexBuffer : Vertices.Handle;
        public GpuBuffer Indices;
        // Per-vertex joint influences for skinned meshes; empty for static meshes.
        public GpuBuffer SkinWeights;
        // Per-material std140 UBO slices (excluded from mesh buffer count diagnostics).
        public GpuBuffer MaterialUniforms;
        public DescriptorPool DescriptorPool;
        // Only real mesh images are allocated per mesh; unset slots share owner's default 1x1 textures.
        public readonly SampledImage[] Images = new SampledImage[imageCount];
        // Parallel to Images, with null for the images this mesh owns. Null when it shares none.
        public SharedImage?[]? SharedImages;
        public readonly DescriptorSet[] MaterialDescriptors = new DescriptorSet[materialCount];
        public int[] BindlessTextureSlots = [];
        public int[] BindlessMaterialSlots = [];
        public OpaqueShader OpaqueShader;
        public bool HasTransmissiveMaterials;
        public bool HasWaterMaterials;
        public bool AllOpaqueBindlessReady;
        public CullModeFlags OpaqueCullMode = CullModeFlags.BackBit;
        public bool OpaqueHasVertexNormals = true;
        public bool OwnsMaterials = true;
        public StreamableImageEntry[]? StreamableImages;
        public MeshMaterial[]? StreamableMaterials;
        public MeshTexture[]? StreamableTextures;
        public bool StreamingReleased;

        public void ReleaseStreamingSlots()
        {
            if (StreamingReleased)
                return;
            StreamingReleased = true;
            if (StreamableImages is not { } entries)
                return;
            for (var i = 0; i < entries.Length; i++)
            {
                var slot = entries[i].OrchestratorSlot;
                if (slot >= 0)
                    owner.UnregisterStreamableSlot(slot);
            }
        }

        public void Dispose()
        {
            ReleaseStreamingSlots();
            var vk = owner._vk!;
            var device = owner._device;
            if (OwnsMaterials)
            {
                foreach (var matSlot in BindlessMaterialSlots)
                {
                    if (matSlot >= 0)
                        owner._bindlessTable.ReleaseMaterial(matSlot);
                }
                foreach (var texSlot in BindlessTextureSlots)
                {
                    if (texSlot >= 0)
                        owner._bindlessTable.ReleaseTexture(texSlot);
                }
                if (DescriptorPool.Handle != 0) vk.DestroyDescriptorPool(device, DescriptorPool, null);
                for (var i = 0; i < Images.Length; i++)
                {
                    if (SharedImages?[i] is { } shared)
                        owner.ReleaseSharedImage(shared);
                    else
                        owner.DestroySampledImage(Images[i]);
                }
                owner.DestroyBuffer(MaterialUniforms);
            }
            owner.DestroyBuffer(Vertices);
            owner.DestroyBuffer(Indices);
            owner.DestroyBuffer(SkinWeights);
            MorphVertexBuffer = default;
            MorphBufferOwner?.Dispose();
            MorphBufferOwner = null;
        }
    }

    private sealed class SharedImage(RgbaTextureImage source, SampledImage image)
    {
        public readonly RgbaTextureImage Source = source;
        public readonly SampledImage Image = image;
        public int Uses = 1;
    }

    private Dictionary<RgbaTextureImage, SharedImage>? _sharedImages;

    // Streaming replaces an image according to the distance of one mesh.
    private bool CanShare(in RgbaTextureImage image) => image.IsShared && !(_mipStreaming.Enabled && image.MipCount > 1);

    private bool TryGetSharedImage(in RgbaTextureImage image, [NotNullWhen(true)] out SharedImage? shared)
    {
        shared = null;
        return _sharedImages is not null && CanShare(in image) && _sharedImages.TryGetValue(image, out shared);
    }

    private void AcquireSharedImages(MeshResources resources, ReadOnlySpan<RgbaTextureImage> images)
    {
        for (var i = 0; i < images.Length; i++)
        {
            if (!TryGetSharedImage(in images[i], out var shared))
                continue;
            shared.Uses++;
            resources.Images[i] = shared.Image;
            (resources.SharedImages ??= new SharedImage?[images.Length])[i] = shared;
        }
    }

    private void PublishSharedImage(MeshResources resources, int index, in RgbaTextureImage source)
    {
        if (!CanShare(in source))
            return;
        var shared = new SharedImage(source, resources.Images[index]);
        // A mesh that lists the same image twice keeps the second copy to itself.
        if ((_sharedImages ??= []).TryAdd(source, shared))
            (resources.SharedImages ??= new SharedImage?[resources.Images.Length])[index] = shared;
    }

    private void ReleaseSharedImage(SharedImage shared)
    {
        if (--shared.Uses > 0)
            return;
        _sharedImages!.Remove(shared.Source);
        DestroySampledImage(in shared.Image);
    }

    private void DestroySampledImage(in SampledImage image) =>
        VulkanTextureUploader.DestroySampledImage(_vk!, _device, _meshUsage, in image);

    private void CreateDefaultTextureResources() => _defaultTextures.Create(RecordImageUpload);

    private void DestroyDefaultTextureResources()
    {
        _samplerCache.DestroyAll();
        _defaultTextures.DestroyAll();
    }

    private Sampler GetOrCreateSampler(MeshSampler sampler) => _samplerCache.GetOrCreate(sampler);

    private static void ValidateTextureBindings(MeshData mesh, ReadOnlySpan<RgbaTextureImage> images, ReadOnlySpan<MeshTexture> textures) =>
        VulkanTextureValidation.ValidateBindings(mesh, images, textures);

    private void CreateBaseColorLayout() =>
        _baseColorLayout = VulkanTextureUploader.CreateBaseColorLayout(_vk!, _device);

    private static ulong AlignUp(ulong value, ulong alignment) =>
        VulkanTextureValidation.AlignUp(value, alignment);

    // Every supported texel or compressed block divides 16 bytes.
    private static ulong ImageStride(int length) => ((ulong)length + 15) & ~15UL;

    private RgbaTextureImage InitialImage(in RgbaTextureImage source)
    {
        var mip = _mipStreaming.Enabled && source.MipCount > 1 ? ComputeInitialStreamTopMip(in source) : 0;
        return mip > 0 ? source.SliceFromMip(mip) : source;
    }

    private Silk.NET.Vulkan.Buffer PackMeshImages(ReadOnlySpan<RgbaTextureImage> images, SharedImage?[]? shared, List<GpuBuffer> staging)
    {
        if (!_groupUploads || images.Length < 2 || (HostImageCopyEnabled && _hostImageCopy is { IsSupported: true }))
            return default;
        ulong size = 0;
        for (var i = 0; i < images.Length; i++)
            if (shared?[i] is null)
                size += ImageStride(InitialImage(in images[i]).Pixels.Length);
        if (size == 0)
            return default;
        GpuBuffer buffer = default;
        try
        {
            if (!_stagingPool.TryRent(size, out buffer))
            {
                VulkanBufferAllocator.CreateBuffer(_vk!, _device, in _memoryProperties, _meshUsage, size,
                    BufferUsageFlags.TransferSrcBit, MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit,
                    ref buffer, _memoryBlocks);
            }
            void* mapped = null;
            EnsureSuccess(_vk!.MapMemory(_device, buffer.Memory, buffer.MemoryOffset, size, 0, &mapped), "vkMapMemory(mesh images)");
            try
            {
                ulong offset = 0;
                for (var i = 0; i < images.Length; i++)
                {
                    if (shared?[i] is not null)
                        continue;
                    var pixels = InitialImage(in images[i]).Pixels.Span;
                    pixels.CopyTo(new Span<byte>((byte*)mapped + offset, pixels.Length));
                    offset += ImageStride(pixels.Length);
                }
            }
            finally
            {
                _vk.UnmapMemory(_device, buffer.Memory);
            }
            staging.Add(buffer);
            return buffer.Handle;
        }
        catch
        {
            DestroyBuffer(buffer);
            throw;
        }
    }

    private void RecordTextureUploads(CommandBuffer command, MeshResources resources, ReadOnlySpan<MeshMaterial> materials,
        ReadOnlySpan<RgbaTextureImage> images, ReadOnlySpan<MeshTexture> textures, List<GpuBuffer> staging,
        BoundingBox3? bounds = null, MeshBatch? ownerBatch = null, SkinnedBatch? ownerSkinnedBatch = null)
    {
#if SMOKE_UPLOAD_DIAGNOSTICS
        var start = StartUploadMeasurement();
#endif
        AcquireSharedImages(resources, images);
        var packed = PackMeshImages(images, resources.SharedImages, staging);
        ulong offset = 0;
        var streamOrchestrator = _mipStreaming.Enabled ? _mipStreamingOrchestrator : null;
        var streamBindings = _mipStreaming.Enabled ? _streamableBindings : null;
        var streamEnabled = streamOrchestrator is not null && streamBindings is not null && images.Length > 0;
        var streamableCount = 0;
        if (streamEnabled)
        {
            for (var index = 0; index < images.Length; index++)
            {
                if (images[index].MipCount > 1)
                    streamableCount++;
            }
        }

        StreamableImageEntry[]? streamableEntries = streamableCount > 0 ? new StreamableImageEntry[streamableCount] : null;
        var streamWriteIndex = 0;
        var fallbackBounds = bounds ?? new BoundingBox3(new Vector3(-1f), new Vector3(1f));
        var worldRadius = ComputeWorldRadius(in fallbackBounds, ownerBatch, ownerSkinnedBatch);

        for (var index = 0; index < images.Length; index++)
        {
            ref readonly var source = ref images[index];
            if (resources.SharedImages?[index] is not null)
                continue;
            if (streamableEntries is not null && source.MipCount > 1)
            {
                var tailTopMip = ComputeInitialStreamTopMip(in source);
                var initialSlice = tailTopMip > 0 ? source.SliceFromMip(tailTopMip) : source;
                RecordMeshImageUpload(command, in initialSlice, ref resources.Images[index], staging, packed, offset);
                offset += ImageStride(initialSlice.Pixels.Length);

                var slotId = streamOrchestrator!.Register(
                    source.Width,
                    source.Height,
                    source.MipCount,
                    source.LayerCount,
                    source.PixelFormat,
                    tailTopMip,
                    worldRadius);

                if (slotId >= 0)
                {
                    var entryIdx = streamWriteIndex++;
                    streamableEntries[entryIdx] = new StreamableImageEntry
                    {
                        SourceImage = source,
                        ImageIndex = index,
                        OrchestratorSlot = slotId,
                        CurrentTopMip = tailTopMip,
                        ArrayView = false
                    };
                    streamBindings![slotId] = new StreamableImageBinding
                    {
                        Resources = resources,
                        EntryIndex = entryIdx,
                        Batch = ownerBatch,
                        SkinnedBatch = ownerSkinnedBatch,
                        FallbackBounds = fallbackBounds
                    };
                }
            }
            else
            {
                RecordMeshImageUpload(command, in source, ref resources.Images[index], staging, packed, offset);
                offset += ImageStride(source.Pixels.Length);
                PublishSharedImage(resources, index, in source);
            }
        }

        if (streamWriteIndex > 0)
        {
            resources.StreamableImages = streamWriteIndex == streamableEntries!.Length
                ? streamableEntries
                : streamableEntries[..streamWriteIndex];
            resources.StreamableMaterials = materials.ToArray();
            resources.StreamableTextures = textures.ToArray();
        }

#if SMOKE_UPLOAD_DIAGNOSTICS
        FinishUploadMeasurement(start, ref _imageTime);
        start = StartUploadMeasurement();
#endif
        ulong uniformBytes = 0;
        foreach (ref readonly var material in materials)
            uniformBytes += MaterialStride(NeedsUniformTail(in material), _minUniformBufferOffsetAlignment);
        resources.MaterialUniforms.ExcludeFromMeshUsage = true;
        CreateBuffer(uniformBytes, BufferUsageFlags.UniformBufferBit,
            MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit, ref resources.MaterialUniforms, suballocate: true);
        void* mapped = null;
        EnsureSuccess(_vk!.MapMemory(_device, resources.MaterialUniforms.Memory, resources.MaterialUniforms.MemoryOffset,
            uniformBytes, 0, &mapped), "vkMapMemory(material uniforms)");
        try
        {
            var destination = (byte*)mapped;
            for (var i = 0; i < materials.Length; i++)
            {
                ref readonly var mat = ref materials[i];
                var gpu = PackMaterialParams(in mat);
                var custom = NeedsUniformTail(in mat);
                var size = MaterialSize(custom);
                System.Buffer.MemoryCopy(&gpu, destination, size, size);
                destination += MaterialStride(custom, _minUniformBufferOffsetAlignment);
            }
        }
        finally
        {
            _vk.UnmapMemory(_device, resources.MaterialUniforms.Memory);
        }

        var count = (uint)materials.Length;
        var sizes = stackalloc DescriptorPoolSize[2];
        sizes[0] = new DescriptorPoolSize { Type = DescriptorType.CombinedImageSampler, DescriptorCount = count * VulkanTextureUploader.MaterialImageBindingCount };
        sizes[1] = new DescriptorPoolSize { Type = DescriptorType.UniformBuffer, DescriptorCount = count };
        var poolInfo = new DescriptorPoolCreateInfo
        {
            SType = StructureType.DescriptorPoolCreateInfo,
            MaxSets = count,
            PoolSizeCount = 2,
            PPoolSizes = sizes
        };
        EnsureSuccess(_vk.CreateDescriptorPool(_device, &poolInfo, null, out resources.DescriptorPool), "vkCreateDescriptorPool(material PBR)");
        ulong uniformOffset = 0;
        for (var i = 0; i < materials.Length; i++)
        {
            WriteMaterialDescriptor(resources, i, in materials[i], textures, uniformOffset);
            uniformOffset += MaterialStride(NeedsUniformTail(in materials[i]), _minUniformBufferOffsetAlignment);
        }

        RegisterBindlessResources(resources, materials, textures);
#if SMOKE_UPLOAD_DIAGNOSTICS
        FinishUploadMeasurement(start, ref _descriptorTime);
#endif
    }

    private void RegisterBindlessResources(
        MeshResources resources,
        ReadOnlySpan<MeshMaterial> materials,
        ReadOnlySpan<MeshTexture> textures)
    {
        if (!_bindlessTable.IsReady)
            return;

        var texSlots = textures.Length > 0 ? new int[textures.Length] : [];
        for (var t = 0; t < textures.Length; t++)
        {
            var tex = textures[t];
            texSlots[t] = _bindlessTable.RegisterTexture(
                resources.Images[tex.ImageIndex].View,
                GetOrCreateSampler(tex.Sampler));
        }
        resources.BindlessTextureSlots = texSlots;

        var matSlots = materials.Length > 0 ? new int[materials.Length] : [];
        for (var i = 0; i < materials.Length; i++)
        {
            ref readonly var mat = ref materials[i];
            if (mat.TerrainSplat || mat.FoliageColors is not null || mat.UsesTranslucentPass || UsesProfileTail(in mat))
            {
                matSlots[i] = -1;
                continue;
            }

            if (!TryResolveTexSlot(texSlots, mat.BaseColorTextureIndex, VulkanBindlessMaterialTable.DefaultWhiteSrgbSlot, out var baseSlot) ||
                !TryResolveTexSlot(texSlots, mat.NormalTextureIndex, VulkanBindlessMaterialTable.DefaultFlatNormalSlot, out var normalSlot) ||
                !TryResolveTexSlot(texSlots, mat.MetallicRoughnessTextureIndex, VulkanBindlessMaterialTable.DefaultWhiteLinearSlot, out var mrSlot) ||
                !TryResolveTexSlot(texSlots, mat.OcclusionTextureIndex, VulkanBindlessMaterialTable.DefaultWhiteLinearSlot, out var aoSlot) ||
                !TryResolveTexSlot(texSlots, mat.EmissiveTextureIndex, VulkanBindlessMaterialTable.DefaultBlackSlot, out var emissiveSlot))
            {
                matSlots[i] = -1;
                continue;
            }

            var gpuMat = PackBindlessMaterial(in mat, baseSlot, normalSlot, mrSlot, aoSlot, emissiveSlot);
            matSlots[i] = _bindlessTable.RegisterMaterial(in gpuMat);
        }
        resources.BindlessMaterialSlots = matSlots;

        static bool TryResolveTexSlot(int[] texSlots, int? index, uint fallbackSlot, out uint resolved)
        {
            if (index is int idx)
            {
                if ((uint)idx >= (uint)texSlots.Length || texSlots[idx] < 0)
                {
                    resolved = 0;
                    return false;
                }
                resolved = (uint)texSlots[idx];
                return true;
            }
            resolved = fallbackSlot;
            return true;
        }
    }

    // The built-in shader and custom shaders never consume the optional tail together.
    internal static bool UsesProfileTail(in MeshMaterial mat) =>
        !mat.CustomShader.IsValid && (mat.SubsurfaceStrength > 0f || mat.Transmission > 0f ||
            MathF.Abs(mat.Ior - TransmissionProfile.DefaultIor) > 1e-4f);

    private static bool NeedsUniformTail(in MeshMaterial mat) => mat.CustomShader.IsValid || UsesProfileTail(in mat);

    internal static GpuMaterialParams PackMaterialParams(in MeshMaterial mat)
    {
        var profile = UsesProfileTail(in mat);
        var softParticleDist = float.IsFinite(mat.SoftParticleDistance) ? Math.Max(0f, mat.SoftParticleDistance) : 0f;
        var gpu = new GpuMaterialParams
        {
            BaseColorFactor = new Vector4(mat.Red, mat.Green, mat.Blue, mat.Alpha),
            EmissiveAlpha = new Vector4(mat.EmissiveRed, mat.EmissiveGreen, mat.EmissiveBlue,
                mat.AlphaMode == MaterialAlphaMode.Mask ? mat.AlphaCutoff
                : mat.AlphaMode == MaterialAlphaMode.Blend ? -2f - softParticleDist : -1f),
            PbrParams = new Vector4(mat.Metallic, mat.Roughness, mat.NormalScale, mat.OcclusionStrength),
            PbrFlags = new Vector4(
                mat.NormalTextureIndex.HasValue ? 1f : 0f,
                mat.EmissiveTextureIndex.HasValue ? 1f : 0f,
                (float)mat.ShaderPreset,
                mat.OcclusionTextureIndex.HasValue ? 1f : 0f),
            SurfaceFlags = new Vector4((mat.BreaksUpTiling ? 1f : 0f) + (profile ? 2f : 0f), mat.AlphaMode == MaterialAlphaMode.Blend && mat.SoftVolume ? 1f : 0f,
                mat.TerrainSplat ? 1f : 0f, mat.FoliageCard ? 1f : 0f),
            SplatControl = new Vector4(mat.ControlRect.OriginX, mat.ControlRect.OriginZ, mat.ControlRect.SizeX, mat.ControlRect.SizeZ),
            FoliagePalette2 = new Vector4(0f, 0f, 0f, Math.Clamp(mat.SplatRockLayer, 0, 7)),
            FoliagePalette3 = new Vector4(0f, 0f, 0f, Math.Clamp(mat.SplatBareGround, 0f, 1f)),
            SplatMeters0 = mat.SplatLayerMetersA,
            SplatMeters1 = mat.SplatLayerMetersB,
            ExtendedSurface = PackExtendedSurface(in mat),
            CustomParams0 = profile ? PackSubsurfaceProfile(in mat) : mat.CustomParams0,
            CustomParams1 = profile ? PackTransmissionProfile(in mat) : mat.CustomParams1,
            CustomParams2 = profile ? PackTransmissionParams(in mat) : mat.CustomParams2,
            CustomParams3 = mat.CustomParams3
        };
        if (mat is { FoliageCard: true, FoliageColors: { } palette })
        {
            gpu.FoliagePalette0 = new Vector4(palette.ShadeA, 1f);
            gpu.FoliagePalette1 = new Vector4(palette.LightA, palette.VertexShading ? 1f : 0f);
            gpu.FoliagePalette2 = new Vector4(palette.ShadeB, Math.Clamp(mat.SplatRockLayer, 0, 7));
            gpu.FoliagePalette3 = new Vector4(palette.LightB, 0f);
        }
        return gpu;
    }

    internal static GpuBindlessMaterial PackBindlessMaterial(
        in MeshMaterial mat,
        uint baseSlot,
        uint normalSlot,
        uint mrSlot,
        uint aoSlot,
        uint emissiveSlot) =>
        new()
        {
            BaseColorFactor = new Vector4(mat.Red, mat.Green, mat.Blue, mat.Alpha),
            EmissiveAlpha = new Vector4(mat.EmissiveRed, mat.EmissiveGreen, mat.EmissiveBlue,
                mat.AlphaMode == MaterialAlphaMode.Mask ? mat.AlphaCutoff : -1f),
            PbrParams = new Vector4(mat.Metallic, mat.Roughness, mat.NormalScale, mat.OcclusionStrength),
            PbrFlags = new Vector4(
                mat.NormalTextureIndex.HasValue ? 1f : 0f,
                mat.EmissiveTextureIndex.HasValue ? 1f : 0f,
                (float)mat.ShaderPreset,
                mat.OcclusionTextureIndex.HasValue ? 1f : 0f),
            SurfaceFlags = new Vector4(
                mat.BreaksUpTiling ? 1f : 0f,
                0f,
                0f,
                mat.FoliageCard ? 1f : 0f),
            ExtendedSurface = PackExtendedSurface(in mat),
            Tex0 = new(baseSlot, normalSlot, mrSlot, aoSlot),
            Tex1 = new(emissiveSlot, 0, 0, 0)
        };

    private static Vector4 PackExtendedSurface(in MeshMaterial mat) =>
        new(
            Math.Clamp(mat.SubsurfaceStrength, 0f, 1f),
            Math.Clamp(mat.ClearcoatStrength, 0f, 1f),
            Math.Clamp(mat.ClearcoatRoughness, ClearcoatProfile.MinimumRoughness, 1f),
            Math.Clamp(mat.AnisotropyStrength, -1f, 1f));

    private static Vector4 PackSubsurfaceProfile(in MeshMaterial mat) =>
        new(
            Vector3.Clamp(mat.SubsurfaceColor, Vector3.Zero, Vector3.One),
            Math.Clamp(mat.SubsurfaceWrap, 0f, 1f));

    private static Vector4 PackTransmissionProfile(in MeshMaterial mat) =>
        new(
            Vector3.Clamp(mat.AttenuationColor, Vector3.Zero, Vector3.One),
            Math.Clamp(mat.Transmission, 0f, 1f));

    private static Vector4 PackTransmissionParams(in MeshMaterial mat) =>
        new(
            Math.Clamp(mat.Ior, TransmissionProfile.MinimumIor, TransmissionProfile.MaximumIor),
            MathF.Max(mat.Thickness, 0f),
            0f,
            0f);

    internal enum OpaqueShader : byte { Full, LeanWithoutSSR, Lean }

    // Evaluate once per uploaded mesh, including LODs that share materials but have different vertices.
    internal static OpaqueShader ClassifyOpaqueShader(ReadOnlySpan<MeshVertex> vertices,
        ReadOnlySpan<MeshPrimitive> primitives, ReadOnlySpan<MeshMaterial> materials)
    {
        var result = OpaqueShader.Full;
        foreach (ref readonly var primitive in primitives)
        {
            ref readonly var mat = ref materials[(int)primitive.MaterialIndex];
            if (mat.UsesTranslucentPass)
                continue;
            if (mat.AlphaMode != MaterialAlphaMode.Opaque || mat.ShaderPreset != MaterialShaderPreset.StandardPbr ||
                mat.CustomShader.IsValid ||
                mat.TerrainSplat || mat.FoliageCard || mat.SoftVolume ||
                mat.HasExtendedPbrProfile ||
                MathF.Abs(mat.Ior - TransmissionProfile.DefaultIor) > 1e-4f)
                return OpaqueShader.Full;

            // SSR traces below 0.35. Procedural weathering can lower roughness by 0.045.
            if (mat.MetallicRoughnessTextureIndex.HasValue || mat.Roughness < 0.4f)
                result = OpaqueShader.LeanWithoutSSR;
            else if (result == OpaqueShader.Full)
                result = OpaqueShader.Lean;
        }
        if (result != OpaqueShader.Full)
        {
            foreach (ref readonly var vertex in vertices)
                if ((vertex.TW < -2.5f || vertex.TW > 1.5f) && !LimbSway.IsCoded(vertex.TW)) // viewport.vert impostor encoding
                    return OpaqueShader.Full;
        }
        return result;
    }

    internal static bool HasAnyTransmissiveMaterial(ReadOnlySpan<MeshPrimitive> primitives, ReadOnlySpan<MeshMaterial> materials)
    {
        foreach (ref readonly var primitive in primitives)
        {
            if (materials[(int)primitive.MaterialIndex].IsTransmissive)
                return true;
        }
        return false;
    }

    internal static bool HasAnyWaterMaterial(ReadOnlySpan<MeshPrimitive> primitives, ReadOnlySpan<MeshMaterial> materials)
    {
        foreach (ref readonly var primitive in primitives)
        {
            if (materials[(int)primitive.MaterialIndex].ShaderPreset == MaterialShaderPreset.Water)
                return true;
        }
        return false;
    }

    private void PrepareMeshMetadata(MeshResources resources, MeshData mesh)
    {
        var primitives = mesh.Primitives.Span;
        var materials = mesh.Materials.Span;
        resources.OpaqueShader = ClassifyOpaqueShader(mesh.Vertices.Span, primitives, materials);
        resources.HasTransmissiveMaterials = HasAnyTransmissiveMaterial(primitives, materials);
        resources.HasWaterMaterials = HasAnyWaterMaterial(primitives, materials);
        if (!_bindlessTable.IsReady || resources.BindlessMaterialSlots.Length != materials.Length)
        {
            resources.AllOpaqueBindlessReady = false;
            return;
        }

        var hasOpaque = false;
        CullModeFlags agreedCull = default;
        var agreedVertexNormals = false;

        foreach (ref readonly var primitive in primitives)
        {
            var matIndex = (int)primitive.MaterialIndex;
            ref readonly var mat = ref materials[matIndex];
            if (mat.UsesTranslucentPass)
                continue;

            if (mat.CustomShader.IsValid || resources.BindlessMaterialSlots[matIndex] < 0)
            {
                resources.AllOpaqueBindlessReady = false;
                return;
            }

            var desiredCull = (mat.DoubleSided || mat.AlphaMode != MaterialAlphaMode.Opaque)
                ? CullModeFlags.None
                : CullModeFlags.BackBit;
            if (!hasOpaque)
            {
                hasOpaque = true;
                agreedCull = desiredCull;
                agreedVertexNormals = primitive.HasVertexNormals;
            }
            else if (agreedCull != desiredCull || agreedVertexNormals != primitive.HasVertexNormals)
            {
                resources.AllOpaqueBindlessReady = false;
                return;
            }
        }

        resources.AllOpaqueBindlessReady = hasOpaque;
        resources.OpaqueCullMode = agreedCull;
        resources.OpaqueHasVertexNormals = agreedVertexNormals;
    }

    private void RecordImageUpload(CommandBuffer command, in RgbaTextureImage source, ref SampledImage image, List<GpuBuffer> staging,
        bool arrayView = false) =>
        VulkanTextureUploader.RecordImageUpload(
            _vk!, _physicalDevice, _device, in _memoryProperties, _meshUsage, _bcCompressionEnabled,
            command, in source, ref image, staging, arrayView, memoryBlocks: _memoryBlocks);

    private void RecordMeshImageUpload(CommandBuffer command, in RgbaTextureImage source, ref SampledImage image, List<GpuBuffer> staging,
        Silk.NET.Vulkan.Buffer packed, ulong offset,
        bool arrayView = false) =>
        VulkanTextureUploader.RecordImageUpload(
            _vk!, _physicalDevice, _device, in _memoryProperties, _meshUsage, _bcCompressionEnabled,
            command, in source, ref image, staging, arrayView, _hostImageCopy, HostImageCopyEnabled, _memoryBlocks, packed, packed.Handle == 0 ? 0 : offset);

    private int ComputeInitialStreamTopMip(in RgbaTextureImage source)
    {
        var tail = TextureMipStreamingOrchestrator.ComputeTailTopMip(
            source.Width, source.Height, source.MipCount, _mipStreaming.MinResidentTailDimension);
        if (source.PixelFormat == TexturePixelFormat.Rgba8 && source.MipCount >= 2)
            tail = Math.Min(tail, source.MipCount - 2);
        return tail;
    }

    private bool AllImagesSupportHostCopy(ReadOnlySpan<RgbaTextureImage> images)
    {
        if (_hostImageCopy is not { IsSupported: true } || !HostImageCopyEnabled)
            return false;
        for (var i = 0; i < images.Length; i++)
        {
            ref readonly var img = ref images[i];
            if (_mipStreaming.Enabled && img.MipCount > 1)
            {
                var topMip = ComputeInitialStreamTopMip(in img);
                var sliced = topMip > 0 ? img.SliceFromMip(topMip) : img;
                if (!_hostImageCopy.CanUpload(in sliced, _bcCompressionEnabled))
                    return false;
            }
            else if (!_hostImageCopy.CanUpload(in img, _bcCompressionEnabled))
            {
                return false;
            }
        }
        return true;
    }

    private void UnregisterStreamableSlot(int slotId)
    {
        if (_streamableBindings is { } bindings && (uint)slotId < (uint)bindings.Length)
            bindings[slotId] = default;
        _mipStreamingOrchestrator?.Unregister(slotId);
    }

    private float ComputeWorldRadius(in BoundingBox3 bounds, MeshBatch? batch, SkinnedBatch? skinnedBatch)
    {
        if (batch is not null && batch.TransformedBounds.Length > 0)
        {
            batch.TransformedBounds[0].GetAxisAlignedBounds(out _, out var ext);
            return MathF.Max(0.5f, ext.Length());
        }
        if (skinnedBatch is not null && skinnedBatch.TransformedBounds.Length > 0)
        {
            skinnedBatch.TransformedBounds[0].GetAxisAlignedBounds(out _, out var ext);
            return MathF.Max(0.5f, ext.Length());
        }
        return MathF.Max(0.5f, (bounds.Max - bounds.Min).Length() * 0.5f);
    }

    private List<GpuBuffer>?[]? _mipStaging;

    private void ReleaseMipStaging(int slot)
    {
        if (_mipStaging?[slot] is not { Count: > 0 } buffers)
            return;
        foreach (var buffer in buffers)
            DestroyBuffer(in buffer);
        buffers.Clear();
    }

    private void UpdateMipStreaming(Vector3 worldEye, float verticalFovRadians)
    {
        if (!_mipStreaming.Enabled ||
            _mipStreamingOrchestrator is not { TrackedCount: > 0 } orchestrator ||
            _streamableBindings is not { } bindings)
            return;

        var screenHeight = MathF.Max(1f, _renderExtent.Height);
        var clampedFov = Math.Clamp(verticalFovRadians, 0.05f, MathF.PI - 0.05f);

        for (var i = 0; i < bindings.Length; i++)
        {
            ref readonly var binding = ref bindings[i];
            if (binding.Resources is null || binding.Resources.StreamingReleased)
                continue;

            var distance = ComputeBindingDistance(worldEye, in binding);
            orchestrator.UpdateObservation(i, distance, screenHeight, clampedFov, _submittedFrameCounter);
        }

        var driverBudget = _memoryBudget.QueryDeviceLocalVramBudget(_vk!, _physicalDevice);
        Span<MipStreamingOperation> ops = stackalloc MipStreamingOperation[16];
        var opCount = orchestrator.Evaluate(_submittedFrameCounter, ops, in driverBudget);
        if (opCount == 0)
            return;

        // Material sets are shared by frame slots. Wait only when a residency change actually updates bindings.
        for (var slot = 0; slot < MaxFramesInFlight; slot++)
        {
            if (slot == _frameIndex)
                continue;
            var fence = _frameSync.GetInFlightFence(slot);
            var status = _vk!.GetFenceStatus(_device, fence);
            if (status == Result.NotReady)
                EnsureSuccess(_vk.WaitForFences(_device, 1, &fence, true, ulong.MaxValue), "vkWaitForFences(mip streaming)");
            else
                EnsureSuccess(status, "vkGetFenceStatus(mip streaming)");
        }

        _mipStaging ??= new List<GpuBuffer>?[MaxFramesInFlight];
        var staging = _mipStaging[_frameIndex] ??= new List<GpuBuffer>(16);
        for (var i = 0; i < opCount; i++)
        {
            ref readonly var op = ref ops[i];
            if ((uint)op.SlotId >= (uint)bindings.Length)
                continue;
            ref readonly var binding = ref bindings[op.SlotId];
            if (binding.Resources is not { } res || res.StreamingReleased || res.StreamableImages is null)
                continue;

            ref var entry = ref res.StreamableImages[binding.EntryIndex];
            var sliced = entry.SourceImage.SliceFromMip(op.TargetTopMip);
            SampledImage nextImage = default;
            try
            {
                VulkanTextureUploader.RecordImageUpload(
                    _vk!, _physicalDevice, _device, in _memoryProperties, _meshUsage,
                    _bcCompressionEnabled, _commandBuffer, in sliced, ref nextImage, staging,
                    entry.ArrayView, _hostImageCopy, HostImageCopyEnabled, _memoryBlocks);
            }
            catch
            {
                DestroySampledImage(in nextImage);
                throw;
            }

            var oldImage = res.Images[entry.ImageIndex];
            res.Images[entry.ImageIndex] = nextImage;
            entry.CurrentTopMip = op.TargetTopMip;

            if (res.StreamableMaterials is { } mats && res.StreamableTextures is { } texs)
            {
                VulkanTextureUploader.UpdateMaterialImageBindings(
                    _vk!, _device, _samplerCache, res.Images, res.MaterialDescriptors, mats, texs, entry.ImageIndex);

                if (_bindlessTable.IsReady && res.BindlessTextureSlots.Length == texs.Length)
                {
                    for (var t = 0; t < texs.Length; t++)
                    {
                        if (texs[t].ImageIndex == entry.ImageIndex && res.BindlessTextureSlots[t] >= 0)
                        {
                            _bindlessTable.UpdateTexture(
                                res.BindlessTextureSlots[t],
                                nextImage.View,
                                GetOrCreateSampler(texs[t].Sampler));
                        }
                    }
                }
            }

            DestroySampledImage(in oldImage);
        }
    }

    private float ComputeBindingDistance(Vector3 worldEye, in StreamableImageBinding binding)
    {
        if (binding.Batch is { } batch)
            return MinDistanceToBoxes(worldEye, batch.TransformedBounds);
        if (binding.SkinnedBatch is { } skinned)
            return MinDistanceToBoxes(worldEye, skinned.TransformedBounds);
        if (_meshInstances is not null && _primaryInstanceBounds.Length >= _meshInstances.Length)
            return MinDistanceToBoxes(worldEye, _primaryInstanceBounds.AsSpan(0, _meshInstances.Length));

        var center = (binding.FallbackBounds.Min + binding.FallbackBounds.Max) * 0.5f + _previewCamera.ModelCenter;
        var extent = (binding.FallbackBounds.Max - binding.FallbackBounds.Min) * 0.5f;
        var delta = Vector3.Max(Vector3.Abs(worldEye - center) - extent, Vector3.Zero);
        return delta.Length();

        static float MinDistanceToBoxes(Vector3 eye, ReadOnlySpan<ViewFrustum.TransformedBox> boxes)
        {
            if (boxes.IsEmpty)
                return 1_000_000f;
            var step = boxes.Length > 32 ? Math.Max(1, boxes.Length / 32) : 1;
            var bestSq = float.MaxValue;
            for (var i = 0; i < boxes.Length; i += step)
            {
                boxes[i].GetAxisAlignedBounds(out var c, out var e);
                var delta = Vector3.Max(Vector3.Abs(eye - c) - e, Vector3.Zero);
                var dSq = delta.LengthSquared();
                if (dSq < bestSq)
                    bestSq = dSq;
            }
            return MathF.Sqrt(bestSq);
        }
    }

    // The four trailing vec4s in the generated layout are only read by custom shaders.
    private static ulong MaterialSize(bool custom) =>
        (ulong)(sizeof(GpuMaterialParams) - (custom ? 0 : 4 * sizeof(Vector4)));

    internal static ulong MaterialStride(bool custom, ulong alignment) => AlignUp(MaterialSize(custom), alignment);

    private void WriteMaterialDescriptor(MeshResources resources, int materialIndex, in MeshMaterial material,
        ReadOnlySpan<MeshTexture> textures, ulong uniformOffset) =>
        VulkanTextureUploader.WriteMaterialDescriptor(
            _vk!, _device, _baseColorLayout, _samplerCache, _defaultTextures,
            resources.Images, resources.DescriptorPool, in resources.MaterialUniforms,
            resources.MaterialDescriptors, materialIndex, in material, textures, uniformOffset,
            MaterialSize(NeedsUniformTail(in material)));

    private static Format ToVulkanFormat(TexturePixelFormat pixelFormat, TextureColorSpace colorSpace) =>
        VulkanTextureValidation.ToVulkanFormat(pixelFormat, colorSpace);
}
