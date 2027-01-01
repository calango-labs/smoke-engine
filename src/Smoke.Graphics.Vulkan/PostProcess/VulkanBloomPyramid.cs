using Silk.NET.Vulkan;
using System.Numerics;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Owns the half-resolution bloom mip chain (image and per-mip views)
/// used for both HDR bloom and blurred menu backdrops.
/// </summary>
internal sealed unsafe class VulkanBloomPyramid(IVulkanPassHost host, int maxMips) : IDisposable
{
    private Extent2D _baseExtent;
    private int _mipCount;
    private Image _image;
    private DeviceMemory _memory;
    private readonly ImageView[] _mipViews = new ImageView[maxMips];

    public int MipCount => _mipCount;
    public Image Image => _image;
    public Extent2D CurrentExtent => _baseExtent;
    public ImageView GetMipView(int mip) => _mipViews[mip];

    public Extent2D GetMipExtent(int mipLevel) => new(
        Math.Max(1u, _baseExtent.Width >> mipLevel),
        Math.Max(1u, _baseExtent.Height >> mipLevel));

    public const Format BloomFormat = Format.R16G16B16A16Sfloat;

    public void Create(Extent2D halfExtent, Format hdrFormat)
    {
        _ = hdrFormat;
        _baseExtent = halfExtent;
        _mipCount = Math.Clamp(1 + (int)BitOperations.Log2(Math.Max(halfExtent.Width, halfExtent.Height)), 1, maxMips);

        VulkanPostProcessHelpers.CreateImage2D(
            host, halfExtent, BloomFormat, (uint)_mipCount,
            ImageUsageFlags.ColorAttachmentBit | ImageUsageFlags.SampledBit | ImageUsageFlags.StorageBit,
            ImageAspectFlags.ColorBit, out _image, out _memory, out _, "bloom", createDefaultView: false);

        var vk = host.Vk;
        var device = host.Device;
        for (var m = 0; m < _mipCount; m++)
        {
            var viewInfo = new ImageViewCreateInfo
            {
                SType = StructureType.ImageViewCreateInfo,
                Image = _image,
                ViewType = ImageViewType.Type2D,
                Format = BloomFormat,
                SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, (uint)m, 1, 0, 1)
            };
            VulkanResult.EnsureSuccess(vk.CreateImageView(device, &viewInfo, null, out _mipViews[m]), "vkCreateImageView(bloom mip)");
        }
    }

    public void Dispose() => Destroy();

    public void Destroy()
    {
        var vk = host.Vk;
        var device = host.Device;
        for (var i = 0; i < _mipViews.Length; i++)
        {
            if (_mipViews[i].Handle != 0) vk.DestroyImageView(device, _mipViews[i], null);
            _mipViews[i] = default;
        }
        if (_image.Handle != 0) vk.DestroyImage(device, _image, null);
        if (_memory.Handle != 0) vk.FreeMemory(device, _memory, null);
        _image = default;
        _memory = default;
        _mipCount = 0;
        _baseExtent = default;
    }
}
