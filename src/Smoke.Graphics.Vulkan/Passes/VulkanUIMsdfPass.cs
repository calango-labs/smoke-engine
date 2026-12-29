using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Self-contained MSDF typography, 2D panel, image, and sprite-atlas UI pass owning its sampler,
/// descriptor resources, atlas images, per-frame quad buffers, and graphics pipeline.
/// </summary>
internal sealed unsafe class VulkanUIMsdfPass(IVulkanPassHost host, int maxFramesInFlight)
{
    private Vk _vk => host.Vk;
    private Device _device => host.Device;
    private Queue _graphicsQueue => host.GraphicsQueue;
    private CommandPool _commandPool => host.CommandPool;
    private PipelineCache _pipelineCache => host.PipelineCache;
    private Format _surfaceFormat => host.SurfaceFormat;
    private Extent2D _extent => host.Extent;
    private int _frameIndex => host.FrameIndex;
    private CommandBuffer _commandBuffer => host.CommandBuffer;

    private static void EnsureSuccess(Result result, string operation) => VulkanResult.EnsureSuccess(result, operation);
    private uint FindMemoryType(uint typeFilter, MemoryPropertyFlags properties) => host.FindMemoryType(typeFilter, properties);
    private void CreateBuffer(ulong size, BufferUsageFlags usage, MemoryPropertyFlags properties, ref GpuBuffer buffer) =>
        host.CreateBuffer(size, usage, properties, ref buffer);
    private void DestroyBuffer(in GpuBuffer buffer) => host.DestroyBuffer(in buffer);
    private void WriteHostBuffer(DeviceMemory memory, ReadOnlySpan<byte> data) => host.WriteHostBuffer(memory, data);
    private void DestroySampledImage(in SampledImage image) => host.DestroySampledImage(in image);
    private ShaderModule CreateShaderModule(string resourceName) => host.CreateShaderModule(resourceName);
    private void WaitAllInFlightFences(string operation) => host.WaitAllInFlightFences(operation);
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct GpuUIQuad
    {
        public Vector4 RectPx;
        public Vector4 UvRect;
        public Vector4 Color;
        public Vector4 BorderColor;
        public Vector4 Params;
    }

    private const int UIImageBinding = MsdfFontAtlasSet.RoleCount;
    private const int UISpriteAtlasBinding = UIImageBinding + 1;
    private const int UIBindingCount = UISpriteAtlasBinding + 1;
    private RgbaTextureImage? _uiImage;
    private RgbaTextureImage? _uiSpriteAtlas;
    private MsdfFontAtlasSet? _uiFontAtlases;
    private bool _uiAtlasesDirty;
    private UIDrawList? _uiDrawList;
    private ulong _uiDrawListRevision;
    private ulong _uiStagingRevision;

    private GpuUIQuad[] _uiStagingQuads = new GpuUIQuad[1024];
    private readonly GpuBuffer[] _uiQuadBuffers = new GpuBuffer[maxFramesInFlight];
    private readonly ulong[] _uiQuadBufferCapacities = new ulong[maxFramesInFlight];
    private readonly ulong[] _uiQuadUploadedRevisions = new ulong[maxFramesInFlight];

    private Sampler _uiSampler;
    private DescriptorSetLayout _uiSetLayout;
    private PipelineLayout _uiPipelineLayout;
    private DescriptorPool _uiDescriptorPool;
    private DescriptorSet _uiDescriptorSet;
    private readonly SampledImage[] _uiAtlasImages = new SampledImage[UIBindingCount];
    private Pipeline _uiPipeline;

    /// <summary>Assigns the 3-role MSDF font atlas set used by <see cref="SetUIDrawList"/>.</summary>
    public void SetUIFontAtlases(MsdfFontAtlasSet atlases)
    {
        ArgumentNullException.ThrowIfNull(atlases);
        _uiFontAtlases = atlases;
        _uiAtlasesDirty = true;
    }

