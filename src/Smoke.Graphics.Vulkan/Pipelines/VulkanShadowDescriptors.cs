using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Owns the immutable shadow comparison sampler, descriptor set layout (set 1), descriptor pool,
/// and per-frame descriptor sets binding the cascaded shadow map and scene uniform buffer.
/// </summary>
internal sealed unsafe class VulkanShadowDescriptors(IVulkanPassHost host, int maxFramesInFlight)
{
    private const int BindingCount = 16;
    // Bindings WriteInitial fills: all but reflection history (12) and the opaque scene (13).
    private const int InitialWrites = 14;

    private Sampler _sampler;
    private Sampler _depthSampler;
    private Sampler _historySampler;
    private DescriptorSetLayout _layout;
    private DescriptorPool _pool;
    private readonly DescriptorSet[] _sets = new DescriptorSet[maxFramesInFlight];

    public DescriptorSetLayout Layout => _layout;
    public DescriptorSet CurrentSet => _sets[host.FrameIndex];

    public void Create(bool linearFiltering)
    {
        var vk = host.Vk;
        var device = host.Device;

        // An immutable comparison sampler avoids MoltenVK's portability restriction on mutable comparison samplers.
        var filter = linearFiltering ? Filter.Linear : Filter.Nearest;
        var samplerInfo = new SamplerCreateInfo
        {
            SType = StructureType.SamplerCreateInfo,
            MagFilter = filter,
            MinFilter = filter,
            MipmapMode = SamplerMipmapMode.Nearest,
            AddressModeU = SamplerAddressMode.ClampToEdge,
            AddressModeV = SamplerAddressMode.ClampToEdge,
            AddressModeW = SamplerAddressMode.ClampToEdge,
            CompareEnable = true,
            CompareOp = CompareOp.LessOrEqual,
            MinLod = 0,
            MaxLod = 0,
            BorderColor = BorderColor.FloatOpaqueWhite
        };
        VulkanResult.EnsureSuccess(vk.CreateSampler(device, &samplerInfo, null, out _sampler), "vkCreateSampler(shadow map)");
        // The same shadow array read as raw depth, for the blocker search of soft shadows.
        samplerInfo.MagFilter = Filter.Nearest;
        samplerInfo.MinFilter = Filter.Nearest;
        samplerInfo.CompareEnable = false;
        VulkanResult.EnsureSuccess(vk.CreateSampler(device, &samplerInfo, null, out _depthSampler), "vkCreateSampler(shadow depth)");
        // Last frame's resolved colour, read by screen-space reflections.
        samplerInfo.MagFilter = Filter.Linear;
        samplerInfo.MinFilter = Filter.Linear;
        VulkanResult.EnsureSuccess(vk.CreateSampler(device, &samplerInfo, null, out _historySampler), "vkCreateSampler(reflection history)");

        var sampler = _sampler;
        var depthSampler = _depthSampler;
        var historySamplers = stackalloc Sampler[2] { _historySampler, _historySampler };
        var bindings = stackalloc DescriptorSetLayoutBinding[BindingCount];
        bindings[0] = new DescriptorSetLayoutBinding
        {
            Binding = 0,
            DescriptorType = DescriptorType.CombinedImageSampler,
            DescriptorCount = 1,
            StageFlags = ShaderStageFlags.FragmentBit,
            PImmutableSamplers = &sampler
        };
        bindings[1] = new DescriptorSetLayoutBinding
        {
            Binding = 1,
            DescriptorType = DescriptorType.UniformBuffer,
            DescriptorCount = 1,
            StageFlags = ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit
        };
        bindings[2] = new DescriptorSetLayoutBinding
        {
            Binding = 2,
            DescriptorType = DescriptorType.StorageBuffer,
            DescriptorCount = 1,
            StageFlags = ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit
        };
        bindings[3] = new DescriptorSetLayoutBinding
        {
            Binding = 3,
            DescriptorType = DescriptorType.StorageBuffer,
            DescriptorCount = 1,
            StageFlags = ShaderStageFlags.FragmentBit
        };
        bindings[4] = new DescriptorSetLayoutBinding
        {
            Binding = 4,
            DescriptorType = DescriptorType.CombinedImageSampler,
            DescriptorCount = 1,
            StageFlags = ShaderStageFlags.FragmentBit,
            PImmutableSamplers = &sampler
        };
        bindings[5] = new DescriptorSetLayoutBinding
        {
            Binding = 5,
            DescriptorType = DescriptorType.CombinedImageSampler,
            DescriptorCount = 1,
            StageFlags = ShaderStageFlags.FragmentBit
        };
        bindings[6] = new DescriptorSetLayoutBinding
        {
            Binding = 6,
            DescriptorType = DescriptorType.CombinedImageSampler,
            DescriptorCount = 1,
            StageFlags = ShaderStageFlags.FragmentBit
        };
        bindings[7] = new DescriptorSetLayoutBinding
        {
            Binding = 7,
            DescriptorType = DescriptorType.StorageBuffer,
            DescriptorCount = 1,
            StageFlags = ShaderStageFlags.FragmentBit
        };
        bindings[8] = new DescriptorSetLayoutBinding
        {
            Binding = 8,
            DescriptorType = DescriptorType.StorageBuffer,
            DescriptorCount = 1,
            StageFlags = ShaderStageFlags.VertexBit
        };
        bindings[9] = new DescriptorSetLayoutBinding
        {
            Binding = 9,
            DescriptorType = DescriptorType.CombinedImageSampler,
            DescriptorCount = 1,
            StageFlags = ShaderStageFlags.FragmentBit
        };
        bindings[10] = new DescriptorSetLayoutBinding
        {
            Binding = 10,
            DescriptorType = DescriptorType.CombinedImageSampler,
            DescriptorCount = 1,
            StageFlags = ShaderStageFlags.FragmentBit,
            PImmutableSamplers = &depthSampler
        };
        bindings[11] = new DescriptorSetLayoutBinding
        {
            Binding = 11,
            DescriptorType = DescriptorType.StorageBuffer,
            DescriptorCount = 1,
            StageFlags = ShaderStageFlags.FragmentBit
        };
        // The two temporal anti-aliasing history images: colour and view depth of the last resolved frame.
        bindings[12] = new DescriptorSetLayoutBinding
        {
            Binding = 12,
            DescriptorType = DescriptorType.CombinedImageSampler,
            DescriptorCount = 2,
            StageFlags = ShaderStageFlags.FragmentBit,
            PImmutableSamplers = historySamplers
        };
        var sceneSamplers = stackalloc Sampler[2] { _historySampler, _depthSampler };
        bindings[13] = new DescriptorSetLayoutBinding
        {
            Binding = 13,
            DescriptorType = DescriptorType.CombinedImageSampler,
            DescriptorCount = 2,
            StageFlags = ShaderStageFlags.FragmentBit,
            PImmutableSamplers = sceneSamplers
        };
        bindings[14] = new DescriptorSetLayoutBinding
        {
            Binding = 14,
            DescriptorType = DescriptorType.StorageBuffer,
            DescriptorCount = 1,
            StageFlags = ShaderStageFlags.FragmentBit
        };
        bindings[15] = new DescriptorSetLayoutBinding
        {
            Binding = 15,
            DescriptorType = DescriptorType.StorageBuffer,
            DescriptorCount = 1,
            StageFlags = ShaderStageFlags.FragmentBit
        };
        var layoutInfo = new DescriptorSetLayoutCreateInfo
        {
            SType = StructureType.DescriptorSetLayoutCreateInfo,
            BindingCount = BindingCount,
            PBindings = bindings
        };
        VulkanResult.EnsureSuccess(vk.CreateDescriptorSetLayout(device, &layoutInfo, null, out _layout), "vkCreateDescriptorSetLayout(shadow)");

        var sizes = stackalloc DescriptorPoolSize[3]
        {
            new DescriptorPoolSize { Type = DescriptorType.CombinedImageSampler, DescriptorCount = (uint)(10 * maxFramesInFlight) },
            new DescriptorPoolSize { Type = DescriptorType.UniformBuffer, DescriptorCount = (uint)maxFramesInFlight },
            new DescriptorPoolSize { Type = DescriptorType.StorageBuffer, DescriptorCount = (uint)(7 * maxFramesInFlight) }
        };
        var poolInfo = new DescriptorPoolCreateInfo
        {
            SType = StructureType.DescriptorPoolCreateInfo,
            MaxSets = (uint)maxFramesInFlight,
            PoolSizeCount = 3,
            PPoolSizes = sizes
        };
        VulkanResult.EnsureSuccess(vk.CreateDescriptorPool(device, &poolInfo, null, out _pool), "vkCreateDescriptorPool(shadow)");

        var layouts = stackalloc DescriptorSetLayout[maxFramesInFlight];
        for (var i = 0; i < maxFramesInFlight; i++)
            layouts[i] = _layout;
        var allocation = new DescriptorSetAllocateInfo
        {
            SType = StructureType.DescriptorSetAllocateInfo,
            DescriptorPool = _pool,
            DescriptorSetCount = (uint)maxFramesInFlight,
            PSetLayouts = layouts
        };
        fixed (DescriptorSet* sets = _sets)
            VulkanResult.EnsureSuccess(vk.AllocateDescriptorSets(device, &allocation, sets), "vkAllocateDescriptorSets(shadow)");
    }

