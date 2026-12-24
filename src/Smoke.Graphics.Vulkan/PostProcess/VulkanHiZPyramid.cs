using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// GPU hierarchical max-Z depth pyramid (R32_SFLOAT mip chain) built via compute from the scene depth buffer
/// for next-frame Hi-Z occlusion culling in <see cref="VulkanGpuDrivenCuller"/>.
/// </summary>
internal sealed unsafe class VulkanHiZPyramid(IVulkanPassHost host)
{
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct HiZConstants
    {
        public uint DstW;
        public uint DstH;
        public uint SrcW;
        public uint SrcH;
        public Vector4 Params;
    }

    private Image _image;
    private DeviceMemory _memory;
    private ImageView _fullView;
    private readonly ImageView[] _mipViews = new ImageView[HiZPyramidLayout.MaxMips];
    private Sampler _nearestSampler;
    private DescriptorSetLayout _setLayout;
    private PipelineLayout _pipelineLayout;
    private Pipeline _pipeline;
    private DescriptorPool _pool;
    private readonly DescriptorSet[] _passSets = new DescriptorSet[HiZPyramidLayout.MaxMips];

    public uint BaseWidth { get; private set; }
    public uint BaseHeight { get; private set; }
    public int MipCount { get; private set; }
    public bool HasValidHistory { get; private set; }
    public ImageView FullView => _fullView;
    public Sampler NearestSampler => _nearestSampler;

    public void CreatePipeline(PipelineCache pipelineCache, string? shaderOverrideDirectory = null)
    {
        var vk = host.Vk;
        var device = host.Device;

        var bindings = stackalloc DescriptorSetLayoutBinding[2]
        {
            new DescriptorSetLayoutBinding { Binding = 0, DescriptorType = DescriptorType.CombinedImageSampler, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new DescriptorSetLayoutBinding { Binding = 1, DescriptorType = DescriptorType.StorageImage, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit }
        };
        var setInfo = new DescriptorSetLayoutCreateInfo
        {
            SType = StructureType.DescriptorSetLayoutCreateInfo,
            BindingCount = 2,
            PBindings = bindings
        };
        VulkanResult.EnsureSuccess(vk.CreateDescriptorSetLayout(device, &setInfo, null, out _setLayout), "vkCreateDescriptorSetLayout(hiz)");

        var pushRange = new PushConstantRange { StageFlags = ShaderStageFlags.ComputeBit, Offset = 0, Size = (uint)sizeof(HiZConstants) };
        var setLayout = _setLayout;
        var pipeLayoutInfo = new PipelineLayoutCreateInfo
        {
            SType = StructureType.PipelineLayoutCreateInfo,
            SetLayoutCount = 1,
            PSetLayouts = &setLayout,
            PushConstantRangeCount = 1,
            PPushConstantRanges = &pushRange
        };
        VulkanResult.EnsureSuccess(vk.CreatePipelineLayout(device, &pipeLayoutInfo, null, out _pipelineLayout), "vkCreatePipelineLayout(hiz)");

        var samplerInfo = new SamplerCreateInfo
        {
            SType = StructureType.SamplerCreateInfo,
            MagFilter = Filter.Nearest,
            MinFilter = Filter.Nearest,
            MipmapMode = SamplerMipmapMode.Nearest,
            AddressModeU = SamplerAddressMode.ClampToEdge,
            AddressModeV = SamplerAddressMode.ClampToEdge,
            AddressModeW = SamplerAddressMode.ClampToEdge,
            MinLod = 0f,
            MaxLod = HiZPyramidLayout.MaxMips - 1f
        };
        VulkanResult.EnsureSuccess(vk.CreateSampler(device, &samplerInfo, null, out _nearestSampler), "vkCreateSampler(hiz)");

        var module = VulkanShaderLoader.CreateModule(vk, device, "Smoke.Graphics.Vulkan.Shaders.hiz_downsample.comp.spv", overrideDirectory: shaderOverrideDirectory);
        try
        {
            byte* entry = stackalloc byte[5] { (byte)'m', (byte)'a', (byte)'i', (byte)'n', 0 };
            var info = new ComputePipelineCreateInfo
            {
                SType = StructureType.ComputePipelineCreateInfo,
                Layout = _pipelineLayout,
                Stage = new PipelineShaderStageCreateInfo
                {
                    SType = StructureType.PipelineShaderStageCreateInfo,
                    Stage = ShaderStageFlags.ComputeBit,
                    Module = module,
                    PName = entry
                }
            };
            VulkanResult.EnsureSuccess(vk.CreateComputePipelines(device, pipelineCache, 1, &info, null, out _pipeline), "vkCreateComputePipelines(hiz)");
        }
        finally
        {
            vk.DestroyShaderModule(device, module, null);
        }
    }

    public void CreateTargets(Extent2D maxRenderExtent, ImageView sceneDepthSampledView)
    {
        DestroyTargets();
        HasValidHistory = false;

        HiZPyramidLayout.ComputeBaseDimensions(maxRenderExtent.Width, maxRenderExtent.Height, out var w, out var h, out var mips);
        BaseWidth = w;
        BaseHeight = h;
        MipCount = mips;

        VulkanPostProcessHelpers.CreateImage2D(
            host,
            new Extent2D(w, h),
            Format.R32Sfloat,
            (uint)mips,
            ImageUsageFlags.SampledBit | ImageUsageFlags.StorageBit,
            ImageAspectFlags.ColorBit,
            out _image,
            out _memory,
            out _fullView,
            "hiz pyramid",
            createDefaultView: true);

        var vk = host.Vk;
        var device = host.Device;
        for (var m = 0; m < mips; m++)
        {
            var viewInfo = new ImageViewCreateInfo
            {
                SType = StructureType.ImageViewCreateInfo,
                Image = _image,
                ViewType = ImageViewType.Type2D,
                Format = Format.R32Sfloat,
                SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, (uint)m, 1, 0, 1)
            };
            VulkanResult.EnsureSuccess(vk.CreateImageView(device, &viewInfo, null, out _mipViews[m]), "vkCreateImageView(hiz mip)");
        }

        var sizes = stackalloc DescriptorPoolSize[2]
        {
            new DescriptorPoolSize { Type = DescriptorType.CombinedImageSampler, DescriptorCount = (uint)mips },
            new DescriptorPoolSize { Type = DescriptorType.StorageImage, DescriptorCount = (uint)mips }
        };
        var poolInfo = new DescriptorPoolCreateInfo
        {
            SType = StructureType.DescriptorPoolCreateInfo,
            MaxSets = (uint)mips,
            PoolSizeCount = 2,
            PPoolSizes = sizes
        };
        VulkanResult.EnsureSuccess(vk.CreateDescriptorPool(device, &poolInfo, null, out _pool), "vkCreateDescriptorPool(hiz)");

        var layout = _setLayout;
        var writes = stackalloc WriteDescriptorSet[2];
        for (var m = 0; m < mips; m++)
        {
            var alloc = new DescriptorSetAllocateInfo
            {
                SType = StructureType.DescriptorSetAllocateInfo,
                DescriptorPool = _pool,
                DescriptorSetCount = 1,
                PSetLayouts = &layout
            };
            VulkanResult.EnsureSuccess(vk.AllocateDescriptorSets(device, &alloc, out _passSets[m]), "vkAllocateDescriptorSets(hiz)");

            var srcView = m == 0 ? sceneDepthSampledView : _mipViews[m - 1];
            var readInfo = new DescriptorImageInfo { Sampler = _nearestSampler, ImageView = srcView, ImageLayout = ImageLayout.ShaderReadOnlyOptimal };
            var writeInfo = new DescriptorImageInfo { ImageView = _mipViews[m], ImageLayout = ImageLayout.General };
            writes[0] = new WriteDescriptorSet { SType = StructureType.WriteDescriptorSet, DstSet = _passSets[m], DstBinding = 0, DescriptorCount = 1, DescriptorType = DescriptorType.CombinedImageSampler, PImageInfo = &readInfo };
            writes[1] = new WriteDescriptorSet { SType = StructureType.WriteDescriptorSet, DstSet = _passSets[m], DstBinding = 1, DescriptorCount = 1, DescriptorType = DescriptorType.StorageImage, PImageInfo = &writeInfo };
            vk.UpdateDescriptorSets(device, 2, writes, 0, null);
        }

        InitializeLayout();
    }

