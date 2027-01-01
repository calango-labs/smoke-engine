using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Smoke.Graphics.Vulkan;

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct GpuReflectionProbe
{
    public Vector4 PositionRadius; // xyz = scene pos, w = 0
    public Vector4 BoxMinBlend;    // xyz = scene box min, w = blend distance in scene units
    public Vector4 BoxMaxIntensity;// xyz = scene box max, w = intensity
    public Vector4 TintUnused;     // rgb = tint, w = 1
}

[InlineArray(ReflectionProbe.MaxProbes)]
internal struct GpuReflectionProbeArray
{
    private GpuReflectionProbe _first;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct ReflectionProbeSsbo
{
    public uint Count;
    public uint Reserved0;
    public uint Reserved1;
    public uint Reserved2;
    public GpuReflectionProbeArray Probes;
}

/// <summary>
/// Owns GPU IBL assets and local probe storage: the 256×256 FP16 BRDF integration LUT,
/// a 5-mip 64×64 FP16 prefiltered sky cubemap, and the mapped <see cref="ReflectionProbeSsbo"/> buffer ring.
/// </summary>
internal sealed unsafe class VulkanIblResources(IVulkanPassHost host, int maxFramesInFlight)
{
    private Image _brdfLutImage;
    private DeviceMemory _brdfLutMemory;
    private ImageView _brdfLutView;
    private Sampler _brdfLutSampler;

    private Image _skyCubeImage;
    private DeviceMemory _skyCubeMemory;
    private ImageView _skyCubeView;
    private Sampler _skyCubeSampler;

    private GpuBuffer _skyCubeStagingBuffer = new() { ExcludeFromMeshUsage = true };
    private void* _skyCubeStagingMapped;
    private ulong _skyCubeByteSize;
    private readonly Half[] _skyCubeHalfScratch = new Half[PrefilteredSkyCubemapBuilder.TotalHalfCount];

    private bool _hasBakedSky;
    private bool _pendingSkyCopy;
    private int _pendingSkyCopySlot = -1;
    private Vector3 _bakedHorizon;
    private Vector3 _bakedZenith;
    private Vector3 _bakedSkyAmbient;
    private Vector3 _bakedGroundAmbient;
    private Vector3 _bakedSunDir;
    private Vector3 _bakedSunColor;

    public ImageView BrdfLutView => _brdfLutView;
    public Sampler BrdfLutSampler => _brdfLutSampler;
    public ImageView SkyCubeView => _skyCubeView;
    public Sampler SkyCubeSampler => _skyCubeSampler;
    public VulkanMappedBufferRing<ReflectionProbeSsbo> ProbeRing { get; } =
        new(host, maxFramesInFlight, BufferUsageFlags.StorageBufferBit, "reflection probes");

    public void Create()
    {
        CreateBrdfLut();
        CreateSkyCubemap();
        for (var slot = 0; slot < maxFramesInFlight; slot++)
        {
            var ptr = ProbeRing.AcquireMappedPointer(slot, 1, out _);
            ptr->Count = 0;
            new Span<GpuReflectionProbe>(&ptr->Probes, ReflectionProbe.MaxProbes).Clear();
        }
    }

    /// <summary>
    /// Updates the prefiltered sky cubemap staging buffer when atmospheric colors or sun direction shift noticeably.
    /// Call <see cref="RecordPendingSkyCopy"/> inside the active command buffer before the scene render pass.
    /// </summary>
    public void PrepareSkyCubemap(
        int frameSlot,
        Vector3 horizonColor,
        Vector3 zenithColor,
        Vector3 skyAmbient,
        Vector3 groundAmbient,
        Vector3 sunDirection,
        Vector3 sunColor)
    {
        if (_hasBakedSky &&
            Vector3.DistanceSquared(horizonColor, _bakedHorizon) < 4e-4f &&
            Vector3.DistanceSquared(zenithColor, _bakedZenith) < 4e-4f &&
            Vector3.DistanceSquared(skyAmbient, _bakedSkyAmbient) < 4e-4f &&
            Vector3.DistanceSquared(groundAmbient, _bakedGroundAmbient) < 4e-4f &&
            Vector3.DistanceSquared(sunDirection, _bakedSunDir) < 4e-4f &&
            Vector3.DistanceSquared(sunColor, _bakedSunColor) < 4e-4f)
        {
            return;
        }

        _bakedHorizon = horizonColor;
        _bakedZenith = zenithColor;
        _bakedSkyAmbient = skyAmbient;
        _bakedGroundAmbient = groundAmbient;
        _bakedSunDir = sunDirection;
        _bakedSunColor = sunColor;
        _hasBakedSky = true;

        PrefilteredSkyCubemapBuilder.BuildR16G16B16A16Sfloat(
            _skyCubeHalfScratch,
            horizonColor,
            zenithColor,
            skyAmbient,
            groundAmbient,
            sunDirection,
            sunColor);

        var bytes = _skyCubeByteSize;
        var slotOffset = (ulong)frameSlot * bytes;
        fixed (Half* src = _skyCubeHalfScratch)
            System.Buffer.MemoryCopy(src, (byte*)_skyCubeStagingMapped + slotOffset, bytes, bytes);
        _pendingSkyCopySlot = frameSlot;
        _pendingSkyCopy = true;
    }

