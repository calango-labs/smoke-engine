using Silk.NET.Vulkan;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Owns the layered 2D depth shadow map image and per-cascade views
/// for cascaded directional shadow mapping via Dynamic Rendering.
/// </summary>
internal sealed unsafe class VulkanShadowMapTarget(IVulkanPassHost host, int maxCascades)
{
    private Format _format;
    private bool _linearFiltering;
    private Image _image;
    private DeviceMemory _memory;
    private ulong _memoryBytes;
    private ImageView _arrayView;
    private bool _layoutPending;
    private readonly ImageView[] _layerViews = new ImageView[maxCascades];

    public Format Format => _format;
    public bool LinearFiltering => _linearFiltering;
    public ulong MemoryBytes => _memoryBytes;
    public int CurrentMapSize { get; private set; }
    public Image Image => _image;
    public ImageView ArrayView => _arrayView;
    public ImageView GetLayerView(int cascade) => _layerViews[cascade];

    /// <summary>
    /// Picks a depth format that supports both depth attachment and sampling (D32_SFLOAT preferred, D16_UNORM fallback).
    /// </summary>
    public void SelectFormat()
    {
        ReadOnlySpan<Format> candidates = [Format.D32Sfloat, Format.D16Unorm];
        const FormatFeatureFlags required = FormatFeatureFlags.DepthStencilAttachmentBit | FormatFeatureFlags.SampledImageBit;
        var vk = host.Vk;
        var physicalDevice = host.PhysicalDevice;
        foreach (var format in candidates)
        {
            FormatProperties properties = default;
            vk.GetPhysicalDeviceFormatProperties(physicalDevice, format, &properties);
            if ((properties.OptimalTilingFeatures & required) != required)
                continue;
            _format = format;
            _linearFiltering = (properties.OptimalTilingFeatures & FormatFeatureFlags.SampledImageFilterLinearBit) != 0;
            return;
        }
        throw new InvalidOperationException("No Vulkan depth format supports both depth attachment and sampling for shadow maps.");
    }

    public void Create(int mapSize) => CreateImageAndViews(mapSize);

    /// <summary>
    /// Replaces the image without waiting for the GPU. The caller disposes the returned one once no submitted frame reads it, and
    /// records <see cref="RecordPendingLayout"/> before the new image is used.
    /// </summary>
    public IDisposable Replace(int mapSize)
    {
        var retired = new VulkanRetiredImage(host, _image, _memory, [.. _layerViews, _arrayView]);
        CreateImageAndViews(mapSize);
        _layoutPending = true;
        return retired;
    }

    public void RecordPendingLayout(CommandBuffer command)
    {
        if (!_layoutPending)
            return;
        RecordSamplingLayout(command);
        _layoutPending = false;
    }

    private void RecordSamplingLayout(CommandBuffer command) =>
        VulkanDynamicRendering.TransitionImageLayout2(
            host.Vk,
            command,
            _image,
            ImageAspectFlags.DepthBit,
            ImageLayout.Undefined,
            ImageLayout.ShaderReadOnlyOptimal,
            PipelineStageFlags2.TopOfPipeBit,
            PipelineStageFlags2.FragmentShaderBit,
            AccessFlags2.None,
            AccessFlags2.ShaderReadBit,
            layerCount: (uint)maxCascades);

