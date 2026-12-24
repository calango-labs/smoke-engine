using Silk.NET.Vulkan;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Owns the swapchain-sized HDR scene color image, optional MSAA resolved depth target,
/// and sampled depth view for Dynamic Rendering.
/// </summary>
internal sealed unsafe class VulkanHdrSceneTarget(IVulkanPassHost host)
{
    private Image _opaqueColor, _opaqueDepth;
    private ImageView _opaqueColorView, _opaqueDepthView;
    private DeviceMemory _opaqueColorMemory, _opaqueDepthMemory;
    public Image OpaqueColor => _opaqueColor;
    public Image OpaqueDepth => _opaqueDepth;
    public ImageView OpaqueColorView => _opaqueColorView;
    public ImageView OpaqueDepthView => _opaqueDepthView;

    public bool EnsureOpaqueScene(Format color, Format depth)
    {
        if (_opaqueDepthView.Handle != 0) return false;
        const ImageUsageFlags usage = ImageUsageFlags.TransferDstBit | ImageUsageFlags.SampledBit;
        VulkanPostProcessHelpers.CreateImage2D(host, host.MaxRenderExtent, color, 1, usage,
            ImageAspectFlags.ColorBit, out _opaqueColor, out _opaqueColorMemory, out _opaqueColorView, "water scene");
        VulkanPostProcessHelpers.CreateImage2D(host, host.MaxRenderExtent, depth, 1, usage,
            ImageAspectFlags.DepthBit, out _opaqueDepth, out _opaqueDepthMemory, out _opaqueDepthView, "water depth");
        return true;
    }

    private Image _hdrColorImage;
    private DeviceMemory _hdrColorMemory;
    private ImageView _hdrColorView;
    private Image _resolvedDepthImage;
    private DeviceMemory _resolvedDepthMemory;
    private ImageView _resolvedDepthAttachmentView;
    private ImageView _sceneDepthSampledView;

    public Image HdrColorImage => _hdrColorImage;
    public ImageView HdrColorView => _hdrColorView;
    public Image ResolvedDepthImage => _resolvedDepthImage;
    public ImageView ResolvedDepthAttachmentView => _resolvedDepthAttachmentView;
    public ImageView SceneDepthSampledView => _sceneDepthSampledView;

    public void CreateImages(Format hdrFormat, Format depthFormat, SampleCountFlags msaaSamples, Image depthImage)
    {
        var vk = host.Vk;
        var device = host.Device;
        var extent = host.MaxRenderExtent;

        VulkanPostProcessHelpers.CreateImage2D(
            host, extent, hdrFormat, 1,
            ImageUsageFlags.ColorAttachmentBit | ImageUsageFlags.SampledBit | ImageUsageFlags.TransferSrcBit,
            ImageAspectFlags.ColorBit, out _hdrColorImage, out _hdrColorMemory, out _hdrColorView, "hdr color");

        var depthFullAspect = VulkanDynamicRendering.GetDepthAspect(depthFormat);
        if (msaaSamples != SampleCountFlags.Count1Bit)
        {
            VulkanPostProcessHelpers.CreateImage2D(
                host, extent, depthFormat, 1,
                ImageUsageFlags.DepthStencilAttachmentBit | ImageUsageFlags.SampledBit | ImageUsageFlags.TransferSrcBit,
                depthFullAspect, out _resolvedDepthImage, out _resolvedDepthMemory, out _resolvedDepthAttachmentView, "resolved depth");
            var sampledViewInfo = new ImageViewCreateInfo
            {
                SType = StructureType.ImageViewCreateInfo,
                Image = _resolvedDepthImage,
                ViewType = ImageViewType.Type2D,
                Format = depthFormat,
                SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.DepthBit, 0, 1, 0, 1)
            };
            VulkanResult.EnsureSuccess(vk.CreateImageView(device, &sampledViewInfo, null, out _sceneDepthSampledView), "vkCreateImageView(resolved depth sampled)");
        }
        else
        {
            var sampledViewInfo = new ImageViewCreateInfo
            {
                SType = StructureType.ImageViewCreateInfo,
                Image = depthImage,
                ViewType = ImageViewType.Type2D,
                Format = depthFormat,
                SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.DepthBit, 0, 1, 0, 1)
            };
            VulkanResult.EnsureSuccess(vk.CreateImageView(device, &sampledViewInfo, null, out _sceneDepthSampledView), "vkCreateImageView(depth sampled)");
        }
    }

    public void Destroy()
    {
        var vk = host.Vk;
        var device = host.Device;
        if (_sceneDepthSampledView.Handle != 0) vk.DestroyImageView(device, _sceneDepthSampledView, null);
        _sceneDepthSampledView = default;
        if (_resolvedDepthAttachmentView.Handle != 0) vk.DestroyImageView(device, _resolvedDepthAttachmentView, null);
        if (_resolvedDepthImage.Handle != 0) vk.DestroyImage(device, _resolvedDepthImage, null);
        if (_resolvedDepthMemory.Handle != 0) vk.FreeMemory(device, _resolvedDepthMemory, null);
        _resolvedDepthAttachmentView = default;
        _resolvedDepthImage = default;
        _resolvedDepthMemory = default;
        if (_opaqueColorView.Handle != 0) vk.DestroyImageView(device, _opaqueColorView, null);
        if (_opaqueColor.Handle != 0) vk.DestroyImage(device, _opaqueColor, null);
        if (_opaqueColorMemory.Handle != 0) vk.FreeMemory(device, _opaqueColorMemory, null);
        if (_opaqueDepthView.Handle != 0) vk.DestroyImageView(device, _opaqueDepthView, null);
        if (_opaqueDepth.Handle != 0) vk.DestroyImage(device, _opaqueDepth, null);
        if (_opaqueDepthMemory.Handle != 0) vk.FreeMemory(device, _opaqueDepthMemory, null);
        _opaqueColor = _opaqueDepth = default;
        _opaqueColorView = _opaqueDepthView = default;
        _opaqueColorMemory = _opaqueDepthMemory = default;
        if (_hdrColorView.Handle != 0) vk.DestroyImageView(device, _hdrColorView, null);
        if (_hdrColorImage.Handle != 0) vk.DestroyImage(device, _hdrColorImage, null);
        if (_hdrColorMemory.Handle != 0) vk.FreeMemory(device, _hdrColorMemory, null);
        _hdrColorView = default;
        _hdrColorImage = default;
        _hdrColorMemory = default;
    }
}