    public void RecordPendingSkyCopy(CommandBuffer commandBuffer)
    {
        if (!_pendingSkyCopy || _pendingSkyCopySlot < 0)
            return;
        var slot = _pendingSkyCopySlot;
        _pendingSkyCopy = false;
        _pendingSkyCopySlot = -1;

        var vk = host.Vk;
        VulkanDynamicRendering.TransitionImageLayout2(
            vk, commandBuffer, _skyCubeImage, ImageAspectFlags.ColorBit,
            ImageLayout.ShaderReadOnlyOptimal, ImageLayout.TransferDstOptimal,
            PipelineStageFlags2.FragmentShaderBit, PipelineStageFlags2.TransferBit,
            AccessFlags2.ShaderReadBit, AccessFlags2.TransferWriteBit,
            baseMipLevel: 0, levelCount: PrefilteredSkyCubemapBuilder.MipLevels,
            baseArrayLayer: 0, layerCount: 6);

        CopyAllCubemapMips(vk, commandBuffer, _skyCubeStagingBuffer.Handle, _skyCubeImage, (ulong)slot * _skyCubeByteSize);

        VulkanDynamicRendering.TransitionImageLayout2(
            vk, commandBuffer, _skyCubeImage, ImageAspectFlags.ColorBit,
            ImageLayout.TransferDstOptimal, ImageLayout.ShaderReadOnlyOptimal,
            PipelineStageFlags2.TransferBit, PipelineStageFlags2.FragmentShaderBit,
            AccessFlags2.TransferWriteBit, AccessFlags2.ShaderReadBit,
            baseMipLevel: 0, levelCount: PrefilteredSkyCubemapBuilder.MipLevels,
            baseArrayLayer: 0, layerCount: 6);
    }

    public void Destroy()
    {
        var vk = host.Vk;
        var device = host.Device;
        ProbeRing.DestroyAll();

        if (_skyCubeStagingBuffer.Handle.Handle != 0)
        {
            if (_skyCubeStagingMapped != null)
            {
                vk.UnmapMemory(device, _skyCubeStagingBuffer.Memory);
                _skyCubeStagingMapped = null;
            }
            host.DestroyBuffer(in _skyCubeStagingBuffer);
            _skyCubeStagingBuffer = default;
        }

        if (_skyCubeSampler.Handle != 0) vk.DestroySampler(device, _skyCubeSampler, null);
        if (_skyCubeView.Handle != 0) vk.DestroyImageView(device, _skyCubeView, null);
        if (_skyCubeImage.Handle != 0) vk.DestroyImage(device, _skyCubeImage, null);
        if (_skyCubeMemory.Handle != 0) vk.FreeMemory(device, _skyCubeMemory, null);

        if (_brdfLutSampler.Handle != 0) vk.DestroySampler(device, _brdfLutSampler, null);
        if (_brdfLutView.Handle != 0) vk.DestroyImageView(device, _brdfLutView, null);
        if (_brdfLutImage.Handle != 0) vk.DestroyImage(device, _brdfLutImage, null);
        if (_brdfLutMemory.Handle != 0) vk.FreeMemory(device, _brdfLutMemory, null);

        _skyCubeSampler = default;
        _skyCubeView = default;
        _skyCubeImage = default;
        _skyCubeMemory = default;
        _brdfLutSampler = default;
        _brdfLutView = default;
        _brdfLutImage = default;
        _brdfLutMemory = default;
        _hasBakedSky = false;
        _pendingSkyCopy = false;
        _pendingSkyCopySlot = -1;
        _skyCubeByteSize = 0;
    }

