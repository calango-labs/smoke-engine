using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using System.Numerics;
using System.Runtime.InteropServices;
using VkBuffer = Silk.NET.Vulkan.Buffer;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Compute-histogram automatic exposure adaptation (<c>exposure_histogram.comp</c>, <c>exposure_adapt.comp</c>)
/// and 32×32×32 GPU 3D LUT texture management (<see cref="ColorLut3DBuilder"/>) for final post-process grading.
/// </summary>
internal sealed unsafe class VulkanAutoExposureAndLut(IVulkanPassHost host)
{
    public const ulong HistogramBufferBytes = 256u * sizeof(uint);
    public const ulong ExposureBufferBytes = (ulong)(4 * sizeof(float));

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct HistogramConstants
    {
        public Vector4 Params;
        public uint ActiveWidth;
        public uint ActiveHeight;
        public uint MaxWidth;
        public uint MaxHeight;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct AdaptConstants
    {
        public Vector4 LogRangeTargetDelta;
        public Vector4 SpeedAndBounds;
    }

    private GpuBuffer _histogramBuffer;
    private GpuBuffer _exposureBuffer;
    private Vector4* _mappedExposure;

    private Image _lutImage;
    private DeviceMemory _lutMemory;
    private ImageView _lutView;
    private Sampler _lutSampler;
    private GpuBuffer _lutStaging;
    private byte[]? _lutScratch;
    private ColorGrade _uploadedGrade;
    private bool _hasUploadedGrade;

    private DescriptorSetLayout _histogramSetLayout;
    private DescriptorSetLayout _adaptSetLayout;
    private PipelineLayout _histogramPipelineLayout;
    private PipelineLayout _adaptPipelineLayout;
    private Pipeline _histogramPipeline;
    private Pipeline _adaptPipeline;
    private DescriptorPool _pool;
    private DescriptorSet _histogramSet;
    private DescriptorSet _adaptSet;

    public VkBuffer ExposureBufferHandle => _exposureBuffer.Handle;
    public ImageView LutView => _lutView;
    public Sampler LutSampler => _lutSampler;

    public void Create(PipelineCache pipelineCache, bool createAutoExposurePipelines = false)
    {
        if (_exposureBuffer.Handle.Handle == 0)
        {
            var vk = host.Vk;
            var device = host.Device;

            _exposureBuffer = new GpuBuffer { ExcludeFromMeshUsage = true };
            host.CreateBuffer(
                ExposureBufferBytes,
                BufferUsageFlags.StorageBufferBit,
                MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit,
                ref _exposureBuffer);
            void* mapped = null;
            VulkanResult.EnsureSuccess(vk.MapMemory(device, _exposureBuffer.Memory, 0, ExposureBufferBytes, 0, &mapped), "vkMapMemory(auto exposure)");
            _mappedExposure = (Vector4*)mapped;
            *_mappedExposure = new Vector4(1f, 0.18f, 1f, 0f);

            CreateLutResources(vk, device);
        }

        if (createAutoExposurePipelines)
            EnsureAutoExposurePipelines(pipelineCache);
    }

    public void EnsureAutoExposurePipelines(PipelineCache pipelineCache, ImageView hdrColorView = default, Sampler nearestSampler = default)
    {
        if (_histogramPipeline.Handle != 0)
            return;

        var vk = host.Vk;
        var device = host.Device;

        _histogramBuffer = new GpuBuffer { ExcludeFromMeshUsage = true };
        host.CreateBuffer(
            HistogramBufferBytes,
            BufferUsageFlags.StorageBufferBit,
            MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit,
            ref _histogramBuffer);
        var zeros = new byte[HistogramBufferBytes];
        host.WriteHostBuffer(_histogramBuffer.Memory, zeros);

        CreateComputePipelines(vk, device, pipelineCache);
        CreateDescriptorSets(vk, device);
        if (hdrColorView.Handle != 0 && nearestSampler.Handle != 0)
            UpdateHdrColorDescriptor(hdrColorView, nearestSampler);
    }

    public void UpdateHdrColorDescriptor(ImageView hdrColorView, Sampler nearestSampler)
    {
        if (_histogramSet.Handle == 0 || hdrColorView.Handle == 0)
            return;

        var imageInfo = new DescriptorImageInfo
        {
            Sampler = nearestSampler,
            ImageView = hdrColorView,
            ImageLayout = ImageLayout.ShaderReadOnlyOptimal
        };
        var write = new WriteDescriptorSet
        {
            SType = StructureType.WriteDescriptorSet,
            DstSet = _histogramSet,
            DstBinding = 0,
            DescriptorCount = 1,
            DescriptorType = DescriptorType.CombinedImageSampler,
            PImageInfo = &imageInfo
        };
        host.Vk.UpdateDescriptorSets(host.Device, 1, &write, 0, null);
    }

    public void EnsureLutUploaded(CommandBuffer cmd, in ColorGrade grade)
    {
        if (_lutImage.Handle == 0 || (_hasUploadedGrade && grade == _uploadedGrade))
            return;

        host.WaitAllInFlightFences("lut3d upload");
        var scratch = _lutScratch ??= new byte[ColorLut3DBuilder.ByteLength];
        ColorLut3DBuilder.FillFromColorGrade(in grade, scratch);
        host.WriteHostBuffer(_lutStaging.Memory, scratch);
        RecordLutCopy(host.Vk, cmd);
        _uploadedGrade = grade;
        _hasUploadedGrade = true;
    }

    public void RecordAutoExposure(
        CommandBuffer cmd,
        Extent2D activeExtent,
        Extent2D maxExtent,
        in AutoExposureSettings settings,
        float deltaTimeSeconds)
    {
        if (_histogramPipeline.Handle == 0 || _adaptPipeline.Handle == 0 || activeExtent.Width == 0 || activeExtent.Height == 0)
            return;

        var vk = host.Vk;
        var logRange = MathF.Max(settings.MaxLog2Luminance - settings.MinLog2Luminance, 1e-4f);

        var histConst = new HistogramConstants
        {
            Params = new Vector4(
                (float)activeExtent.Width / Math.Max(maxExtent.Width, 1u),
                (float)activeExtent.Height / Math.Max(maxExtent.Height, 1u),
                settings.MinLog2Luminance,
                1f / logRange),
            ActiveWidth = activeExtent.Width,
            ActiveHeight = activeExtent.Height,
            MaxWidth = maxExtent.Width,
            MaxHeight = maxExtent.Height
        };
        vk.CmdBindPipeline(cmd, PipelineBindPoint.Compute, _histogramPipeline);
        var histSet = _histogramSet;
        vk.CmdBindDescriptorSets(cmd, PipelineBindPoint.Compute, _histogramPipelineLayout, 0, 1, &histSet, 0, null);
        vk.CmdPushConstants(cmd, _histogramPipelineLayout, ShaderStageFlags.ComputeBit, 0, (uint)sizeof(HistogramConstants), &histConst);
        vk.CmdDispatch(cmd, (activeExtent.Width + 15u) / 16u, (activeExtent.Height + 15u) / 16u, 1u);

        var histBarrier = new BufferMemoryBarrier2
        {
            SType = StructureType.BufferMemoryBarrier2,
            SrcStageMask = PipelineStageFlags2.ComputeShaderBit,
            SrcAccessMask = AccessFlags2.ShaderWriteBit | AccessFlags2.ShaderReadBit,
            DstStageMask = PipelineStageFlags2.ComputeShaderBit,
            DstAccessMask = AccessFlags2.ShaderReadBit | AccessFlags2.ShaderWriteBit,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Buffer = _histogramBuffer.Handle,
            Offset = 0,
            Size = HistogramBufferBytes
        };
        var histDep = new DependencyInfo
        {
            SType = StructureType.DependencyInfo,
            BufferMemoryBarrierCount = 1,
            PBufferMemoryBarriers = &histBarrier
        };
        vk.CmdPipelineBarrier2(cmd, &histDep);

        var adaptConst = new AdaptConstants
        {
            LogRangeTargetDelta = new Vector4(settings.MinLog2Luminance, logRange, settings.TargetKeyValue, deltaTimeSeconds),
            SpeedAndBounds = new Vector4(settings.AdaptationSpeedUp, settings.AdaptationSpeedDown, settings.MinExposure, settings.MaxExposure)
        };
        vk.CmdBindPipeline(cmd, PipelineBindPoint.Compute, _adaptPipeline);
        var adaptSet = _adaptSet;
        vk.CmdBindDescriptorSets(cmd, PipelineBindPoint.Compute, _adaptPipelineLayout, 0, 1, &adaptSet, 0, null);
        vk.CmdPushConstants(cmd, _adaptPipelineLayout, ShaderStageFlags.ComputeBit, 0, (uint)sizeof(AdaptConstants), &adaptConst);
        vk.CmdDispatch(cmd, 1u, 1u, 1u);

        var postBarriers = stackalloc BufferMemoryBarrier2[2]
        {
            new BufferMemoryBarrier2
            {
                SType = StructureType.BufferMemoryBarrier2,
                SrcStageMask = PipelineStageFlags2.ComputeShaderBit,
                SrcAccessMask = AccessFlags2.ShaderWriteBit,
                DstStageMask = PipelineStageFlags2.FragmentShaderBit | PipelineStageFlags2.ComputeShaderBit,
                DstAccessMask = AccessFlags2.ShaderReadBit,
                SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                Buffer = _exposureBuffer.Handle,
                Offset = 0,
                Size = ExposureBufferBytes
            },
            new BufferMemoryBarrier2
            {
                SType = StructureType.BufferMemoryBarrier2,
                SrcStageMask = PipelineStageFlags2.ComputeShaderBit,
                SrcAccessMask = AccessFlags2.ShaderWriteBit,
                DstStageMask = PipelineStageFlags2.FragmentShaderBit | PipelineStageFlags2.ComputeShaderBit,
                DstAccessMask = AccessFlags2.ShaderReadBit | AccessFlags2.ShaderWriteBit,
                SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                Buffer = _histogramBuffer.Handle,
                Offset = 0,
                Size = HistogramBufferBytes
            }
        };
        var postDep = new DependencyInfo
        {
            SType = StructureType.DependencyInfo,
            BufferMemoryBarrierCount = 2,
            PBufferMemoryBarriers = postBarriers
        };
        vk.CmdPipelineBarrier2(cmd, &postDep);
    }

    public Vector4 ReadLastExposure()
    {
        if (_mappedExposure is null)
            return new Vector4(1f, 0.18f, 1f, 0f);
        VulkanResult.EnsureSuccess(host.Vk.QueueWaitIdle(host.GraphicsQueue), "vkQueueWaitIdle(auto exposure read)");
        return *_mappedExposure;
    }

    public void ResetExposure()
    {
        if (_mappedExposure is null)
            return;
        VulkanResult.EnsureSuccess(host.Vk.QueueWaitIdle(host.GraphicsQueue), "vkQueueWaitIdle(auto exposure reset)");
        *_mappedExposure = new Vector4(1f, 0.18f, 1f, 0f);
    }

    public void Destroy()
    {
        var vk = host.Vk;
        var device = host.Device;
        if (_pool.Handle != 0) vk.DestroyDescriptorPool(device, _pool, null);
        if (_adaptPipeline.Handle != 0) vk.DestroyPipeline(device, _adaptPipeline, null);
        if (_histogramPipeline.Handle != 0) vk.DestroyPipeline(device, _histogramPipeline, null);
        if (_adaptPipelineLayout.Handle != 0) vk.DestroyPipelineLayout(device, _adaptPipelineLayout, null);
        if (_histogramPipelineLayout.Handle != 0) vk.DestroyPipelineLayout(device, _histogramPipelineLayout, null);
        if (_adaptSetLayout.Handle != 0) vk.DestroyDescriptorSetLayout(device, _adaptSetLayout, null);
        if (_histogramSetLayout.Handle != 0) vk.DestroyDescriptorSetLayout(device, _histogramSetLayout, null);
        _pool = default;
        _histogramSet = default;
        _adaptSet = default;
        _adaptPipeline = default;
        _histogramPipeline = default;
        _adaptPipelineLayout = default;
        _histogramPipelineLayout = default;
        _adaptSetLayout = default;
        _histogramSetLayout = default;

        if (_lutSampler.Handle != 0) vk.DestroySampler(device, _lutSampler, null);
        if (_lutView.Handle != 0) vk.DestroyImageView(device, _lutView, null);
        if (_lutImage.Handle != 0) vk.DestroyImage(device, _lutImage, null);
        if (_lutMemory.Handle != 0) vk.FreeMemory(device, _lutMemory, null);
        _lutSampler = default;
        _lutView = default;
        _lutImage = default;
        _lutMemory = default;
        _hasUploadedGrade = false;

        host.DestroyBuffer(in _lutStaging);
        _lutStaging = default;

        if (_mappedExposure is not null && _exposureBuffer.Memory.Handle != 0)
            vk.UnmapMemory(device, _exposureBuffer.Memory);
        _mappedExposure = null;
        host.DestroyBuffer(in _exposureBuffer);
        _exposureBuffer = default;

        host.DestroyBuffer(in _histogramBuffer);
        _histogramBuffer = default;
    }

    private void CreateLutResources(Vk vk, Device device)
    {
        var imageInfo = new ImageCreateInfo
        {
            SType = StructureType.ImageCreateInfo,
            ImageType = ImageType.Type3D,
            Format = Format.R8G8B8A8Unorm,
            Extent = new Extent3D(ColorLut3DBuilder.LutSize, ColorLut3DBuilder.LutSize, ColorLut3DBuilder.LutSize),
            MipLevels = 1,
            ArrayLayers = 1,
            Samples = SampleCountFlags.Count1Bit,
            Tiling = ImageTiling.Optimal,
            Usage = ImageUsageFlags.SampledBit | ImageUsageFlags.TransferDstBit,
            SharingMode = SharingMode.Exclusive,
            InitialLayout = ImageLayout.Undefined
        };
        VulkanResult.EnsureSuccess(vk.CreateImage(device, &imageInfo, null, out _lutImage), "vkCreateImage(lut3d)");
        vk.GetImageMemoryRequirements(device, _lutImage, out var req);
        var allocInfo = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = req.Size,
            MemoryTypeIndex = host.FindMemoryType(req.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit)
        };
        VulkanResult.EnsureSuccess(vk.AllocateMemory(device, &allocInfo, null, out _lutMemory), "vkAllocateMemory(lut3d)");
        VulkanResult.EnsureSuccess(vk.BindImageMemory(device, _lutImage, _lutMemory, 0), "vkBindImageMemory(lut3d)");

        var viewInfo = new ImageViewCreateInfo
        {
            SType = StructureType.ImageViewCreateInfo,
            Image = _lutImage,
            ViewType = ImageViewType.Type3D,
            Format = Format.R8G8B8A8Unorm,
            SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1)
        };
        VulkanResult.EnsureSuccess(vk.CreateImageView(device, &viewInfo, null, out _lutView), "vkCreateImageView(lut3d)");

