using Silk.NET.Vulkan;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Lazily owns the render-resolution linear <c>RGBA16F</c> intermediate target written by <c>dof.comp</c>
/// and consumed by bloom, FSR EASU, and <c>post.frag</c>. Remains unallocated unless Depth of Field is enabled.
/// </summary>
internal sealed unsafe class VulkanDofTarget(IVulkanPassHost host) : IDisposable
{
    private Image _image;
    private DeviceMemory _memory;
    private ImageView _view;

    public Image Image => _image;
    public ImageView View => _view;
    public Extent2D CurrentExtent { get; private set; }
    public bool IsCreated => _image.Handle != 0;

    public const Format TargetFormat = Format.R16G16B16A16Sfloat;

    public void Create(Extent2D renderExtent)
    {
        CurrentExtent = renderExtent;
        VulkanPostProcessHelpers.CreateImage2D(
            host, renderExtent, TargetFormat, 1,
            ImageUsageFlags.SampledBit | ImageUsageFlags.StorageBit,
            ImageAspectFlags.ColorBit, out _image, out _memory, out _view, "depth of field");
    }

    public void Dispose() => Destroy();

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
        CurrentExtent = default;
    }
}
