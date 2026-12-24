using Silk.NET.Vulkan;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Owns the swapchain-sized depth/stencil attachment (image, memory, attachment view, and selected depth format).
/// </summary>
internal sealed unsafe class VulkanDepthBuffer(IVulkanPassHost host)
{
    private Format _format;
    private Image _image;
    private DeviceMemory _memory;
    private ImageView _imageView;

    public Format Format => _format;
    public Image Image => _image;
    public ImageView ImageView => _imageView;

    public void Create(SampleCountFlags msaaSamples)
    {
        var vk = host.Vk;
        var device = host.Device;
        var extent = host.MaxRenderExtent;
        _format = SelectDepthFormat();

        var depthUsage = ImageUsageFlags.DepthStencilAttachmentBit;
        if (msaaSamples == SampleCountFlags.Count1Bit)
            depthUsage |= ImageUsageFlags.SampledBit | ImageUsageFlags.TransferSrcBit;
        var imageInfo = new ImageCreateInfo
        {
            SType = StructureType.ImageCreateInfo,
            ImageType = ImageType.Type2D,
            Format = _format,
            Extent = new Extent3D(extent.Width, extent.Height, 1),
            MipLevels = 1,
            ArrayLayers = 1,
            Samples = msaaSamples,
            Tiling = ImageTiling.Optimal,
            Usage = depthUsage,
            SharingMode = SharingMode.Exclusive,
            InitialLayout = ImageLayout.Undefined
        };
        VulkanResult.EnsureSuccess(vk.CreateImage(device, &imageInfo, null, out _image), "vkCreateImage(depth)");
        MemoryRequirements requirements = default;
        vk.GetImageMemoryRequirements(device, _image, &requirements);
        var allocateInfo = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = requirements.Size,
            MemoryTypeIndex = host.FindMemoryType(requirements.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit)
        };
        VulkanResult.EnsureSuccess(vk.AllocateMemory(device, &allocateInfo, null, out _memory), "vkAllocateMemory(depth)");
        VulkanResult.EnsureSuccess(vk.BindImageMemory(device, _image, _memory, 0), "vkBindImageMemory(depth)");

        var aspect = ImageAspectFlags.DepthBit;
        if (_format is Format.D24UnormS8Uint or Format.D32SfloatS8Uint)
            aspect |= ImageAspectFlags.StencilBit;
        var viewInfo = new ImageViewCreateInfo
        {
            SType = StructureType.ImageViewCreateInfo,
            Image = _image,
            ViewType = ImageViewType.Type2D,
            Format = _format,
            SubresourceRange = new ImageSubresourceRange
            {
                AspectMask = aspect,
                BaseMipLevel = 0,
                LevelCount = 1,
                BaseArrayLayer = 0,
                LayerCount = 1
            }
        };
        VulkanResult.EnsureSuccess(vk.CreateImageView(device, &viewInfo, null, out _imageView), "vkCreateImageView(depth)");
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

    private Format SelectDepthFormat()
    {
        ReadOnlySpan<Format> candidates = [Format.D32Sfloat, Format.D24UnormS8Uint, Format.D16Unorm];
        const FormatFeatureFlags required = FormatFeatureFlags.DepthStencilAttachmentBit | FormatFeatureFlags.SampledImageBit;
        var vk = host.Vk;
        var physicalDevice = host.PhysicalDevice;
        foreach (var format in candidates)
        {
            FormatProperties properties = default;
            vk.GetPhysicalDeviceFormatProperties(physicalDevice, format, &properties);
            if ((properties.OptimalTilingFeatures & required) == required)
                return format;
        }
        throw new InvalidOperationException("No supported Vulkan depth attachment format was found.");
    }
}