    public void RecordBuild(CommandBuffer cmd, Extent2D activeRenderExtent)
    {
        if (_pipeline.Handle == 0 || _pool.Handle == 0 || MipCount <= 0)
            return;

        var vk = host.Vk;
        VulkanDynamicRendering.MemoryBarrier2(
            vk,
            cmd,
            PipelineStageFlags2.LateFragmentTestsBit,
            AccessFlags2.DepthStencilAttachmentWriteBit,
            PipelineStageFlags2.ComputeShaderBit,
            AccessFlags2.ShaderReadBit);

        vk.CmdBindPipeline(cmd, PipelineBindPoint.Compute, _pipeline);
        for (var m = 0; m < MipCount; m++)
        {
            HiZPyramidLayout.GetMipDimensions(BaseWidth, BaseHeight, m, out var dstW, out var dstH);
            uint srcW, srcH;
            if (m == 0)
            {
                srcW = activeRenderExtent.Width;
                srcH = activeRenderExtent.Height;
            }
            else
            {
                HiZPyramidLayout.GetMipDimensions(BaseWidth, BaseHeight, m - 1, out srcW, out srcH);
            }

            VulkanDynamicRendering.TransitionImageLayout2(
                vk, cmd, _image, ImageAspectFlags.ColorBit,
                ImageLayout.ShaderReadOnlyOptimal, ImageLayout.General,
                PipelineStageFlags2.ComputeShaderBit,
                PipelineStageFlags2.ComputeShaderBit,
                AccessFlags2.ShaderReadBit,
                AccessFlags2.ShaderWriteBit,
                baseMipLevel: (uint)m, levelCount: 1);

            var set = _passSets[m];
            vk.CmdBindDescriptorSets(cmd, PipelineBindPoint.Compute, _pipelineLayout, 0, 1, &set, 0, null);
            var constants = new HiZConstants
            {
                DstW = dstW,
                DstH = dstH,
                SrcW = srcW,
                SrcH = srcH,
                Params = new Vector4(m == 0 ? 1f : 0f, 0f, 0f, 0f)
            };
            vk.CmdPushConstants(cmd, _pipelineLayout, ShaderStageFlags.ComputeBit, 0, (uint)sizeof(HiZConstants), &constants);
            vk.CmdDispatch(cmd, (dstW + 7u) / 8u, (dstH + 7u) / 8u, 1);

            VulkanDynamicRendering.TransitionImageLayout2(
                vk, cmd, _image, ImageAspectFlags.ColorBit,
                ImageLayout.General, ImageLayout.ShaderReadOnlyOptimal,
                PipelineStageFlags2.ComputeShaderBit,
                PipelineStageFlags2.ComputeShaderBit,
                AccessFlags2.ShaderWriteBit,
                AccessFlags2.ShaderReadBit,
                baseMipLevel: (uint)m, levelCount: 1);
        }

        HasValidHistory = true;
    }

