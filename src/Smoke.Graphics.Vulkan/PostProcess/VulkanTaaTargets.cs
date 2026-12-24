using Silk.NET.Vulkan;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// The temporal anti-aliasing history images: two full-resolution images that alternate, one read as last
/// frame's result while the other is written (<see cref="VulkanTaaPass"/> tracks which one holds the history). The images
/// are RGBA16F: colour in rgb and each pixel's view depth in alpha, so the resolve can drop history where something moved or
/// came into view.
/// </summary>
internal sealed unsafe class VulkanTaaTargets(IVulkanPassHost host)
{
    public const Format HistoryFormat = Format.R16G16B16A16Sfloat;

    private readonly Image[] _images = new Image[2];
    private readonly DeviceMemory[] _memories = new DeviceMemory[2];
    private readonly ImageView[] _views = new ImageView[2];

    public Image GetImage(int index) => _images[index];
    public ImageView GetView(int index) => _views[index];
    public Extent2D CurrentExtent { get; private set; }

    public void Create(Extent2D extent)
    {
        CurrentExtent = extent;
        for (var k = 0; k < 2; k++)
        {
            VulkanPostProcessHelpers.CreateImage2D(
                host, extent, HistoryFormat, 1,
                ImageUsageFlags.ColorAttachmentBit | ImageUsageFlags.SampledBit | ImageUsageFlags.StorageBit,
                ImageAspectFlags.ColorBit, out _images[k], out _memories[k], out _views[k], "taa history");
        }
    }

    public void Destroy()
    {
        var vk = host.Vk;
        var device = host.Device;
        for (var k = 0; k < 2; k++)
        {
            if (_views[k].Handle != 0) vk.DestroyImageView(device, _views[k], null);
            if (_images[k].Handle != 0) vk.DestroyImage(device, _images[k], null);
            if (_memories[k].Handle != 0) vk.FreeMemory(device, _memories[k], null);
            _views[k] = default;
            _images[k] = default;
            _memories[k] = default;
        }
        CurrentExtent = default;
    }
}
