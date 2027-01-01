using Silk.NET.Vulkan;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// The temporal anti-aliasing history images: two full-resolution images that alternate, one read as last
/// frame's result while the other is written (<see cref="VulkanTaaPass"/> tracks which one holds the history). The images
/// are RGBA16F: colour in rgb and each pixel's view depth in alpha, so the resolve can drop history where something moved or
/// came into view. A third image, <see cref="MotionBlurIndex"/>, holds the motion-blurred copy of the resolved frame.
/// </summary>
internal sealed unsafe class VulkanTaaTargets(IVulkanPassHost host) : IDisposable
{
    public const Format HistoryFormat = Format.R16G16B16A16Sfloat;

    /// <summary>Index of the motion-blurred image after the two history images.</summary>
    public const int MotionBlurIndex = 2;

    /// <summary>The history images and the motion-blurred one.</summary>
    public const int Count = 3;

    private readonly Image[] _images = new Image[Count];
    private readonly DeviceMemory[] _memories = new DeviceMemory[Count];
    private readonly ImageView[] _views = new ImageView[Count];

    public Image GetImage(int index) => _images[index];
    public ImageView GetView(int index) => _views[index];
    public Extent2D CurrentExtent { get; private set; }
    public Extent2D MotionBlurExtent { get; private set; }

    public void Create(Extent2D extent, Extent2D motionBlurExtent)
    {
        CurrentExtent = extent;
        MotionBlurExtent = motionBlurExtent;
        for (var k = 0; k < Count; k++)
        {
            VulkanPostProcessHelpers.CreateImage2D(
                host, k == MotionBlurIndex ? motionBlurExtent : extent, HistoryFormat, 1,
                ImageUsageFlags.ColorAttachmentBit | ImageUsageFlags.SampledBit | ImageUsageFlags.StorageBit,
                ImageAspectFlags.ColorBit, out _images[k], out _memories[k], out _views[k],
                k == MotionBlurIndex ? "motion blur" : "taa history");
        }
    }

    public void Dispose() => Destroy();

    public void Destroy()
    {
        var vk = host.Vk;
        var device = host.Device;
        for (var k = 0; k < Count; k++)
        {
            if (_views[k].Handle != 0) vk.DestroyImageView(device, _views[k], null);
            if (_images[k].Handle != 0) vk.DestroyImage(device, _images[k], null);
            if (_memories[k].Handle != 0) vk.FreeMemory(device, _memories[k], null);
            _views[k] = default;
            _images[k] = default;
            _memories[k] = default;
        }
        CurrentExtent = default;
        MotionBlurExtent = default;
    }
}
