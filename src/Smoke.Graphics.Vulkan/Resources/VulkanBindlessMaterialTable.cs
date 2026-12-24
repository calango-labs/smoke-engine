using Silk.NET.Vulkan;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Global bindless descriptor table (set 3): dynamically indexed sampled-image array (binding 0),
/// material parameter SSBO (binding 1), and per-indirect-draw material ID map partitioned by frame-in-flight (binding 2).
/// </summary>
internal sealed unsafe class VulkanBindlessMaterialTable(IVulkanPassHost host, int maxFramesInFlight)
{
    public const int MaxBindlessTextures = 2048;
    public const int MaxBindlessMaterials = 2048;
    public const int MaxIndirectDrawMappingsPerFrame = 4096;

    public const uint DefaultWhiteSrgbSlot = 0;
    public const uint DefaultFlatNormalSlot = 1;
    public const uint DefaultWhiteLinearSlot = 2;
    public const uint DefaultBlackSlot = 3;
    private const int ReservedDefaultTextureCount = 4;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct GpuBindlessMaterial
    {
        public Vector4 BaseColorFactor;
        public Vector4 EmissiveAlpha;
        public Vector4 PbrParams;
        public Vector4 PbrFlags;
        public Vector4 SurfaceFlags;
        public Vector4 ExtendedSurface;
        public uint BaseColorTexIndex;
        public uint NormalTexIndex;
        public uint MetallicRoughnessTexIndex;
        public uint OcclusionTexIndex;
        public uint EmissiveTexIndex;
        public uint Flags;
        public uint Reserved0;
        public uint Reserved1;
    }

    private readonly int[] _freeTextures = new int[MaxBindlessTextures];
    private int _freeTextureCount;
    private int _nextTextureSlot = ReservedDefaultTextureCount;

    private readonly int[] _freeMaterials = new int[MaxBindlessMaterials];
    private int _freeMaterialCount;
    private int _nextMaterialSlot;

    private GpuBuffer _materialBuffer;
    private GpuBuffer _materialStagingBuffer;
    private GpuBindlessMaterial* _mappedMaterials;
    private bool _materialsDirty;
    private int _dirtyMinSlot = int.MaxValue;
    private int _dirtyMaxSlot = -1;
    private GpuBuffer _cmdMapBuffer;
    private uint* _mappedCmdMap;

    private DescriptorSetLayout _setLayout;
    private DescriptorPool _pool;
    private DescriptorSet _descriptorSet;
    private bool _bindlessEnabled;

    public DescriptorSetLayout SetLayout => _setLayout;
    public DescriptorSet DescriptorSet => _descriptorSet;
    public bool IsReady => _bindlessEnabled && _descriptorSet.Handle != 0;