    private void CreateBrdfLut()
    {
        var vk = host.Vk;
        var device = host.Device;
        const int res = BrdfLutBuilder.DefaultResolution;

        var imageInfo = new ImageCreateInfo
        {
            SType = StructureType.ImageCreateInfo,
            ImageType = ImageType.Type2D,
            Format = Format.R16G16Sfloat,
            Extent = new Extent3D(res, res, 1),
            MipLevels = 1,
            ArrayLayers = 1,
            Samples = SampleCountFlags.Count1Bit,
            Tiling = ImageTiling.Optimal,
            Usage = ImageUsageFlags.TransferDstBit | ImageUsageFlags.SampledBit,
            SharingMode = SharingMode.Exclusive,
            InitialLayout = ImageLayout.Undefined
        };
        VulkanResult.EnsureSuccess(vk.CreateImage(device, &imageInfo, null, out _brdfLutImage), "vkCreateImage(brdf lut)");
        MemoryRequirements req = default;
        vk.GetImageMemoryRequirements(device, _brdfLutImage, &req);
        var memAlloc = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = req.Size,
            MemoryTypeIndex = host.FindMemoryType(req.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit)
        };
        VulkanResult.EnsureSuccess(vk.AllocateMemory(device, &memAlloc, null, out _brdfLutMemory), "vkAllocateMemory(brdf lut)");
        VulkanResult.EnsureSuccess(vk.BindImageMemory(device, _brdfLutImage, _brdfLutMemory, 0), "vkBindImageMemory(brdf lut)");

        var viewInfo = new ImageViewCreateInfo
        {
            SType = StructureType.ImageViewCreateInfo,
            Image = _brdfLutImage,
            ViewType = ImageViewType.Type2D,
            Format = Format.R16G16Sfloat,
            SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1)
        };
        VulkanResult.EnsureSuccess(vk.CreateImageView(device, &viewInfo, null, out _brdfLutView), "vkCreateImageView(brdf lut)");

        var samplerInfo = new SamplerCreateInfo
        {
            SType = StructureType.SamplerCreateInfo,
            MagFilter = Filter.Linear,
            MinFilter = Filter.Linear,
            MipmapMode = SamplerMipmapMode.Nearest,
            AddressModeU = SamplerAddressMode.ClampToEdge,
            AddressModeV = SamplerAddressMode.ClampToEdge,
            AddressModeW = SamplerAddressMode.ClampToEdge,
            MinLod = 0,
            MaxLod = 0
        };
        VulkanResult.EnsureSuccess(vk.CreateSampler(device, &samplerInfo, null, out _brdfLutSampler), "vkCreateSampler(brdf lut)");