    public void UpdateStorageBuffer(int slot, uint binding, Silk.NET.Vulkan.Buffer buffer, ulong range)
    {
        if (_sets.Length == 0 || _sets[slot].Handle == 0 || buffer.Handle == 0)
            return;
        var info = new DescriptorBufferInfo { Buffer = buffer, Offset = 0, Range = range };
        var write = new WriteDescriptorSet
        {
            SType = StructureType.WriteDescriptorSet,
            DstSet = _sets[slot],
            DstBinding = binding,
            DescriptorCount = 1,
            DescriptorType = DescriptorType.StorageBuffer,
            PBufferInfo = &info
        };
        host.Vk.UpdateDescriptorSets(host.Device, 1, &write, 0, null);
    }

    public void WriteInitial<TUniform, TLocalLight, TCluster, TProbe, TLattice>(
        ImageView shadowArrayView,
        VulkanUniformBufferRing<TUniform> uniformRing,
        VulkanMappedBufferRing<TLocalLight> localLightRing,
        VulkanMappedBufferRing<TCluster> clusterGridRing,
        ImageView localShadowAtlasView,
        VulkanIblResources iblResources,
        VulkanMappedBufferRing<TProbe> probeRing,
        VulkanMappedBufferRing<TLattice> latticeRing,
        DescriptorImageInfo cloudShadow,
        VulkanMappedBufferRing<float> rainOcclusionRing,
        VulkanMappedBufferRing<uint> waterRippleRing)
        where TUniform : unmanaged
        where TLocalLight : unmanaged
        where TCluster : unmanaged
        where TProbe : unmanaged
        where TLattice : unmanaged
    {
        Array.Clear(_lastOpaqueColor);
        Array.Clear(_lastOpaqueDepth);
        Array.Fill(_lastShadowMap, shadowArrayView);
        Array.Fill(_lastLocalShadowAtlas, localShadowAtlasView);
        var imageInfo = new DescriptorImageInfo { ImageView = shadowArrayView, ImageLayout = ImageLayout.ShaderReadOnlyOptimal };
        var atlasImageInfo = new DescriptorImageInfo { ImageView = localShadowAtlasView, ImageLayout = ImageLayout.ShaderReadOnlyOptimal };
        var brdfInfo = new DescriptorImageInfo { Sampler = iblResources.BrdfLutSampler, ImageView = iblResources.BrdfLutView, ImageLayout = ImageLayout.ShaderReadOnlyOptimal };
        var cubeInfo = new DescriptorImageInfo { Sampler = iblResources.SkyCubeSampler, ImageView = iblResources.SkyCubeView, ImageLayout = ImageLayout.ShaderReadOnlyOptimal };
        var writes = stackalloc WriteDescriptorSet[InitialWrites * maxFramesInFlight];
        var bufferInfos = stackalloc DescriptorBufferInfo[maxFramesInFlight];
        var localLightInfos = stackalloc DescriptorBufferInfo[maxFramesInFlight];
        var clusterInfos = stackalloc DescriptorBufferInfo[maxFramesInFlight];
        var probeInfos = stackalloc DescriptorBufferInfo[maxFramesInFlight];
        var latticeInfos = stackalloc DescriptorBufferInfo[maxFramesInFlight];
        var rainInfos = stackalloc DescriptorBufferInfo[maxFramesInFlight];
        var rippleInfos = stackalloc DescriptorBufferInfo[maxFramesInFlight];
        var lightProbeInfos = stackalloc DescriptorBufferInfo[maxFramesInFlight];
        for (var slot = 0; slot < maxFramesInFlight; slot++)
        {
            bufferInfos[slot] = uniformRing.GetBufferInfo(slot);
            localLightInfos[slot] = new DescriptorBufferInfo
            {
                Buffer = localLightRing.GetBuffer(slot).Handle,
                Offset = 0,
                Range = (ulong)sizeof(TLocalLight)
            };
            clusterInfos[slot] = new DescriptorBufferInfo
            {
                Buffer = clusterGridRing.GetBuffer(slot).Handle,
                Offset = 0,
                Range = (ulong)sizeof(TCluster)
            };
            probeInfos[slot] = new DescriptorBufferInfo
            {
                Buffer = probeRing.GetBuffer(slot).Handle,
                Offset = 0,
                Range = (ulong)sizeof(TProbe)
            };
            rainInfos[slot] = new DescriptorBufferInfo
            {
                Buffer = rainOcclusionRing.GetBuffer(slot).Handle,
                Offset = 0,
                Range = rainOcclusionRing.GetByteLength(slot)
            };
            rippleInfos[slot] = new DescriptorBufferInfo
            {
                Buffer = waterRippleRing.GetBuffer(slot).Handle,
                Offset = 0,
                Range = waterRippleRing.GetByteLength(slot)
            };
            lightProbeInfos[slot] = new DescriptorBufferInfo
            {
                // A header-only range yields an empty runtime array without allocating a probe buffer.
                Buffer = clusterGridRing.GetBuffer(slot).Handle,
                Offset = 0,
                Range = 48
            };
            latticeInfos[slot] = new DescriptorBufferInfo
            {
                Buffer = latticeRing.GetBuffer(slot).Handle,
                Offset = 0,
                Range = latticeRing.GetByteLength(slot)
            };
            var wBase = slot * InitialWrites;
            writes[wBase] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _sets[slot],
                DstBinding = 0,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.CombinedImageSampler,
                PImageInfo = &imageInfo
            };
            writes[wBase + 1] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _sets[slot],
                DstBinding = 1,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.UniformBuffer,
                PBufferInfo = &bufferInfos[slot]
            };
            writes[wBase + 2] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _sets[slot],
                DstBinding = 2,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.StorageBuffer,
                PBufferInfo = &localLightInfos[slot]
            };
            writes[wBase + 3] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _sets[slot],
                DstBinding = 3,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.StorageBuffer,
                PBufferInfo = &clusterInfos[slot]
            };
            writes[wBase + 4] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _sets[slot],
                DstBinding = 4,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.CombinedImageSampler,
                PImageInfo = &atlasImageInfo
            };
            writes[wBase + 5] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _sets[slot],
                DstBinding = 5,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.CombinedImageSampler,
                PImageInfo = &brdfInfo
            };
            writes[wBase + 6] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _sets[slot],
                DstBinding = 6,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.CombinedImageSampler,
                PImageInfo = &cubeInfo
            };
            writes[wBase + 7] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _sets[slot],
                DstBinding = 7,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.StorageBuffer,
                PBufferInfo = &probeInfos[slot]
            };
            writes[wBase + 8] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _sets[slot],
                DstBinding = 8,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.StorageBuffer,
                PBufferInfo = &latticeInfos[slot]
            };
            writes[wBase + 9] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _sets[slot],
                DstBinding = 9,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.CombinedImageSampler,
                PImageInfo = &cloudShadow
            };
            writes[wBase + 10] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _sets[slot],
                DstBinding = 10,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.CombinedImageSampler,
                PImageInfo = &imageInfo
            };
            writes[wBase + 11] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _sets[slot],
                DstBinding = 11,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.StorageBuffer,
                PBufferInfo = &rainInfos[slot]
            };
            writes[wBase + 12] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _sets[slot],
                DstBinding = 14,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.StorageBuffer,
                PBufferInfo = &rippleInfos[slot]
            };
            writes[wBase + 13] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _sets[slot],
                DstBinding = 15,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.StorageBuffer,
                PBufferInfo = &lightProbeInfos[slot]
            };
        }
        host.Vk.UpdateDescriptorSets(host.Device, (uint)(InitialWrites * maxFramesInFlight), writes, 0, null);
    }

    private readonly ImageView[] _lastOpaqueColor = new ImageView[maxFramesInFlight];
    private readonly ImageView[] _lastOpaqueDepth = new ImageView[maxFramesInFlight];

    private readonly ImageView[] _lastShadowMap = new ImageView[maxFramesInFlight];
    private readonly ImageView[] _lastLocalShadowAtlas = new ImageView[maxFramesInFlight];

    /// <summary>
    /// Points the current frame's set at the shadow images when they were replaced. Only this set is free to change, because the
    /// other one may belong to a frame in flight.
    /// </summary>
    public void BindShadowImages(ImageView shadowMap, ImageView localShadowAtlas)
    {
        var slot = host.FrameIndex;
        if (_lastShadowMap[slot].Handle == shadowMap.Handle && _lastLocalShadowAtlas[slot].Handle == localShadowAtlas.Handle)
            return;
        _lastShadowMap[slot] = shadowMap;
        _lastLocalShadowAtlas[slot] = localShadowAtlas;
        var shadowInfo = new DescriptorImageInfo { ImageView = shadowMap, ImageLayout = ImageLayout.ShaderReadOnlyOptimal };
        var atlasInfo = new DescriptorImageInfo { ImageView = localShadowAtlas, ImageLayout = ImageLayout.ShaderReadOnlyOptimal };
        var writes = stackalloc WriteDescriptorSet[3];
        for (var i = 0; i < 3; i++)
        {
            writes[i] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = CurrentSet,
                DstBinding = i switch { 0 => 0u, 1 => 10u, _ => 4u },
                DescriptorCount = 1,
                DescriptorType = DescriptorType.CombinedImageSampler,
                PImageInfo = i == 2 ? &atlasInfo : &shadowInfo
            };
        }
        host.Vk.UpdateDescriptorSets(host.Device, 3, writes, 0, null);
    }

    public void UpdateCloudShadowView(DescriptorImageInfo cloudShadow)
    {
        var writes = stackalloc WriteDescriptorSet[maxFramesInFlight];
        for (var slot = 0; slot < maxFramesInFlight; slot++)
        {
            writes[slot] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _sets[slot],
                DstBinding = 9,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.CombinedImageSampler,
                PImageInfo = &cloudShadow
            };
        }
        host.Vk.UpdateDescriptorSets(host.Device, (uint)maxFramesInFlight, writes, 0, null);
    }

    public void BindOpaqueScene(ImageView color, ImageView depth)
    {
        var slot = host.FrameIndex;
        if (_lastOpaqueColor[slot].Handle == color.Handle && _lastOpaqueDepth[slot].Handle == depth.Handle)
            return;
        _lastOpaqueColor[slot] = color;
        _lastOpaqueDepth[slot] = depth;
        var infos = stackalloc DescriptorImageInfo[2]
        {
            new() { ImageView = color, ImageLayout = ImageLayout.ShaderReadOnlyOptimal },
            new() { ImageView = depth, ImageLayout = ImageLayout.ShaderReadOnlyOptimal }
        };
        var write = new WriteDescriptorSet
        {
            SType = StructureType.WriteDescriptorSet,
            DstSet = CurrentSet, DstBinding = 13, DescriptorCount = 2,
            DescriptorType = DescriptorType.CombinedImageSampler, PImageInfo = infos
        };
        host.Vk.UpdateDescriptorSets(host.Device, 1, &write, 0, null);
    }

    private readonly ImageView[] _lastReflectionFirst = new ImageView[maxFramesInFlight];
    private readonly ImageView[] _lastReflectionSecond = new ImageView[maxFramesInFlight];

    /// <summary>Points the current frame's set at the reflection history when it was replaced, like <see cref="BindShadowImages"/>.</summary>
    public void BindReflectionHistory(ImageView first, ImageView second)
    {
        var slot = host.FrameIndex;
        if (_lastReflectionFirst[slot].Handle != first.Handle || _lastReflectionSecond[slot].Handle != second.Handle)
            WriteReflectionHistory(slot, 1, first, second);
    }

    /// <summary>
    /// Binds the two images screen-space reflections read last frame's colour and depth from, in every set. Call only while no frame
    /// is in flight.
    /// </summary>
    public void UpdateReflectionHistory(ImageView first, ImageView second) =>
        WriteReflectionHistory(0, maxFramesInFlight, first, second);

    private void WriteReflectionHistory(int firstSlot, int count, ImageView first, ImageView second)
    {
        var infos = stackalloc DescriptorImageInfo[2]
        {
            new DescriptorImageInfo { ImageView = first, ImageLayout = ImageLayout.ShaderReadOnlyOptimal },
            new DescriptorImageInfo { ImageView = second, ImageLayout = ImageLayout.ShaderReadOnlyOptimal }
        };
        var writes = stackalloc WriteDescriptorSet[count];
        for (var i = 0; i < count; i++)
        {
            var slot = firstSlot + i;
            _lastReflectionFirst[slot] = first;
            _lastReflectionSecond[slot] = second;
            writes[i] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _sets[slot],
                DstBinding = 12,
                DescriptorCount = 2,
                DescriptorType = DescriptorType.CombinedImageSampler,
                PImageInfo = infos
            };
        }
        host.Vk.UpdateDescriptorSets(host.Device, (uint)count, writes, 0, null);
    }

    public void Destroy()
    {
        var vk = host.Vk;
        var device = host.Device;
        for (var i = 0; i < _sets.Length; i++)
            _sets[i] = default;
        if (_pool.Handle != 0) vk.DestroyDescriptorPool(device, _pool, null);
        if (_layout.Handle != 0) vk.DestroyDescriptorSetLayout(device, _layout, null);
        if (_sampler.Handle != 0) vk.DestroySampler(device, _sampler, null);
        if (_depthSampler.Handle != 0) vk.DestroySampler(device, _depthSampler, null);
        if (_historySampler.Handle != 0) vk.DestroySampler(device, _historySampler, null);
        _pool = default;
        _layout = default;
        _sampler = default;
        _depthSampler = default;
        _historySampler = default;
    }
}