    public void DestroyTargets()
    {
        var vk = host.Vk;
        var device = host.Device;
        HasValidHistory = false;
        if (_pool.Handle != 0) vk.DestroyDescriptorPool(device, _pool, null);
        _pool = default;
        for (var i = 0; i < _mipViews.Length; i++)
        {
            if (_mipViews[i].Handle != 0) vk.DestroyImageView(device, _mipViews[i], null);
            _mipViews[i] = default;
        }
        if (_fullView.Handle != 0) vk.DestroyImageView(device, _fullView, null);
        if (_image.Handle != 0) vk.DestroyImage(device, _image, null);
        if (_memory.Handle != 0) vk.FreeMemory(device, _memory, null);
        _fullView = default;
        _image = default;
        _memory = default;
    }

    public void DestroyAll()
    {
        DestroyTargets();
        var vk = host.Vk;
        var device = host.Device;
        if (_pipeline.Handle != 0) vk.DestroyPipeline(device, _pipeline, null);
        if (_pipelineLayout.Handle != 0) vk.DestroyPipelineLayout(device, _pipelineLayout, null);
        if (_setLayout.Handle != 0) vk.DestroyDescriptorSetLayout(device, _setLayout, null);
        if (_nearestSampler.Handle != 0) vk.DestroySampler(device, _nearestSampler, null);
        _pipeline = default;
        _pipelineLayout = default;
        _setLayout = default;
        _nearestSampler = default;
    }

    private void InitializeLayout()
    {
        var vk = host.Vk;
        var device = host.Device;
        var allocateInfo = new CommandBufferAllocateInfo
        {
            SType = StructureType.CommandBufferAllocateInfo,
            CommandPool = host.CommandPool,
            Level = CommandBufferLevel.Primary,
            CommandBufferCount = 1
        };
        VulkanResult.EnsureSuccess(vk.AllocateCommandBuffers(device, &allocateInfo, out var cmd), "vkAllocateCommandBuffers(hiz layout)");
        try
        {
            var beginInfo = new CommandBufferBeginInfo { SType = StructureType.CommandBufferBeginInfo, Flags = CommandBufferUsageFlags.OneTimeSubmitBit };
            VulkanResult.EnsureSuccess(vk.BeginCommandBuffer(cmd, &beginInfo), "vkBeginCommandBuffer(hiz layout)");
            VulkanDynamicRendering.TransitionImageLayout2(
                vk, cmd, _image, ImageAspectFlags.ColorBit,
                ImageLayout.Undefined, ImageLayout.ShaderReadOnlyOptimal,
                PipelineStageFlags2.TopOfPipeBit,
                PipelineStageFlags2.ComputeShaderBit,
                AccessFlags2.None,
                AccessFlags2.ShaderReadBit,
                baseMipLevel: 0, levelCount: (uint)MipCount);
            VulkanResult.EnsureSuccess(vk.EndCommandBuffer(cmd), "vkEndCommandBuffer(hiz layout)");
            var submitInfo = new SubmitInfo { SType = StructureType.SubmitInfo, CommandBufferCount = 1, PCommandBuffers = &cmd };
            VulkanResult.EnsureSuccess(vk.QueueSubmit(host.GraphicsQueue, 1, &submitInfo, default), "vkQueueSubmit(hiz layout)");
            VulkanResult.EnsureSuccess(vk.QueueWaitIdle(host.GraphicsQueue), "vkQueueWaitIdle(hiz layout)");
        }
        finally
        {
            vk.FreeCommandBuffers(device, host.CommandPool, 1, &cmd);
        }
    }
}