    /// <summary>Sets the sRGB or linear RGBA8 image sampled by image-backed UI panels.</summary>
    public void SetUIImage(RgbaTextureImage? image)
    {
        if (image is { } value && (value.PixelFormat != TexturePixelFormat.Rgba8 ||
            value.Width <= 0 || value.Height <= 0 ||
            value.Pixels.Length < RgbaTextureImage.GetMipByteSize(value.Width, value.Height, TexturePixelFormat.Rgba8)))
            throw new ArgumentException("UI image must have valid RGBA8 dimensions.", nameof(image));
        if (_uiImage == image)
            return;
        _uiImage = image;
        _uiAtlasesDirty = true;
    }

    /// <summary>Sets the sRGB or linear RGBA8 sprite atlas sampled by UI item/equipment icon quads.</summary>
    public void SetUISpriteAtlas(RgbaTextureImage? image)
    {
        if (image is { } value && (value.PixelFormat != TexturePixelFormat.Rgba8 ||
            value.Width <= 0 || value.Height <= 0 ||
            value.Pixels.Length < RgbaTextureImage.GetMipByteSize(value.Width, value.Height, TexturePixelFormat.Rgba8)))
            throw new ArgumentException("UI sprite atlas must have valid RGBA8 dimensions.", nameof(image));
        if (_uiSpriteAtlas == image)
            return;
        _uiSpriteAtlas = image;
        _uiAtlasesDirty = true;
    }

    /// <summary>
    /// Submits a pre-allocated <see cref="UIDrawList"/> of panels and MSDF glyphs to be drawn in a single
    /// batch over the tone-mapped swapchain image. Call again after mutating the draw list.
    /// </summary>
    public void SetUIDrawList(UIDrawList? drawList)
    {
        _uiDrawList = drawList;
        _uiDrawListRevision++;
    }

    internal void EnsureAtlasDescriptorsReady(out DescriptorSetLayout setLayout, out DescriptorSet descriptorSet)
    {
        EnsureUIDescriptorResources();
        if (_uiAtlasesDirty || _uiAtlasImages[0].Handle.Handle == 0)
        {
            WaitAllInFlightFences("vkWaitForFences(ui atlas)");
            UploadUIAtlasImages();
            _uiAtlasesDirty = false;
        }
        setLayout = _uiSetLayout;
        descriptorSet = _uiDescriptorSet;
    }

    internal static void PackDrawListQuads(UIDrawList drawList, Span<GpuUIQuad> destination)
    {
        var panelCount = drawList.PanelCount;
        var panels = drawList.Panels;
        for (var i = 0; i < panelCount; i++)
        {
            ref readonly var p = ref panels[i];
            destination[i] = new GpuUIQuad
            {
                RectPx = new Vector4(p.MinPosition.X, p.MinPosition.Y, p.MaxPosition.X, p.MaxPosition.Y),
                UvRect = p.ImageUv.GetValueOrDefault(),
                Color = p.FillColor.ToLinearVector4(),
                BorderColor = p.BorderColor.ToLinearVector4(),
                Params = new Vector4(p.ImageUv.HasValue ? (p.ImageSlot == 1 ? 3f : 2f) : 0f, p.Circular ? 1f : 0f,
                    p.BorderThickness, p.RotationRadians)
            };
        }

        var glyphCount = drawList.GlyphCount;
        var glyphs = drawList.Glyphs;
        for (var i = 0; i < glyphCount; i++)
        {
            ref readonly var g = ref glyphs[i];
            destination[panelCount + i] = new GpuUIQuad
            {
                RectPx = new Vector4(g.MinPosition.X, g.MinPosition.Y, g.MaxPosition.X, g.MaxPosition.Y),
                UvRect = new Vector4(g.MinUv.X, g.MinUv.Y, g.MaxUv.X, g.MaxUv.Y),
                Color = g.Color.ToLinearVector4(),
                BorderColor = Vector4.Zero,
                Params = new Vector4(1f, (float)g.Font, g.PixelRange, 0f)
            };
        }
    }

