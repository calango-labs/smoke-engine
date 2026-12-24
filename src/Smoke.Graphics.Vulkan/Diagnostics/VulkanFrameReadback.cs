using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Manages host-visible swapchain readback and PNG screenshot capture for <see cref="VulkanViewportRenderer"/>.
/// </summary>
internal sealed unsafe class VulkanFrameReadback(IVulkanPassHost host)
{
    private GpuBuffer _buffer;
    private bool _requested;
    private bool _ready;

    public bool Enabled { get; set; }
    public bool IsRequested => _requested;

    public void Request()
    {
        if (!Enabled)
            throw new InvalidOperationException("Enable swapchain readback before requesting pixels.");
        _requested = true;
    }

    public void CompleteSubmission()
    {
        _ready = _requested;
        _requested = false;
    }

    public void RecordCopy(Image swapchainImage)
    {
        var vk = host.Vk;
        var extent = host.Extent;
        var commandBuffer = host.CommandBuffer;
        var byteCount = checked((int)extent.Width * (int)extent.Height * 4);
        if (_buffer.Handle.Handle == 0)
        {
            _buffer.ExcludeFromMeshUsage = true;
            host.CreateBuffer((ulong)byteCount, BufferUsageFlags.TransferDstBit,
                MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit, ref _buffer);
        }

        VulkanDynamicRendering.TransitionImageLayout2(
            vk,
            commandBuffer,
            swapchainImage,
            ImageAspectFlags.ColorBit,
            ImageLayout.PresentSrcKhr,
            ImageLayout.TransferSrcOptimal,
            PipelineStageFlags2.ColorAttachmentOutputBit,
            PipelineStageFlags2.TransferBit,
            AccessFlags2.ColorAttachmentWriteBit,
            AccessFlags2.TransferReadBit);

        var copy = new BufferImageCopy
        {
            ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            ImageExtent = new Extent3D(extent.Width, extent.Height, 1)
        };
        vk.CmdCopyImageToBuffer(commandBuffer, swapchainImage, ImageLayout.TransferSrcOptimal, _buffer.Handle, 1, &copy);

        var imageBarrier = new ImageMemoryBarrier2
        {
            SType = StructureType.ImageMemoryBarrier2,
            SrcStageMask = PipelineStageFlags2.TransferBit,
            SrcAccessMask = AccessFlags2.TransferReadBit,
            DstStageMask = PipelineStageFlags2.HostBit,
            DstAccessMask = AccessFlags2.None,
            OldLayout = ImageLayout.TransferSrcOptimal,
            NewLayout = ImageLayout.PresentSrcKhr,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Image = swapchainImage,
            SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1)
        };
        var hostBarrier = new MemoryBarrier2
        {
            SType = StructureType.MemoryBarrier2,
            SrcStageMask = PipelineStageFlags2.TransferBit,
            SrcAccessMask = AccessFlags2.TransferWriteBit,
            DstStageMask = PipelineStageFlags2.HostBit,
            DstAccessMask = AccessFlags2.HostReadBit
        };
        var dep = new DependencyInfo
        {
            SType = StructureType.DependencyInfo,
            MemoryBarrierCount = 1,
            PMemoryBarriers = &hostBarrier,
            ImageMemoryBarrierCount = 1,
            PImageMemoryBarriers = &imageBarrier
        };
        vk.CmdPipelineBarrier2(commandBuffer, &dep);
    }

    public byte[] ReadRgba()
    {
        if (!_ready)
            throw new InvalidOperationException("No readback was recorded for the last successful present.");

        host.WaitAllInFlightFences("vkWaitForFences(readback)");
        var vk = host.Vk;
        var device = host.Device;
        var extent = host.Extent;
        var bytes = new byte[checked((int)extent.Width * (int)extent.Height * 4)];
        void* mapped = null;
        VulkanResult.EnsureSuccess(
            vk.MapMemory(device, _buffer.Memory, 0, (ulong)bytes.Length, 0, &mapped),
            "vkMapMemory(readback)");
        try
        {
            new ReadOnlySpan<byte>(mapped, bytes.Length).CopyTo(bytes);
        }
        finally
        {
            vk.UnmapMemory(device, _buffer.Memory);
        }

        if (host.SurfaceFormat is Format.B8G8R8A8Srgb or Format.B8G8R8A8Unorm)
        {
            for (var offset = 0; offset < bytes.Length; offset += 4)
                (bytes[offset], bytes[offset + 2]) = (bytes[offset + 2], bytes[offset]);
        }

        return bytes;
    }

    public void SavePng(string filePath)
    {
        var pixels = ReadRgba();
        var extent = host.Extent;
        PngImageWriter.Write(filePath, pixels, (int)extent.Width, (int)extent.Height);
    }

    public void ReleaseBuffer()
    {
        host.DestroyBuffer(in _buffer);
        _buffer = default;
        _ready = false;
    }
}