        var samplerInfo = new SamplerCreateInfo
        {
            SType = StructureType.SamplerCreateInfo,
            MagFilter = Filter.Linear,
            MinFilter = Filter.Linear,
            MipmapMode = SamplerMipmapMode.Nearest,
            AddressModeU = SamplerAddressMode.ClampToEdge,
            AddressModeV = SamplerAddressMode.ClampToEdge,
            AddressModeW = SamplerAddressMode.ClampToEdge,
            MinLod = 0f,
            MaxLod = 1f
        };
        VulkanResult.EnsureSuccess(vk.CreateSampler(device, &samplerInfo, null, out _lutSampler), "vkCreateSampler(lut3d)");

        _lutStaging = new GpuBuffer { ExcludeFromMeshUsage = true };
        host.CreateBuffer(
            ColorLut3DBuilder.ByteLength,
            BufferUsageFlags.TransferSrcBit,
            MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit,
            ref _lutStaging);

        var scratch = _lutScratch ??= new byte[ColorLut3DBuilder.ByteLength];
        ColorLut3DBuilder.FillFromColorGrade(ColorGrade.None, scratch);
        host.WriteHostBuffer(_lutStaging.Memory, scratch);
        UploadInitialLut(vk, device);
        _uploadedGrade = ColorGrade.None;
        _hasUploadedGrade = true;
    }

    private void UploadInitialLut(Vk vk, Device device)
    {
        var allocInfo = new CommandBufferAllocateInfo
        {
            SType = StructureType.CommandBufferAllocateInfo,
            CommandPool = host.CommandPool,
            Level = CommandBufferLevel.Primary,
            CommandBufferCount = 1
        };
        VulkanResult.EnsureSuccess(vk.AllocateCommandBuffers(device, &allocInfo, out var cmd), "vkAllocateCommandBuffers(lut3d)");
        try
        {
            var beginInfo = new CommandBufferBeginInfo
            {
                SType = StructureType.CommandBufferBeginInfo,
                Flags = CommandBufferUsageFlags.OneTimeSubmitBit
            };
            VulkanResult.EnsureSuccess(vk.BeginCommandBuffer(cmd, &beginInfo), "vkBeginCommandBuffer(lut3d)");
            RecordLutCopy(vk, cmd, initialUndefinedLayout: true);
            VulkanResult.EnsureSuccess(vk.EndCommandBuffer(cmd), "vkEndCommandBuffer(lut3d)");
            var submitInfo = new SubmitInfo { SType = StructureType.SubmitInfo, CommandBufferCount = 1, PCommandBuffers = &cmd };
            VulkanResult.EnsureSuccess(vk.QueueSubmit(host.GraphicsQueue, 1, &submitInfo, default), "vkQueueSubmit(lut3d)");
            VulkanResult.EnsureSuccess(vk.QueueWaitIdle(host.GraphicsQueue), "vkQueueWaitIdle(lut3d)");
        }
        finally
        {
            vk.FreeCommandBuffers(device, host.CommandPool, 1, &cmd);
        }
    }

    private void RecordLutCopy(Vk vk, CommandBuffer cmd, bool initialUndefinedLayout = false)
    {
        VulkanDynamicRendering.TransitionImageLayout2(
            vk, cmd, _lutImage, ImageAspectFlags.ColorBit,
            initialUndefinedLayout ? ImageLayout.Undefined : ImageLayout.ShaderReadOnlyOptimal,
            ImageLayout.TransferDstOptimal,
            initialUndefinedLayout ? PipelineStageFlags2.TopOfPipeBit : PipelineStageFlags2.FragmentShaderBit,
            PipelineStageFlags2.TransferBit,
            initialUndefinedLayout ? AccessFlags2.None : AccessFlags2.ShaderReadBit,
            AccessFlags2.TransferWriteBit);

        var region = new BufferImageCopy
        {
            BufferOffset = 0,
            BufferRowLength = 0,
            BufferImageHeight = 0,
            ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            ImageOffset = default,
            ImageExtent = new Extent3D(ColorLut3DBuilder.LutSize, ColorLut3DBuilder.LutSize, ColorLut3DBuilder.LutSize)
        };
        vk.CmdCopyBufferToImage(cmd, _lutStaging.Handle, _lutImage, ImageLayout.TransferDstOptimal, 1, &region);

        VulkanDynamicRendering.TransitionImageLayout2(
            vk, cmd, _lutImage, ImageAspectFlags.ColorBit,
            ImageLayout.TransferDstOptimal,
            ImageLayout.ShaderReadOnlyOptimal,
            PipelineStageFlags2.TransferBit,
            PipelineStageFlags2.FragmentShaderBit,
            AccessFlags2.TransferWriteBit,
            AccessFlags2.ShaderReadBit);
    }

    private void CreateComputePipelines(Vk vk, Device device, PipelineCache pipelineCache)
    {
        var histBindings = stackalloc DescriptorSetLayoutBinding[2]
        {
            new DescriptorSetLayoutBinding { Binding = 0, DescriptorType = DescriptorType.CombinedImageSampler, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new DescriptorSetLayoutBinding { Binding = 1, DescriptorType = DescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit }
        };
        var histSetInfo = new DescriptorSetLayoutCreateInfo
        {
            SType = StructureType.DescriptorSetLayoutCreateInfo,
            BindingCount = 2,
            PBindings = histBindings
        };
        VulkanResult.EnsureSuccess(vk.CreateDescriptorSetLayout(device, &histSetInfo, null, out _histogramSetLayout), "vkCreateDescriptorSetLayout(exposure hist)");

        var adaptBindings = stackalloc DescriptorSetLayoutBinding[2]
        {
            new DescriptorSetLayoutBinding { Binding = 0, DescriptorType = DescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new DescriptorSetLayoutBinding { Binding = 1, DescriptorType = DescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit }
        };
        var adaptSetInfo = new DescriptorSetLayoutCreateInfo
        {
            SType = StructureType.DescriptorSetLayoutCreateInfo,
            BindingCount = 2,
            PBindings = adaptBindings
        };
        VulkanResult.EnsureSuccess(vk.CreateDescriptorSetLayout(device, &adaptSetInfo, null, out _adaptSetLayout), "vkCreateDescriptorSetLayout(exposure adapt)");

        _histogramPipelineLayout = CreateComputePipelineLayout(vk, device, _histogramSetLayout, (uint)sizeof(HistogramConstants), "exposure hist");
        _adaptPipelineLayout = CreateComputePipelineLayout(vk, device, _adaptSetLayout, (uint)sizeof(AdaptConstants), "exposure adapt");

        _histogramPipeline = VulkanPostProcessHelpers.CreateComputePipeline(host, _histogramPipelineLayout,
            "Smoke.Graphics.Vulkan.Shaders.exposure_histogram.comp.spv", "exposure hist");
        _adaptPipeline = VulkanPostProcessHelpers.CreateComputePipeline(host, _adaptPipelineLayout,
            "Smoke.Graphics.Vulkan.Shaders.exposure_adapt.comp.spv", "exposure adapt");
    }

    private static PipelineLayout CreateComputePipelineLayout(Vk vk, Device device, DescriptorSetLayout setLayout, uint pushBytes, string name)
    {
        var push = new PushConstantRange { StageFlags = ShaderStageFlags.ComputeBit, Offset = 0, Size = pushBytes };
        var layoutInfo = new PipelineLayoutCreateInfo
        {
            SType = StructureType.PipelineLayoutCreateInfo,
            SetLayoutCount = 1,
            PSetLayouts = &setLayout,
            PushConstantRangeCount = 1,
            PPushConstantRanges = &push
        };
        VulkanResult.EnsureSuccess(vk.CreatePipelineLayout(device, &layoutInfo, null, out var layout), $"vkCreatePipelineLayout({name})");
        return layout;
    }

    private void CreateDescriptorSets(Vk vk, Device device)
    {
        var poolSizes = stackalloc DescriptorPoolSize[2]
        {
            new DescriptorPoolSize { Type = DescriptorType.CombinedImageSampler, DescriptorCount = 1 },
            new DescriptorPoolSize { Type = DescriptorType.StorageBuffer, DescriptorCount = 3 }
        };
        var poolInfo = new DescriptorPoolCreateInfo
        {
            SType = StructureType.DescriptorPoolCreateInfo,
            MaxSets = 2,
            PoolSizeCount = 2,
            PPoolSizes = poolSizes
        };
        VulkanResult.EnsureSuccess(vk.CreateDescriptorPool(device, &poolInfo, null, out _pool), "vkCreateDescriptorPool(auto exposure)");

        var layouts = stackalloc DescriptorSetLayout[2] { _histogramSetLayout, _adaptSetLayout };
        var sets = stackalloc DescriptorSet[2];
        var allocInfo = new DescriptorSetAllocateInfo
        {
            SType = StructureType.DescriptorSetAllocateInfo,
            DescriptorPool = _pool,
            DescriptorSetCount = 2,
            PSetLayouts = layouts
        };
        VulkanResult.EnsureSuccess(vk.AllocateDescriptorSets(device, &allocInfo, sets), "vkAllocateDescriptorSets(auto exposure)");
        _histogramSet = sets[0];
        _adaptSet = sets[1];

        var histBufInfo = new DescriptorBufferInfo { Buffer = _histogramBuffer.Handle, Offset = 0, Range = HistogramBufferBytes };
        var expBufInfo = new DescriptorBufferInfo { Buffer = _exposureBuffer.Handle, Offset = 0, Range = ExposureBufferBytes };

        var writes = stackalloc WriteDescriptorSet[3]
        {
            new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _histogramSet,
                DstBinding = 1,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.StorageBuffer,
                PBufferInfo = &histBufInfo
            },
            new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _adaptSet,
                DstBinding = 0,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.StorageBuffer,
                PBufferInfo = &histBufInfo
            },
            new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _adaptSet,
                DstBinding = 1,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.StorageBuffer,
                PBufferInfo = &expBufInfo
            }
        };
        vk.UpdateDescriptorSets(device, 3, writes, 0, null);
    }
}