    public uint Prepare()
    {
        var drawList = _uiDrawList;
        if (drawList is null)
            return 0;

        var panelCount = drawList.PanelCount;
        var glyphCount = drawList.GlyphCount;
        var totalQuads = panelCount + glyphCount;
        if (totalQuads == 0)
            return 0;

        EnsureAtlasDescriptorsReady(out _, out _);

        if (_uiPipeline.Handle == 0)
            CreateUIPipeline();

        var slot = _frameIndex;
        if (_uiQuadUploadedRevisions[slot] != _uiDrawListRevision)
        {
            if (_uiStagingRevision != _uiDrawListRevision)
            {
                if (totalQuads > _uiStagingQuads.Length)
                    _uiStagingQuads = new GpuUIQuad[Math.Max(totalQuads, _uiStagingQuads.Length * 2)];

                PackDrawListQuads(drawList, _uiStagingQuads.AsSpan(0, totalQuads));
                _uiStagingRevision = _uiDrawListRevision;
            }

            var byteSpan = MemoryMarshal.AsBytes(_uiStagingQuads.AsSpan(0, totalQuads));
            if ((ulong)byteSpan.Length > _uiQuadBufferCapacities[slot])
            {
                DestroyBuffer(_uiQuadBuffers[slot]);
                _uiQuadBuffers[slot] = new GpuBuffer { ExcludeFromMeshUsage = true };
                var newCapacity = Math.Max((ulong)byteSpan.Length, Math.Max(_uiQuadBufferCapacities[slot] * 2, 1024UL * (ulong)sizeof(GpuUIQuad)));
                _uiQuadBufferCapacities[slot] = 0;
                CreateBuffer(newCapacity, BufferUsageFlags.VertexBufferBit,
                    MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit, ref _uiQuadBuffers[slot]);
                _uiQuadBufferCapacities[slot] = newCapacity;
            }

            WriteHostBuffer(_uiQuadBuffers[slot].Memory, byteSpan);
            _uiQuadUploadedRevisions[slot] = _uiDrawListRevision;
        }

        return (uint)totalQuads;
    }

    private void EnsureUIDescriptorResources()
    {
        if (_uiSampler.Handle == 0)
        {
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
                MaxLod = 0f
            };
            EnsureSuccess(_vk!.CreateSampler(_device, &samplerInfo, null, out _uiSampler), "vkCreateSampler(msdf ui)");
        }

        if (_uiSetLayout.Handle == 0)
        {
            var bindings = stackalloc DescriptorSetLayoutBinding[UIBindingCount];
            for (uint b = 0; b < UIBindingCount; b++)
            {
                bindings[b] = new DescriptorSetLayoutBinding
                {
                    Binding = b,
                    DescriptorType = DescriptorType.CombinedImageSampler,
                    DescriptorCount = 1,
                    StageFlags = ShaderStageFlags.FragmentBit
                };
            }
            var layoutInfo = new DescriptorSetLayoutCreateInfo
            {
                SType = StructureType.DescriptorSetLayoutCreateInfo,
                BindingCount = UIBindingCount,
                PBindings = bindings
            };
            EnsureSuccess(_vk!.CreateDescriptorSetLayout(_device, &layoutInfo, null, out _uiSetLayout),
                "vkCreateDescriptorSetLayout(msdf ui)");
        }

        if (_uiPipelineLayout.Handle == 0)
        {
            var setLayout = _uiSetLayout;
            var pushRange = new PushConstantRange
            {
                StageFlags = ShaderStageFlags.VertexBit,
                Offset = 0,
                Size = (uint)sizeof(Vector2)
            };
            var pipelineLayoutInfo = new PipelineLayoutCreateInfo
            {
                SType = StructureType.PipelineLayoutCreateInfo,
                SetLayoutCount = 1,
                PSetLayouts = &setLayout,
                PushConstantRangeCount = 1,
                PPushConstantRanges = &pushRange
            };
            EnsureSuccess(_vk!.CreatePipelineLayout(_device, &pipelineLayoutInfo, null, out _uiPipelineLayout),
                "vkCreatePipelineLayout(msdf ui)");
        }