    /// <summary>
    /// Moves the shadow map to <see cref="ImageLayout.ShaderReadOnlyOptimal"/> once so disabled shadow paths still bind a valid layout.
    /// </summary>
    public void TransitionForSampling()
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
        VulkanResult.EnsureSuccess(
            vk.AllocateCommandBuffers(device, &allocateInfo, out var command),
            "vkAllocateCommandBuffers(shadow map layout)");
        try
        {
            var beginInfo = new CommandBufferBeginInfo
            {
                SType = StructureType.CommandBufferBeginInfo,
                Flags = CommandBufferUsageFlags.OneTimeSubmitBit
            };
            VulkanResult.EnsureSuccess(vk.BeginCommandBuffer(command, &beginInfo), "vkBeginCommandBuffer(shadow map layout)");
            RecordSamplingLayout(command);
            VulkanResult.EnsureSuccess(vk.EndCommandBuffer(command), "vkEndCommandBuffer(shadow map layout)");
            var submitInfo = new SubmitInfo { SType = StructureType.SubmitInfo, CommandBufferCount = 1, PCommandBuffers = &command };
            VulkanResult.EnsureSuccess(vk.QueueSubmit(graphicsQueue, 1, &submitInfo, default), "vkQueueSubmit(shadow map layout)");
            VulkanResult.EnsureSuccess(vk.QueueWaitIdle(graphicsQueue), "vkQueueWaitIdle(shadow map layout)");
        }
        finally
        {
            vk.FreeCommandBuffers(device, commandPool, 1, &command);
        }
    }

    public void Destroy() => DestroyImageAndViews();

    private void CreateImageAndViews(int mapSize)
    {
        var vk = host.Vk;
        var device = host.Device;
        var imageInfo = new ImageCreateInfo
        {
            SType = StructureType.ImageCreateInfo,
            ImageType = ImageType.Type2D,
            Format = _format,
            Extent = new Extent3D((uint)mapSize, (uint)mapSize, 1),
            MipLevels = 1,
            ArrayLayers = (uint)maxCascades,
            Samples = SampleCountFlags.Count1Bit,
            Tiling = ImageTiling.Optimal,
            Usage = ImageUsageFlags.DepthStencilAttachmentBit | ImageUsageFlags.SampledBit,
            SharingMode = SharingMode.Exclusive,
            InitialLayout = ImageLayout.Undefined
        };
        VulkanResult.EnsureSuccess(vk.CreateImage(device, &imageInfo, null, out _image), "vkCreateImage(shadow map)");
        CurrentMapSize = mapSize;
        MemoryRequirements requirements = default;
        vk.GetImageMemoryRequirements(device, _image, &requirements);
        var allocateInfo = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = requirements.Size,
            MemoryTypeIndex = host.FindMemoryType(requirements.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit)
        };
        VulkanResult.EnsureSuccess(vk.AllocateMemory(device, &allocateInfo, null, out _memory), "vkAllocateMemory(shadow map)");
        _memoryBytes = requirements.Size;
        VulkanResult.EnsureSuccess(vk.BindImageMemory(device, _image, _memory, 0), "vkBindImageMemory(shadow map)");

        var arrayViewInfo = new ImageViewCreateInfo
        {
            SType = StructureType.ImageViewCreateInfo,
            Image = _image,
            ViewType = ImageViewType.Type2DArray,
            Format = _format,
            SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.DepthBit, 0, 1, 0, (uint)maxCascades)
        };
        VulkanResult.EnsureSuccess(vk.CreateImageView(device, &arrayViewInfo, null, out _arrayView), "vkCreateImageView(shadow map array)");

        for (uint cascade = 0; cascade < (uint)maxCascades; cascade++)
        {
            var layerViewInfo = new ImageViewCreateInfo
            {
                SType = StructureType.ImageViewCreateInfo,
                Image = _image,
                ViewType = ImageViewType.Type2D,
                Format = _format,
                SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.DepthBit, 0, 1, cascade, 1)
            };
            VulkanResult.EnsureSuccess(vk.CreateImageView(device, &layerViewInfo, null, out _layerViews[cascade]), "vkCreateImageView(shadow cascade)");
        }
    }

    private void DestroyImageAndViews()
    {
        var vk = host.Vk;
        var device = host.Device;
        for (var cascade = 0; cascade < maxCascades; cascade++)
        {
            if (_layerViews[cascade].Handle != 0) vk.DestroyImageView(device, _layerViews[cascade], null);
            _layerViews[cascade] = default;
        }
        if (_arrayView.Handle != 0) vk.DestroyImageView(device, _arrayView, null);
        if (_image.Handle != 0) vk.DestroyImage(device, _image, null);
        if (_memory.Handle != 0) vk.FreeMemory(device, _memory, null);
        _arrayView = default;
        _image = default;
        _memory = default;
        _memoryBytes = 0;
        CurrentMapSize = 0;
    }
}
