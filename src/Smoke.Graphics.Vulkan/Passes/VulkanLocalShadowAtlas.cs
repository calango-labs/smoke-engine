using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Owns a single 2048×2048 depth atlas image and view partitioned into 512×512 tiles
/// for up to <see cref="LocalShadowAtlasLayout.MaxShadowLights"/> shadow-casting spot lights.
/// </summary>
internal sealed unsafe class VulkanLocalShadowAtlas(IVulkanPassHost host)
{
    private Format _format;
    private Image _image;
    private DeviceMemory _memory;
    private ulong _memoryBytes;
    private ImageView _view;
    private bool _layoutPending;

    public Format Format => _format;
    public ulong MemoryBytes => _memoryBytes;
    public uint CurrentResolution { get; private set; }
    public Image Image => _image;
    public ImageView View => _view;

    public void Create(Format depthFormat, uint resolution = 1)
    {
        _format = depthFormat;
        CreateImageAndView(resolution);
    }

    /// <summary>
    /// Replaces the image without waiting for the GPU. The caller disposes the returned one once no submitted frame reads it, and
    /// records <see cref="RecordPendingLayout"/> before the new image is used.
    /// </summary>
    public IDisposable Replace(uint resolution)
    {
        var retired = new VulkanRetiredImage(host, _image, _memory, [_view]);
        CreateImageAndView(resolution);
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
            AccessFlags2.ShaderReadBit);

    /// <summary>
    /// Moves the atlas depth image into <see cref="ImageLayout.ShaderReadOnlyOptimal"/> at startup
    /// so descriptor validation passes even when zero spot lights cast shadows.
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
            "vkAllocateCommandBuffers(local shadow atlas layout)");
        try
        {
            var beginInfo = new CommandBufferBeginInfo
            {
                SType = StructureType.CommandBufferBeginInfo,
                Flags = CommandBufferUsageFlags.OneTimeSubmitBit
            };
            VulkanResult.EnsureSuccess(vk.BeginCommandBuffer(command, &beginInfo), "vkBeginCommandBuffer(local shadow atlas layout)");
            RecordSamplingLayout(command);
            VulkanResult.EnsureSuccess(vk.EndCommandBuffer(command), "vkEndCommandBuffer(local shadow atlas layout)");
            var submit = new SubmitInfo
            {
                SType = StructureType.SubmitInfo,
                CommandBufferCount = 1,
                PCommandBuffers = &command
            };
            VulkanResult.EnsureSuccess(vk.QueueSubmit(graphicsQueue, 1, &submit, default), "vkQueueSubmit(local shadow atlas layout)");
            VulkanResult.EnsureSuccess(vk.QueueWaitIdle(graphicsQueue), "vkQueueWaitIdle(local shadow atlas layout)");
        }
        finally
        {
            vk.FreeCommandBuffers(device, commandPool, 1, &command);
        }
    }

    public void Destroy()
    {
        var vk = host.Vk;
        var device = host.Device;
        if (_view.Handle != 0) vk.DestroyImageView(device, _view, null);
        if (_image.Handle != 0) vk.DestroyImage(device, _image, null);
        if (_memory.Handle != 0) vk.FreeMemory(device, _memory, null);
        _view = default;
        _image = default;
        _memory = default;
        _memoryBytes = 0;
        CurrentResolution = 0;
    }

    private void CreateImageAndView(uint atlasSize)
    {
        var vk = host.Vk;
        var device = host.Device;
        CurrentResolution = atlasSize;
        var imageInfo = new ImageCreateInfo
        {
            SType = StructureType.ImageCreateInfo,
            ImageType = ImageType.Type2D,
            Extent = new Extent3D(atlasSize, atlasSize, 1),
            MipLevels = 1,
            ArrayLayers = 1,
            Format = _format,
            Tiling = ImageTiling.Optimal,
            InitialLayout = ImageLayout.Undefined,
            Usage = ImageUsageFlags.DepthStencilAttachmentBit | ImageUsageFlags.SampledBit,
            SharingMode = SharingMode.Exclusive,
            Samples = SampleCountFlags.Count1Bit
        };
        VulkanResult.EnsureSuccess(vk.CreateImage(device, &imageInfo, null, out _image), "vkCreateImage(local shadow atlas)");
        MemoryRequirements requirements = default;
        vk.GetImageMemoryRequirements(device, _image, &requirements);
        var memoryType = host.FindMemoryType(requirements.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit);
        var allocInfo = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = requirements.Size,
            MemoryTypeIndex = memoryType
        };
        VulkanResult.EnsureSuccess(vk.AllocateMemory(device, &allocInfo, null, out _memory), "vkAllocateMemory(local shadow atlas)");
        _memoryBytes = requirements.Size;
        VulkanResult.EnsureSuccess(vk.BindImageMemory(device, _image, _memory, 0), "vkBindImageMemory(local shadow atlas)");

        var viewInfo = new ImageViewCreateInfo
        {
            SType = StructureType.ImageViewCreateInfo,
            Image = _image,
            ViewType = ImageViewType.Type2D,
            Format = _format,
            SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.DepthBit, 0, 1, 0, 1)
        };
        VulkanResult.EnsureSuccess(vk.CreateImageView(device, &viewInfo, null, out _view), "vkCreateImageView(local shadow atlas)");
    }
}
