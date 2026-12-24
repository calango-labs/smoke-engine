using Silk.NET.Vulkan;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Owns the optional swapchain-sized multisampled HDR color attachment used when MSAA is enabled.
/// </summary>
internal sealed unsafe class VulkanMsaaColorTarget(IVulkanPassHost host)
{
    private Image _image;
    private DeviceMemory _memory;
    private ImageView _imageView;

    public Image Image => _image;
    public ImageView ImageView => _imageView;

    public SampleCountFlags SelectSampleCount(Format hdrFormat, int requested)
    {
        if (requested <= 1)
            return SampleCountFlags.Count1Bit;

        var vk = host.Vk;
        var physicalDevice = host.PhysicalDevice;
        vk.GetPhysicalDeviceProperties(physicalDevice, out var properties);
        var supported = properties.Limits.FramebufferColorSampleCounts & properties.Limits.FramebufferDepthSampleCounts;
        if (vk.GetPhysicalDeviceImageFormatProperties(physicalDevice, hdrFormat,
                ImageType.Type2D, ImageTiling.Optimal, ImageUsageFlags.ColorAttachmentBit, 0, out var hdrProps) == Result.Success)
        {
            supported &= hdrProps.SampleCounts;
        }
        if (requested >= 8 && (supported & SampleCountFlags.Count8Bit) != 0)
            return SampleCountFlags.Count8Bit;
        if (requested >= 4 && (supported & SampleCountFlags.Count4Bit) != 0)
            return SampleCountFlags.Count4Bit;
        if (requested >= 2 && (supported & SampleCountFlags.Count2Bit) != 0)
            return SampleCountFlags.Count2Bit;
        return SampleCountFlags.Count1Bit;
    }

    public void Create(Format hdrFormat, SampleCountFlags msaaSamples)
    {
        if (msaaSamples == SampleCountFlags.Count1Bit)
            return;

        var vk = host.Vk;
        var device = host.Device;
        var extent = host.MaxRenderExtent;
        var imageInfo = new ImageCreateInfo
        {
            SType = StructureType.ImageCreateInfo,
            ImageType = ImageType.Type2D,
            Format = hdrFormat,
            Extent = new Extent3D(extent.Width, extent.Height, 1),
            MipLevels = 1,
            ArrayLayers = 1,
            Samples = msaaSamples,
            Tiling = ImageTiling.Optimal,
            Usage = ImageUsageFlags.ColorAttachmentBit,
            SharingMode = SharingMode.Exclusive,
            InitialLayout = ImageLayout.Undefined
        };
        VulkanResult.EnsureSuccess(vk.CreateImage(device, &imageInfo, null, out _image), "vkCreateImage(msaa color)");
        MemoryRequirements requirements = default;
        vk.GetImageMemoryRequirements(device, _image, &requirements);
        var allocateInfo = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = requirements.Size,
            MemoryTypeIndex = host.FindMemoryType(requirements.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit)
        };
        VulkanResult.EnsureSuccess(vk.AllocateMemory(device, &allocateInfo, null, out _memory), "vkAllocateMemory(msaa color)");
        VulkanResult.EnsureSuccess(vk.BindImageMemory(device, _image, _memory, 0), "vkBindImageMemory(msaa color)");

        var viewInfo = new ImageViewCreateInfo
        {
            SType = StructureType.ImageViewCreateInfo,
            Image = _image,
            ViewType = ImageViewType.Type2D,
            Format = hdrFormat,
            SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1)
        };
        VulkanResult.EnsureSuccess(vk.CreateImageView(device, &viewInfo, null, out _imageView), "vkCreateImageView(msaa color)");
    }

    public void Destroy()
    {
        var vk = host.Vk;
        var device = host.Device;
        if (_imageView.Handle != 0) vk.DestroyImageView(device, _imageView, null);
        _imageView = default;
        if (_image.Handle != 0) vk.DestroyImage(device, _image, null);
        _image = default;
        if (_memory.Handle != 0) vk.FreeMemory(device, _memory, null);
        _memory = default;
    }
}