        if (_uiDescriptorPool.Handle == 0)
        {
            var poolSize = new DescriptorPoolSize
            {
                Type = DescriptorType.CombinedImageSampler,
                DescriptorCount = UIBindingCount
            };
            var poolInfo = new DescriptorPoolCreateInfo
            {
                SType = StructureType.DescriptorPoolCreateInfo,
                MaxSets = 1,
                PoolSizeCount = 1,
                PPoolSizes = &poolSize
            };
            EnsureSuccess(_vk!.CreateDescriptorPool(_device, &poolInfo, null, out _uiDescriptorPool),
                "vkCreateDescriptorPool(msdf ui)");

            var setLayout = _uiSetLayout;
            var allocInfo = new DescriptorSetAllocateInfo
            {
                SType = StructureType.DescriptorSetAllocateInfo,
                DescriptorPool = _uiDescriptorPool,
                DescriptorSetCount = 1,
                PSetLayouts = &setLayout
            };
            EnsureSuccess(_vk.AllocateDescriptorSets(_device, &allocInfo, out _uiDescriptorSet),
                "vkAllocateDescriptorSets(msdf ui)");
        }
    }

    private void UploadUIAtlasImages()
    {
        _uiFontAtlases ??= MsdfFontAtlasLoader.CreateMonospaceFallbackSet();

        if (_uiAtlasImages[0].Handle.Handle != 0)
            EnsureSuccess(_vk!.QueueWaitIdle(_graphicsQueue), "vkQueueWaitIdle(msdf ui atlas replace)");

        for (var i = 0; i < UIBindingCount; i++)
        {
            DestroySampledImage(_uiAtlasImages[i]);
            _uiAtlasImages[i] = default;
        }

        var staging = new List<GpuBuffer>(UIBindingCount);
        CommandBuffer command = default;
        try
        {
            var allocateInfo = new CommandBufferAllocateInfo
            {
                SType = StructureType.CommandBufferAllocateInfo,
                CommandPool = _commandPool,
                Level = CommandBufferLevel.Primary,
                CommandBufferCount = 1
            };
            EnsureSuccess(_vk!.AllocateCommandBuffers(_device, &allocateInfo, out command),
                "vkAllocateCommandBuffers(msdf ui atlas)");
            var beginInfo = new CommandBufferBeginInfo
            {
                SType = StructureType.CommandBufferBeginInfo,
                Flags = CommandBufferUsageFlags.OneTimeSubmitBit
            };
            EnsureSuccess(_vk.BeginCommandBuffer(command, &beginInfo), "vkBeginCommandBuffer(msdf ui atlas)");

            for (var roleIdx = 0; roleIdx < UIBindingCount; roleIdx++)
            {
                if (roleIdx == UIImageBinding && !_uiImage.HasValue)
                    continue;
                if (roleIdx == UISpriteAtlasBinding && !_uiSpriteAtlas.HasValue)
                    continue;

                var source = roleIdx == UIImageBinding
                    ? _uiImage.GetValueOrDefault()
                    : roleIdx == UISpriteAtlasBinding
                        ? _uiSpriteAtlas.GetValueOrDefault()
                        : _uiFontAtlases.GetAtlas((FontRole)roleIdx).AtlasImage;
                if (source.Width <= 0 || source.Height <= 0 ||
                    source.Pixels.Length < RgbaTextureImage.GetMipByteSize(source.Width, source.Height, TexturePixelFormat.Rgba8))
                {
                    throw new ArgumentException($"UI atlas image at binding {roleIdx} has invalid RGBA8 dimensions.");
                }

                var width = (uint)source.Width;
                var height = (uint)source.Height;
                var format = roleIdx >= UIImageBinding && source.ColorSpace == TextureColorSpace.Srgb
                    ? Format.R8G8B8A8Srgb
                    : Format.R8G8B8A8Unorm;
                ref var destImage = ref _uiAtlasImages[roleIdx];
                destImage.ExcludeFromMeshUsage = true;

                var info = new ImageCreateInfo
                {
                    SType = StructureType.ImageCreateInfo,
                    ImageType = ImageType.Type2D,
                    Format = format,
                    Extent = new Extent3D(width, height, 1),
                    MipLevels = 1,
                    ArrayLayers = 1,
                    Samples = SampleCountFlags.Count1Bit,
                    Tiling = ImageTiling.Optimal,
                    Usage = ImageUsageFlags.TransferDstBit | ImageUsageFlags.SampledBit,
                    SharingMode = SharingMode.Exclusive,
                    InitialLayout = ImageLayout.Undefined
                };
                EnsureSuccess(_vk.CreateImage(_device, &info, null, out var handle), "vkCreateImage(msdf ui)");
                destImage.Handle = handle;

                _vk.GetImageMemoryRequirements(_device, handle, out var requirements);
                var alloc = new MemoryAllocateInfo
                {
                    SType = StructureType.MemoryAllocateInfo,
                    AllocationSize = requirements.Size,
                    MemoryTypeIndex = FindMemoryType(requirements.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit)
                };
                EnsureSuccess(_vk.AllocateMemory(_device, &alloc, null, out var memory), "vkAllocateMemory(msdf ui)");
                destImage.Memory = memory;
                destImage.AllocatedBytes = alloc.AllocationSize;
                EnsureSuccess(_vk.BindImageMemory(_device, handle, memory, 0), "vkBindImageMemory(msdf ui)");

                var subresource = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1);
                var viewInfo = new ImageViewCreateInfo
                {
                    SType = StructureType.ImageViewCreateInfo,
                    Image = handle,
                    ViewType = ImageViewType.Type2D,
                    Format = format,
                    SubresourceRange = subresource
                };
                EnsureSuccess(_vk.CreateImageView(_device, &viewInfo, null, out destImage.View), "vkCreateImageView(msdf ui)");

                var mip0Size = RgbaTextureImage.GetMipByteSize(source.Width, source.Height, TexturePixelFormat.Rgba8);
                var stagingBuf = new GpuBuffer { ExcludeFromMeshUsage = true };
                CreateBuffer((ulong)mip0Size, BufferUsageFlags.TransferSrcBit,
                    MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit, ref stagingBuf);
                staging.Add(stagingBuf);
                WriteHostBuffer(stagingBuf.Memory, source.Pixels.Span[..mip0Size]);

                VulkanDynamicRendering.TransitionImageLayout2(
                    _vk, command, handle, ImageAspectFlags.ColorBit,
                    ImageLayout.Undefined, ImageLayout.TransferDstOptimal,
                    PipelineStageFlags2.TopOfPipeBit, PipelineStageFlags2.TransferBit,
                    AccessFlags2.None, AccessFlags2.TransferWriteBit);

                var copyRegion = new BufferImageCopy
                {
                    ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                    ImageExtent = new Extent3D(width, height, 1)
                };
                _vk.CmdCopyBufferToImage(command, stagingBuf.Handle, handle, ImageLayout.TransferDstOptimal, 1, &copyRegion);

                VulkanDynamicRendering.TransitionImageLayout2(
                    _vk, command, handle, ImageAspectFlags.ColorBit,
                    ImageLayout.TransferDstOptimal, ImageLayout.ShaderReadOnlyOptimal,
                    PipelineStageFlags2.TransferBit, PipelineStageFlags2.FragmentShaderBit,
                    AccessFlags2.TransferWriteBit, AccessFlags2.ShaderReadBit);
            }

            EnsureSuccess(_vk.EndCommandBuffer(command), "vkEndCommandBuffer(msdf ui atlas)");
            var submitInfo = new SubmitInfo
            {
                SType = StructureType.SubmitInfo,
                CommandBufferCount = 1,
                PCommandBuffers = &command
            };
            EnsureSuccess(_vk.QueueSubmit(_graphicsQueue, 1, &submitInfo, default), "vkQueueSubmit(msdf ui atlas)");
            EnsureSuccess(_vk.QueueWaitIdle(_graphicsQueue), "vkQueueWaitIdle(msdf ui atlas)");
        }
        finally
        {
            if (command.Handle != 0)
                _vk!.FreeCommandBuffers(_device, _commandPool, 1, &command);
            foreach (var buf in staging)
                DestroyBuffer(buf);
        }

        var imageInfos = stackalloc DescriptorImageInfo[UIBindingCount];
        var writes = stackalloc WriteDescriptorSet[UIBindingCount];
        for (uint b = 0; b < UIBindingCount; b++)
        {
            var viewIndex = b == UIImageBinding && !_uiImage.HasValue ? 0
                : b == UISpriteAtlasBinding && !_uiSpriteAtlas.HasValue ? 0
                : b;
            imageInfos[b] = new DescriptorImageInfo
            {
                Sampler = _uiSampler,
                ImageView = _uiAtlasImages[viewIndex].View,
                ImageLayout = ImageLayout.ShaderReadOnlyOptimal
            };
            writes[b] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _uiDescriptorSet,
                DstBinding = b,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.CombinedImageSampler,
                PImageInfo = &imageInfos[b]
            };
        }
        _vk!.UpdateDescriptorSets(_device, UIBindingCount, writes, 0, null);
    }

    private void CreateUIPipeline()
    {
        var vert = CreateShaderModule("Smoke.Graphics.Vulkan.Shaders.msdf_ui.vert.spv");
        ShaderModule frag = default;
        try
        {
            frag = CreateShaderModule("Smoke.Graphics.Vulkan.Shaders.msdf_ui.frag.spv");
            byte* entry = stackalloc byte[5] { (byte)'m', (byte)'a', (byte)'i', (byte)'n', 0 };
            var stages = stackalloc PipelineShaderStageCreateInfo[2];
            stages[0] = new PipelineShaderStageCreateInfo
            {
                SType = StructureType.PipelineShaderStageCreateInfo,
                Stage = ShaderStageFlags.VertexBit,
                Module = vert,
                PName = entry
            };
            stages[1] = new PipelineShaderStageCreateInfo
            {
                SType = StructureType.PipelineShaderStageCreateInfo,
                Stage = ShaderStageFlags.FragmentBit,
                Module = frag,
                PName = entry
            };

            var binding = new VertexInputBindingDescription
            {
                Binding = 0,
                Stride = (uint)sizeof(GpuUIQuad),
                InputRate = VertexInputRate.Instance
            };
            var attributes = stackalloc VertexInputAttributeDescription[5];
            for (uint a = 0; a < 5; a++)
            {
                attributes[a] = new VertexInputAttributeDescription
                {
                    Location = a,
                    Binding = 0,
                    Format = Format.R32G32B32A32Sfloat,
                    Offset = a * (uint)sizeof(Vector4)
                };
            }

            var vertexInput = new PipelineVertexInputStateCreateInfo
            {
                SType = StructureType.PipelineVertexInputStateCreateInfo,
                VertexBindingDescriptionCount = 1,
                PVertexBindingDescriptions = &binding,
                VertexAttributeDescriptionCount = 5,
                PVertexAttributeDescriptions = attributes
            };
            var assembly = new PipelineInputAssemblyStateCreateInfo
            {
                SType = StructureType.PipelineInputAssemblyStateCreateInfo,
                Topology = PrimitiveTopology.TriangleList
            };
            var viewport = new Viewport(0, 0, _extent.Width, _extent.Height, 0, 1);
            var scissor = new Rect2D(default, _extent);
            var viewportState = new PipelineViewportStateCreateInfo
            {
                SType = StructureType.PipelineViewportStateCreateInfo,
                ViewportCount = 1,
                PViewports = &viewport,
                ScissorCount = 1,
                PScissors = &scissor
            };
            var rasterization = new PipelineRasterizationStateCreateInfo
            {
                SType = StructureType.PipelineRasterizationStateCreateInfo,
                PolygonMode = PolygonMode.Fill,
                CullMode = CullModeFlags.None,
                FrontFace = FrontFace.CounterClockwise,
                LineWidth = 1f
            };
            var multisampling = new PipelineMultisampleStateCreateInfo
            {
                SType = StructureType.PipelineMultisampleStateCreateInfo,
                RasterizationSamples = SampleCountFlags.Count1Bit
            };
            var depth = new PipelineDepthStencilStateCreateInfo
            {
                SType = StructureType.PipelineDepthStencilStateCreateInfo,
                DepthTestEnable = false,
                DepthWriteEnable = false
            };
            var blendAttachment = new PipelineColorBlendAttachmentState
            {
                BlendEnable = true,
                SrcColorBlendFactor = BlendFactor.SrcAlpha,
                DstColorBlendFactor = BlendFactor.OneMinusSrcAlpha,
                ColorBlendOp = BlendOp.Add,
                SrcAlphaBlendFactor = BlendFactor.One,
                DstAlphaBlendFactor = BlendFactor.OneMinusSrcAlpha,
                AlphaBlendOp = BlendOp.Add,
                ColorWriteMask = ColorComponentFlags.RBit | ColorComponentFlags.GBit | ColorComponentFlags.BBit | ColorComponentFlags.ABit
            };
            var blend = new PipelineColorBlendStateCreateInfo
            {
                SType = StructureType.PipelineColorBlendStateCreateInfo,
                AttachmentCount = 1,
                PAttachments = &blendAttachment
            };

            var colorFormat = _surfaceFormat;
            var renderingInfo = new PipelineRenderingCreateInfo
            {
                SType = StructureType.PipelineRenderingCreateInfo,
                ColorAttachmentCount = 1,
                PColorAttachmentFormats = &colorFormat
            };
            var info = new GraphicsPipelineCreateInfo
            {
                SType = StructureType.GraphicsPipelineCreateInfo,
                PNext = &renderingInfo,
                StageCount = 2,
                PStages = stages,
                PVertexInputState = &vertexInput,
                PInputAssemblyState = &assembly,
                PViewportState = &viewportState,
                PRasterizationState = &rasterization,
                PMultisampleState = &multisampling,
                PDepthStencilState = &depth,
                PColorBlendState = &blend,
                Layout = _uiPipelineLayout,
                RenderPass = default,
                Subpass = 0
            };
            EnsureSuccess(_vk!.CreateGraphicsPipelines(_device, _pipelineCache, 1, &info, null, out _uiPipeline),
                "vkCreateGraphicsPipelines(msdf ui)");
        }
        finally
        {
            _vk!.DestroyShaderModule(_device, vert, null);
            if (frag.Handle != 0)
                _vk.DestroyShaderModule(_device, frag, null);
        }
    }

    public void Record(uint quadCount)
    {
        var buffer = _uiQuadBuffers[_frameIndex].Handle;
        ulong offset = 0;
        var descriptorSet = _uiDescriptorSet;
        var pixelToClip = new Vector2(2f / _extent.Width, 2f / _extent.Height);

        _vk!.CmdBindPipeline(_commandBuffer, PipelineBindPoint.Graphics, _uiPipeline);
        _vk.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Graphics, _uiPipelineLayout, 0, 1, &descriptorSet, 0, null);
        _vk.CmdBindVertexBuffers(_commandBuffer, 0, 1, &buffer, &offset);
        _vk.CmdPushConstants(_commandBuffer, _uiPipelineLayout, ShaderStageFlags.VertexBit, 0, (uint)sizeof(Vector2), &pixelToClip);
        _vk.CmdDraw(_commandBuffer, 6, quadCount, 0, 0);
    }

    public void DestroyPipeline()
    {
        if (_uiPipeline.Handle != 0)
            _vk!.DestroyPipeline(_device, _uiPipeline, null);
        _uiPipeline = default;
    }

    public void DestroyResources()
    {
        DestroyPipeline();
        for (var i = 0; i < maxFramesInFlight; i++)
        {
            DestroyBuffer(_uiQuadBuffers[i]);
            _uiQuadBuffers[i] = default;
            _uiQuadBufferCapacities[i] = 0;
            _uiQuadUploadedRevisions[i] = 0;
        }

        for (var i = 0; i < _uiAtlasImages.Length; i++)
        {
            DestroySampledImage(_uiAtlasImages[i]);
            _uiAtlasImages[i] = default;
        }

        if (_uiDescriptorPool.Handle != 0)
            _vk!.DestroyDescriptorPool(_device, _uiDescriptorPool, null);
        _uiDescriptorPool = default;
        _uiDescriptorSet = default;

        if (_uiPipelineLayout.Handle != 0)
            _vk!.DestroyPipelineLayout(_device, _uiPipelineLayout, null);
        _uiPipelineLayout = default;

        if (_uiSetLayout.Handle != 0)
            _vk!.DestroyDescriptorSetLayout(_device, _uiSetLayout, null);
        _uiSetLayout = default;

        if (_uiSampler.Handle != 0)
            _vk!.DestroySampler(_device, _uiSampler, null);
        _uiSampler = default;
    }
}