        var halfs = new Half[res * res * 2];
        BrdfLutBuilder.GenerateR16G16Sfloat(halfs, res);
        var byteSize = (ulong)(halfs.Length * sizeof(Half));
        var staging = new GpuBuffer { ExcludeFromMeshUsage = true };
        host.CreateBuffer(byteSize, BufferUsageFlags.TransferSrcBit,
            MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit, ref staging);
        try
        {
            void* mapped = null;
            VulkanResult.EnsureSuccess(vk.MapMemory(device, staging.Memory, 0, byteSize, 0, &mapped), "vkMapMemory(brdf lut)");
            fixed (Half* src = halfs)
                System.Buffer.MemoryCopy(src, mapped, byteSize, byteSize);
            vk.UnmapMemory(device, staging.Memory);

            ExecuteOneTimeTransfer(cmd =>
            {
                VulkanDynamicRendering.TransitionImageLayout2(
                    vk, cmd, _brdfLutImage, ImageAspectFlags.ColorBit,
                    ImageLayout.Undefined, ImageLayout.TransferDstOptimal,
                    PipelineStageFlags2.TopOfPipeBit, PipelineStageFlags2.TransferBit,
                    AccessFlags2.None, AccessFlags2.TransferWriteBit);

                var region = new BufferImageCopy
                {
                    ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                    ImageExtent = new Extent3D(res, res, 1)
                };
                vk.CmdCopyBufferToImage(cmd, staging.Handle, _brdfLutImage, ImageLayout.TransferDstOptimal, 1, &region);

                VulkanDynamicRendering.TransitionImageLayout2(
                    vk, cmd, _brdfLutImage, ImageAspectFlags.ColorBit,
                    ImageLayout.TransferDstOptimal, ImageLayout.ShaderReadOnlyOptimal,
                    PipelineStageFlags2.TransferBit, PipelineStageFlags2.FragmentShaderBit,
                    AccessFlags2.TransferWriteBit, AccessFlags2.ShaderReadBit);
            }, "brdf lut");
        }
        finally
        {
            host.DestroyBuffer(in staging);
        }
    }

    private void CreateSkyCubemap()
    {
        var vk = host.Vk;
        var device = host.Device;
        const uint res = PrefilteredSkyCubemapBuilder.BaseResolution;
        const uint mips = PrefilteredSkyCubemapBuilder.MipLevels;

        var imageInfo = new ImageCreateInfo
        {
            SType = StructureType.ImageCreateInfo,
            Flags = ImageCreateFlags.CreateCubeCompatibleBit,
            ImageType = ImageType.Type2D,
            Format = Format.R16G16B16A16Sfloat,
            Extent = new Extent3D(res, res, 1),
            MipLevels = mips,
            ArrayLayers = 6,
            Samples = SampleCountFlags.Count1Bit,
            Tiling = ImageTiling.Optimal,
            Usage = ImageUsageFlags.TransferDstBit | ImageUsageFlags.SampledBit,
            SharingMode = SharingMode.Exclusive,
            InitialLayout = ImageLayout.Undefined
        };
        VulkanResult.EnsureSuccess(vk.CreateImage(device, &imageInfo, null, out _skyCubeImage), "vkCreateImage(sky cubemap)");
        MemoryRequirements req = default;
        vk.GetImageMemoryRequirements(device, _skyCubeImage, &req);
        var memAlloc = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = req.Size,
            MemoryTypeIndex = host.FindMemoryType(req.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit)
        };
        VulkanResult.EnsureSuccess(vk.AllocateMemory(device, &memAlloc, null, out _skyCubeMemory), "vkAllocateMemory(sky cubemap)");
        VulkanResult.EnsureSuccess(vk.BindImageMemory(device, _skyCubeImage, _skyCubeMemory, 0), "vkBindImageMemory(sky cubemap)");

        var viewInfo = new ImageViewCreateInfo
        {
            SType = StructureType.ImageViewCreateInfo,
            Image = _skyCubeImage,
            ViewType = ImageViewType.TypeCube,
            Format = Format.R16G16B16A16Sfloat,
            SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, mips, 0, 6)
        };
        VulkanResult.EnsureSuccess(vk.CreateImageView(device, &viewInfo, null, out _skyCubeView), "vkCreateImageView(sky cubemap)");

        var samplerInfo = new SamplerCreateInfo
        {
            SType = StructureType.SamplerCreateInfo,
            MagFilter = Filter.Linear,
            MinFilter = Filter.Linear,
            MipmapMode = SamplerMipmapMode.Linear,
            AddressModeU = SamplerAddressMode.ClampToEdge,
            AddressModeV = SamplerAddressMode.ClampToEdge,
            AddressModeW = SamplerAddressMode.ClampToEdge,
            MinLod = 0,
            MaxLod = mips - 1f
        };
        VulkanResult.EnsureSuccess(vk.CreateSampler(device, &samplerInfo, null, out _skyCubeSampler), "vkCreateSampler(sky cubemap)");

        _skyCubeByteSize = (ulong)(_skyCubeHalfScratch.Length * sizeof(Half));
        var totalStagingBytes = _skyCubeByteSize * (ulong)maxFramesInFlight;
        host.CreateBuffer(totalStagingBytes, BufferUsageFlags.TransferSrcBit,
            MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit, ref _skyCubeStagingBuffer);
        void* mapped = null;
        VulkanResult.EnsureSuccess(vk.MapMemory(device, _skyCubeStagingBuffer.Memory, 0, totalStagingBytes, 0, &mapped), "vkMapMemory(sky cubemap staging)");
        _skyCubeStagingMapped = mapped;

        PrefilteredSkyCubemapBuilder.BuildR16G16B16A16Sfloat(
            _skyCubeHalfScratch,
            new Vector3(0.45f, 0.55f, 0.65f),
            new Vector3(0.18f, 0.35f, 0.65f),
            new Vector3(0.28f, 0.34f, 0.42f),
            new Vector3(0.12f, 0.11f, 0.10f),
            Vector3.Normalize(new Vector3(0.4f, 0.8f, 0.3f)),
            Vector3.One);
        fixed (Half* src = _skyCubeHalfScratch)
            System.Buffer.MemoryCopy(src, _skyCubeStagingMapped, _skyCubeByteSize, _skyCubeByteSize);

        ExecuteOneTimeTransfer(cmd =>
        {
            VulkanDynamicRendering.TransitionImageLayout2(
                vk, cmd, _skyCubeImage, ImageAspectFlags.ColorBit,
                ImageLayout.Undefined, ImageLayout.TransferDstOptimal,
                PipelineStageFlags2.TopOfPipeBit, PipelineStageFlags2.TransferBit,
                AccessFlags2.None, AccessFlags2.TransferWriteBit,
                baseMipLevel: 0, levelCount: mips,
                baseArrayLayer: 0, layerCount: 6);

            CopyAllCubemapMips(vk, cmd, _skyCubeStagingBuffer.Handle, _skyCubeImage, baseOffset: 0);

            VulkanDynamicRendering.TransitionImageLayout2(
                vk, cmd, _skyCubeImage, ImageAspectFlags.ColorBit,
                ImageLayout.TransferDstOptimal, ImageLayout.ShaderReadOnlyOptimal,
                PipelineStageFlags2.TransferBit, PipelineStageFlags2.FragmentShaderBit,
                AccessFlags2.TransferWriteBit, AccessFlags2.ShaderReadBit,
                baseMipLevel: 0, levelCount: mips,
                baseArrayLayer: 0, layerCount: 6);
        }, "sky cubemap");
    }

    private static void CopyAllCubemapMips(Vk vk, CommandBuffer commandBuffer, Silk.NET.Vulkan.Buffer stagingBuffer, Image dstImage, ulong baseOffset)
    {
        const int mipLevels = PrefilteredSkyCubemapBuilder.MipLevels;
        var regions = stackalloc BufferImageCopy[mipLevels];
        var offset = baseOffset;
        var size = PrefilteredSkyCubemapBuilder.BaseResolution;
        for (uint mip = 0; mip < mipLevels; mip++)
        {
            regions[mip] = new BufferImageCopy
            {
                BufferOffset = offset,
                ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, mip, 0, 6),
                ImageExtent = new Extent3D((uint)size, (uint)size, 1)
            };
            offset += (ulong)size * (ulong)size * 6UL * 8UL; // 4 Halfs = 8 bytes per texel
            size >>= 1;
        }
        vk.CmdCopyBufferToImage(commandBuffer, stagingBuffer, dstImage, ImageLayout.TransferDstOptimal, mipLevels, regions);
    }

    private void ExecuteOneTimeTransfer(Action<CommandBuffer> record, string debugName)
    {
        var vk = host.Vk;
        var device = host.Device;
        var commandPool = host.CommandPool;
        var graphicsQueue = host.GraphicsQueue;

        var allocateInfo = new CommandBufferAllocateInfo
        {
            SType = StructureType.CommandBufferAllocateInfo,
            CommandPool = commandPool,
            Level = CommandBufferLevel.Primary,
            CommandBufferCount = 1
        };
        VulkanResult.EnsureSuccess(vk.AllocateCommandBuffers(device, &allocateInfo, out var cmd), $"vkAllocateCommandBuffers({debugName})");
        try
        {
            var beginInfo = new CommandBufferBeginInfo
            {
                SType = StructureType.CommandBufferBeginInfo,
                Flags = CommandBufferUsageFlags.OneTimeSubmitBit
            };
            VulkanResult.EnsureSuccess(vk.BeginCommandBuffer(cmd, &beginInfo), $"vkBeginCommandBuffer({debugName})");
            record(cmd);
            VulkanResult.EnsureSuccess(vk.EndCommandBuffer(cmd), $"vkEndCommandBuffer({debugName})");
            var submitInfo = new SubmitInfo { SType = StructureType.SubmitInfo, CommandBufferCount = 1, PCommandBuffers = &cmd };
            VulkanResult.EnsureSuccess(vk.QueueSubmit(graphicsQueue, 1, &submitInfo, default), $"vkQueueSubmit({debugName})");
            VulkanResult.EnsureSuccess(vk.QueueWaitIdle(graphicsQueue), $"vkQueueWaitIdle({debugName})");
        }
        finally
        {
            vk.FreeCommandBuffers(device, commandPool, 1, &cmd);
        }
    }
}
