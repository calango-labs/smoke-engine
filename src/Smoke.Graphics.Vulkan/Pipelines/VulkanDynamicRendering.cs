using Silk.NET.Vulkan;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Shared Vulkan 1.3 Dynamic Rendering (<c>vkCmdBeginRendering</c>) and image layout barrier helpers.
/// </summary>
internal static unsafe class VulkanDynamicRendering
{
    public static bool HasStencil(Format depthFormat) =>
        depthFormat is Format.D24UnormS8Uint or Format.D32SfloatS8Uint;

    public static Format GetStencilFormat(Format depthFormat) =>
        HasStencil(depthFormat) ? depthFormat : Format.Undefined;

    public static ImageAspectFlags GetDepthAspect(Format depthFormat) =>
        HasStencil(depthFormat) ? ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit : ImageAspectFlags.DepthBit;

    public static void TransitionImageLayout2(
        Vk vk,
        CommandBuffer cmd,
        Image image,
        ImageAspectFlags aspect,
        ImageLayout oldLayout,
        ImageLayout newLayout,
        PipelineStageFlags2 srcStage,
        PipelineStageFlags2 dstStage,
        AccessFlags2 srcAccess,
        AccessFlags2 dstAccess,
        uint baseMipLevel = 0,
        uint levelCount = 1,
        uint baseArrayLayer = 0,
        uint layerCount = 1)
    {
        var barrier = new ImageMemoryBarrier2
        {
            SType = StructureType.ImageMemoryBarrier2,
            SrcStageMask = srcStage,
            SrcAccessMask = srcAccess,
            DstStageMask = dstStage,
            DstAccessMask = dstAccess,
            OldLayout = oldLayout,
            NewLayout = newLayout,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Image = image,
            SubresourceRange = new ImageSubresourceRange(aspect, baseMipLevel, levelCount, baseArrayLayer, layerCount)
        };
        var dependency = new DependencyInfo
        {
            SType = StructureType.DependencyInfo,
            ImageMemoryBarrierCount = 1,
            PImageMemoryBarriers = &barrier
        };
        vk.CmdPipelineBarrier2(cmd, &dependency);
    }

    public static void MemoryBarrier2(
        Vk vk,
        CommandBuffer cmd,
        PipelineStageFlags2 srcStage,
        AccessFlags2 srcAccess,
        PipelineStageFlags2 dstStage,
        AccessFlags2 dstAccess)
    {
        var barrier = new MemoryBarrier2
        {
            SType = StructureType.MemoryBarrier2,
            SrcStageMask = srcStage,
            SrcAccessMask = srcAccess,
            DstStageMask = dstStage,
            DstAccessMask = dstAccess
        };
        var dependency = new DependencyInfo
        {
            SType = StructureType.DependencyInfo,
            MemoryBarrierCount = 1,
            PMemoryBarriers = &barrier
        };
        vk.CmdPipelineBarrier2(cmd, &dependency);
    }

    public static void BeginColorRendering(
        Vk vk,
        CommandBuffer cmd,
        ImageView colorView,
        Extent2D extent,
        AttachmentLoadOp loadOp,
        ClearColorValue clearColor = default,
        AttachmentStoreOp storeOp = AttachmentStoreOp.Store)
    {
        var colorAttachment = new RenderingAttachmentInfo
        {
            SType = StructureType.RenderingAttachmentInfo,
            ImageView = colorView,
            ImageLayout = ImageLayout.ColorAttachmentOptimal,
            LoadOp = loadOp,
            StoreOp = storeOp,
            ClearValue = new ClearValue { Color = clearColor }
        };
        var renderingInfo = new RenderingInfo
        {
            SType = StructureType.RenderingInfo,
            RenderArea = new Rect2D { Offset = new Offset2D(0, 0), Extent = extent },
            LayerCount = 1,
            ColorAttachmentCount = 1,
            PColorAttachments = &colorAttachment
        };
        vk.CmdBeginRendering(cmd, &renderingInfo);
    }

    public static void BeginDepthRendering(
        Vk vk,
        CommandBuffer cmd,
        ImageView depthView,
        Extent2D extent,
        AttachmentLoadOp loadOp,
        float clearDepth = 1f,
        bool includeStencil = false,
        AttachmentStoreOp storeOp = AttachmentStoreOp.Store)
    {
        var depthAttachment = new RenderingAttachmentInfo
        {
            SType = StructureType.RenderingAttachmentInfo,
            ImageView = depthView,
            ImageLayout = ImageLayout.DepthStencilAttachmentOptimal,
            LoadOp = loadOp,
            StoreOp = storeOp,
            ClearValue = new ClearValue { DepthStencil = new ClearDepthStencilValue(clearDepth, 0) }
        };
        var renderingInfo = new RenderingInfo
        {
            SType = StructureType.RenderingInfo,
            RenderArea = new Rect2D { Offset = new Offset2D(0, 0), Extent = extent },
            LayerCount = 1,
            ColorAttachmentCount = 0,
            PColorAttachments = null,
            PDepthAttachment = &depthAttachment,
            PStencilAttachment = includeStencil ? &depthAttachment : null
        };
        vk.CmdBeginRendering(cmd, &renderingInfo);
    }
}