    public void Create(bool bindlessEnabled, VulkanDefaultTextures defaultTextures, Sampler defaultSampler)
    {
        _bindlessEnabled = bindlessEnabled;
        var vk = host.Vk;
        var device = host.Device;

        CreateSetLayout(vk, device, bindlessEnabled);

        var totalCmdEntries = (ulong)maxFramesInFlight * MaxIndirectDrawMappingsPerFrame;
        var materialBytes = (ulong)(MaxBindlessMaterials * sizeof(GpuBindlessMaterial));
        var cmdMapBytes = totalCmdEntries * sizeof(uint);

        _materialBuffer = new GpuBuffer { ExcludeFromMeshUsage = true };
        host.CreateBuffer(
            materialBytes,
            BufferUsageFlags.StorageBufferBit | BufferUsageFlags.TransferDstBit,
            MemoryPropertyFlags.DeviceLocalBit,
            ref _materialBuffer);

        _materialStagingBuffer = new GpuBuffer { ExcludeFromMeshUsage = true };
        host.CreateBuffer(
            materialBytes,
            BufferUsageFlags.TransferSrcBit,
            MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit,
            ref _materialStagingBuffer);
        void* mappedMat = null;
        VulkanResult.EnsureSuccess(vk.MapMemory(device, _materialStagingBuffer.Memory, 0, materialBytes, 0, &mappedMat), "vkMapMemory(bindless materials staging)");
        _mappedMaterials = (GpuBindlessMaterial*)mappedMat;
        _materialsDirty = false;
        _dirtyMinSlot = int.MaxValue;
        _dirtyMaxSlot = -1;

        _cmdMapBuffer = new GpuBuffer { ExcludeFromMeshUsage = true };
        host.CreateBuffer(
            cmdMapBytes,
            BufferUsageFlags.StorageBufferBit,
            MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit,
            ref _cmdMapBuffer);
        void* mappedMap = null;
        VulkanResult.EnsureSuccess(vk.MapMemory(device, _cmdMapBuffer.Memory, 0, cmdMapBytes, 0, &mappedMap), "vkMapMemory(bindless cmd map)");
        _mappedCmdMap = (uint*)mappedMap;
        new Span<uint>(_mappedCmdMap, (int)totalCmdEntries).Clear();

        var samplerCount = bindlessEnabled ? (uint)MaxBindlessTextures : 1u;
        var poolSizes = stackalloc DescriptorPoolSize[2]
        {
            new DescriptorPoolSize { Type = DescriptorType.CombinedImageSampler, DescriptorCount = samplerCount },
            new DescriptorPoolSize { Type = DescriptorType.StorageBuffer, DescriptorCount = 2u }
        };
        var poolInfo = new DescriptorPoolCreateInfo
        {
            SType = StructureType.DescriptorPoolCreateInfo,
            Flags = bindlessEnabled ? DescriptorPoolCreateFlags.UpdateAfterBindBit : DescriptorPoolCreateFlags.None,
            MaxSets = 1,
            PoolSizeCount = 2,
            PPoolSizes = poolSizes
        };
        VulkanResult.EnsureSuccess(vk.CreateDescriptorPool(device, &poolInfo, null, out _pool), "vkCreateDescriptorPool(bindless)");

        var layout = _setLayout;
        var allocInfo = new DescriptorSetAllocateInfo
        {
            SType = StructureType.DescriptorSetAllocateInfo,
            DescriptorPool = _pool,
            DescriptorSetCount = 1,
            PSetLayouts = &layout
        };
        VulkanResult.EnsureSuccess(vk.AllocateDescriptorSets(device, &allocInfo, out _descriptorSet), "vkAllocateDescriptorSets(bindless)");

        var matBufInfo = new DescriptorBufferInfo { Buffer = _materialBuffer.Handle, Offset = 0, Range = materialBytes };
        var cmdBufInfo = new DescriptorBufferInfo { Buffer = _cmdMapBuffer.Handle, Offset = 0, Range = cmdMapBytes };
        var ssboWrites = stackalloc WriteDescriptorSet[2]
        {
            new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _descriptorSet,
                DstBinding = 1,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.StorageBuffer,
                PBufferInfo = &matBufInfo
            },
            new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _descriptorSet,
                DstBinding = 2,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.StorageBuffer,
                PBufferInfo = &cmdBufInfo
            }
        };
        vk.UpdateDescriptorSets(device, 2, ssboWrites, 0, null);

        if (bindlessEnabled)
        {
            WriteTextureSlot((int)DefaultWhiteSrgbSlot, defaultTextures.WhiteSrgbView, defaultSampler);
            WriteTextureSlot((int)DefaultFlatNormalSlot, defaultTextures.FlatNormalView, defaultSampler);
            WriteTextureSlot((int)DefaultWhiteLinearSlot, defaultTextures.WhiteLinearView, defaultSampler);
            WriteTextureSlot((int)DefaultBlackSlot, defaultTextures.BlackView, defaultSampler);
        }
        else
        {
            WriteTextureSlot(0, defaultTextures.WhiteSrgbView, defaultSampler);
        }
    }

    public int RegisterTexture(ImageView view, Sampler sampler)
    {
        if (!IsReady || view.Handle == 0 || sampler.Handle == 0)
            return -1;

        int slot;
        if (_freeTextureCount > 0)
            slot = _freeTextures[--_freeTextureCount];
        else if (_nextTextureSlot < MaxBindlessTextures)
            slot = _nextTextureSlot++;
        else
            return -1;

        WriteTextureSlot(slot, view, sampler);
        return slot;
    }

    public void UpdateTexture(int slot, ImageView view, Sampler sampler)
    {
        if (!IsReady || view.Handle == 0 || sampler.Handle == 0 ||
            slot < ReservedDefaultTextureCount || slot >= MaxBindlessTextures)
            return;
        WriteTextureSlot(slot, view, sampler);
    }

    public void ReleaseTexture(int slot)
    {
        if (!IsReady || slot < ReservedDefaultTextureCount || slot >= MaxBindlessTextures || _freeTextureCount >= _freeTextures.Length)
            return;
        _freeTextures[_freeTextureCount++] = slot;
    }

    public int RegisterMaterial(in GpuBindlessMaterial material)
    {
        if (!IsReady || _mappedMaterials is null)
            return -1;

        int slot;
        if (_freeMaterialCount > 0)
            slot = _freeMaterials[--_freeMaterialCount];
        else if (_nextMaterialSlot < MaxBindlessMaterials)
            slot = _nextMaterialSlot++;
        else
            return -1;

        _mappedMaterials[slot] = material;
        _materialsDirty = true;
        if (slot < _dirtyMinSlot)
            _dirtyMinSlot = slot;
        if (slot > _dirtyMaxSlot)
            _dirtyMaxSlot = slot;
        return slot;
    }

    public void FlushMaterialUploads(CommandBuffer cmd)
    {
        if (!IsReady || !_materialsDirty || _dirtyMaxSlot < _dirtyMinSlot)
            return;

        var offsetBytes = (ulong)(_dirtyMinSlot * sizeof(GpuBindlessMaterial));
        var copyBytes = (ulong)((_dirtyMaxSlot - _dirtyMinSlot + 1) * sizeof(GpuBindlessMaterial));
        var region = new BufferCopy { SrcOffset = offsetBytes, DstOffset = offsetBytes, Size = copyBytes };
        var vk = host.Vk;
        vk.CmdCopyBuffer(cmd, _materialStagingBuffer.Handle, _materialBuffer.Handle, 1, &region);

        var barrier = new BufferMemoryBarrier2
        {
            SType = StructureType.BufferMemoryBarrier2,
            SrcStageMask = PipelineStageFlags2.TransferBit,
            SrcAccessMask = AccessFlags2.TransferWriteBit,
            DstStageMask = PipelineStageFlags2.FragmentShaderBit,
            DstAccessMask = AccessFlags2.ShaderStorageReadBit,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Buffer = _materialBuffer.Handle,
            Offset = offsetBytes,
            Size = copyBytes
        };
        var dep = new DependencyInfo
        {
            SType = StructureType.DependencyInfo,
            BufferMemoryBarrierCount = 1,
            PBufferMemoryBarriers = &barrier
        };
        vk.CmdPipelineBarrier2(cmd, &dep);

        _materialsDirty = false;
        _dirtyMinSlot = int.MaxValue;
        _dirtyMaxSlot = -1;
    }

    public void ReleaseMaterial(int slot)
    {
        if (!IsReady || slot < 0 || slot >= MaxBindlessMaterials || _freeMaterialCount >= _freeMaterials.Length)
            return;
        _freeMaterials[_freeMaterialCount++] = slot;
    }

    public int WriteCommandMaterialIndex(int frameSlot, int commandIndex, uint materialIndex)
    {
        if (_mappedCmdMap is null || commandIndex < 0 || commandIndex >= MaxIndirectDrawMappingsPerFrame)
            return -1;
        var globalIndex = frameSlot * MaxIndirectDrawMappingsPerFrame + commandIndex;
        _mappedCmdMap[globalIndex] = materialIndex;
        return globalIndex;
    }

    public static float EncodeColorDrawBaseCommand(int globalBaseCommandIndex) =>
        globalBaseCommandIndex >= 0 ? -(globalBaseCommandIndex + 1f) : 0f;

    public void Destroy()
    {
        var vk = host.Vk;
        var device = host.Device;
        if (_pool.Handle != 0) vk.DestroyDescriptorPool(device, _pool, null);
        if (_setLayout.Handle != 0) vk.DestroyDescriptorSetLayout(device, _setLayout, null);
        _pool = default;
        _descriptorSet = default;
        _setLayout = default;

        if (_mappedCmdMap is not null && _cmdMapBuffer.Memory.Handle != 0)
            vk.UnmapMemory(device, _cmdMapBuffer.Memory);
        _mappedCmdMap = null;
        host.DestroyBuffer(in _cmdMapBuffer);
        _cmdMapBuffer = default;

        if (_mappedMaterials is not null && _materialStagingBuffer.Memory.Handle != 0)
            vk.UnmapMemory(device, _materialStagingBuffer.Memory);
        _mappedMaterials = null;
        host.DestroyBuffer(in _materialStagingBuffer);
        _materialStagingBuffer = default;
        host.DestroyBuffer(in _materialBuffer);
        _materialBuffer = default;
        _materialsDirty = false;
        _dirtyMinSlot = int.MaxValue;
        _dirtyMaxSlot = -1;

        _freeTextureCount = 0;
        _nextTextureSlot = ReservedDefaultTextureCount;
        _freeMaterialCount = 0;
        _nextMaterialSlot = 0;
    }

    private void CreateSetLayout(Vk vk, Device device, bool bindlessEnabled)
    {
        var bindings = stackalloc DescriptorSetLayoutBinding[3]
        {
            new DescriptorSetLayoutBinding
            {
                Binding = 0,
                DescriptorType = DescriptorType.CombinedImageSampler,
                DescriptorCount = bindlessEnabled ? (uint)MaxBindlessTextures : 1u,
                StageFlags = ShaderStageFlags.FragmentBit
            },
            new DescriptorSetLayoutBinding
            {
                Binding = 1,
                DescriptorType = DescriptorType.StorageBuffer,
                DescriptorCount = 1,
                StageFlags = ShaderStageFlags.FragmentBit
            },
            new DescriptorSetLayoutBinding
            {
                Binding = 2,
                DescriptorType = DescriptorType.StorageBuffer,
                DescriptorCount = 1,
                StageFlags = ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit
            }
        };

        if (bindlessEnabled)
        {
            var bindingFlags = stackalloc DescriptorBindingFlags[3]
            {
                DescriptorBindingFlags.PartiallyBoundBit | DescriptorBindingFlags.UpdateAfterBindBit,
                DescriptorBindingFlags.None,
                DescriptorBindingFlags.None
            };
            var flagsInfo = new DescriptorSetLayoutBindingFlagsCreateInfo
            {
                SType = StructureType.DescriptorSetLayoutBindingFlagsCreateInfo,
                BindingCount = 3,
                PBindingFlags = bindingFlags
            };
            var layoutInfo = new DescriptorSetLayoutCreateInfo
            {
                SType = StructureType.DescriptorSetLayoutCreateInfo,
                PNext = &flagsInfo,
                Flags = DescriptorSetLayoutCreateFlags.UpdateAfterBindPoolBit,
                BindingCount = 3,
                PBindings = bindings
            };
            VulkanResult.EnsureSuccess(vk.CreateDescriptorSetLayout(device, &layoutInfo, null, out _setLayout), "vkCreateDescriptorSetLayout(bindless)");
        }
        else
        {
            var layoutInfo = new DescriptorSetLayoutCreateInfo
            {
                SType = StructureType.DescriptorSetLayoutCreateInfo,
                BindingCount = 3,
                PBindings = bindings
            };
            VulkanResult.EnsureSuccess(vk.CreateDescriptorSetLayout(device, &layoutInfo, null, out _setLayout), "vkCreateDescriptorSetLayout(bindless fallback)");
        }
    }

    private void WriteTextureSlot(int slot, ImageView view, Sampler sampler)
    {
        var imageInfo = new DescriptorImageInfo
        {
            Sampler = sampler,
            ImageView = view,
            ImageLayout = ImageLayout.ShaderReadOnlyOptimal
        };
        var write = new WriteDescriptorSet
        {
            SType = StructureType.WriteDescriptorSet,
            DstSet = _descriptorSet,
            DstBinding = 0,
            DstArrayElement = (uint)slot,
            DescriptorCount = 1,
            DescriptorType = DescriptorType.CombinedImageSampler,
            PImageInfo = &imageInfo
        };
        host.Vk.UpdateDescriptorSets(host.Device, 1, &write, 0, null);
    }
}
