using Silk.NET.Vulkan;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Owns the half-resolution SSAO + contact-shadow (image A) and SSIL indirect-bounce (image B) compute targets.
/// </summary>
internal sealed unsafe class VulkanSsaoTargets(IVulkanPassHost host) : IDisposable
{
    private Image _imageA;
    private DeviceMemory _memoryA;
    private ImageView _viewA;
    private Image _imageB;
    private DeviceMemory _memoryB;
    private ImageView _viewB;

    public Image ImageA => _imageA;
    public ImageView ViewA => _viewA;
    public Image ImageB => _imageB;
    public ImageView ViewB => _viewB;
    public Extent2D CurrentExtent { get; private set; }

    // R: ambient occlusion, G: sun contact shadow (ssao.comp).
    // RGBA8 ensures mandatory Vulkan 1.3 StorageImageBit support.
    public const Format SsaoFormat = Format.R8G8B8A8Unorm;

    // RGB: half-resolution HDR screen-space indirect bounce radiance (SSIL).
    public const Format SsilFormat = Format.R16G16B16A16Sfloat;

    public void Create(Extent2D halfExtent)
    {
        CurrentExtent = halfExtent;
        VulkanPostProcessHelpers.CreateImage2D(
            host, halfExtent, SsaoFormat, 1,
            ImageUsageFlags.SampledBit | ImageUsageFlags.StorageBit,
            ImageAspectFlags.ColorBit, out _imageA, out _memoryA, out _viewA, "ssao A");
        VulkanPostProcessHelpers.CreateImage2D(
            host, halfExtent, SsilFormat, 1,
            ImageUsageFlags.SampledBit | ImageUsageFlags.StorageBit,
            ImageAspectFlags.ColorBit, out _imageB, out _memoryB, out _viewB, "ssil B");
    }

    public void Dispose() => Destroy();

    public void Destroy()
    {
        var vk = host.Vk;
        var device = host.Device;
        if (_viewB.Handle != 0) vk.DestroyImageView(device, _viewB, null);
        if (_imageB.Handle != 0) vk.DestroyImage(device, _imageB, null);
        if (_memoryB.Handle != 0) vk.FreeMemory(device, _memoryB, null);
        _viewB = default;
        _imageB = default;
        _memoryB = default;
        if (_viewA.Handle != 0) vk.DestroyImageView(device, _viewA, null);
        if (_imageA.Handle != 0) vk.DestroyImage(device, _imageA, null);
        if (_memoryA.Handle != 0) vk.FreeMemory(device, _memoryA, null);
        _viewA = default;
        _imageA = default;
        _memoryA = default;
        CurrentExtent = default;
    }
}
