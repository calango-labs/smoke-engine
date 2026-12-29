using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Manages host-visible swapchain readback and PNG screenshot capture for <see cref="VulkanViewportRenderer"/>.
/// Tracks request, command submission, GPU fence completion, captured frame index, extent, and format explicitly.
/// </summary>
internal sealed unsafe class VulkanFrameReadback(IVulkanPassHost host)
{
    private GpuBuffer _buffer;
    private bool _isSupported;
    private bool _enabled;
    private bool _requested;
    private bool _recordedCurrentSubmission;
    private bool _hasSubmittedCapture;
    private bool _captureCompletedOnGpu;
    private int _capturedFrameSlot;
    private ulong _capturedPresentedFrame;
    private Extent2D _capturedExtent;
    private Format _capturedSurfaceFormat;

    public bool IsSupported
    {
        get => _isSupported;
        set => _isSupported = value;
    }

    public bool Enabled
    {
        get => _enabled;
        set
        {
            _enabled = value;
            if (!value)
            {
                _requested = false;
                _recordedCurrentSubmission = false;
            }
        }
    }

    public bool IsRequested => _requested;

    public void Request()
    {
        if (!_enabled)
            throw new InvalidOperationException("Enable swapchain readback before requesting pixels.");
        _requested = true;
    }

    /// <summary>
    /// Called immediately after the host finishes waiting for <paramref name="frameSlot"/>'s in-flight fence,
    /// before resetting the fence for the new frame submission.
    /// </summary>
    public void BeginFrameSlot(int frameSlot)
    {
        if (_hasSubmittedCapture && _capturedFrameSlot == frameSlot)
            _captureCompletedOnGpu = true;
    }

    public void RecordCopy(Image swapchainImage)
    {
        var vk = host.Vk;
        var extent = host.Extent;
        var commandBuffer = host.CommandBuffer;
        var byteCount = checked((ulong)extent.Width * extent.Height * 4UL);

        // Prevent a GPU write-after-write race when a previous capture sits on a different frame slot still in flight.
        if (_hasSubmittedCapture && !_captureCompletedOnGpu && _capturedFrameSlot != host.FrameIndex)
            host.WaitForFrameSlot(_capturedFrameSlot, ulong.MaxValue, "vkWaitForFences(readback-overwrite)");

        if (_buffer.Handle.Handle != 0 && _buffer.RequestedBytes != byteCount)
            ReleaseBuffer();

        if (_buffer.Handle.Handle == 0)
        {
            _buffer.ExcludeFromMeshUsage = true;
            host.CreateBuffer(byteCount, BufferUsageFlags.TransferDstBit,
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

        _recordedCurrentSubmission = true;
        _hasSubmittedCapture = false;
        _captureCompletedOnGpu = false;
    }

    public void CancelPendingSubmission() => _recordedCurrentSubmission = false;

    public void CompleteSubmission(int frameSlot, ulong presentedFrameIndex, Extent2D extent, Format surfaceFormat)
    {
        if (!_recordedCurrentSubmission)
            return;

        _recordedCurrentSubmission = false;
        _requested = false;
        _hasSubmittedCapture = true;
        _captureCompletedOnGpu = false;
        _capturedFrameSlot = frameSlot;
        _capturedPresentedFrame = presentedFrameIndex;
        _capturedExtent = extent;
        _capturedSurfaceFormat = surfaceFormat;
    }

    public FrameReadbackState GetState()
    {
        if (_hasSubmittedCapture && !_captureCompletedOnGpu && host.IsFrameSlotCompleted(_capturedFrameSlot))
            _captureCompletedOnGpu = true;

        return new FrameReadbackState(
            _isSupported,
            _enabled,
            _requested,
            _hasSubmittedCapture,
            _hasSubmittedCapture && _captureCompletedOnGpu,
            _hasSubmittedCapture ? _capturedPresentedFrame : 0UL,
            _hasSubmittedCapture ? _capturedExtent.Width : 0u,
            _hasSubmittedCapture ? _capturedExtent.Height : 0u,
            _hasSubmittedCapture ? ToColorSpace(_capturedSurfaceFormat) : TextureColorSpace.Srgb);
    }

    public bool TryReadRgba(out RgbaTextureImage image, TimeSpan timeout)
    {
        if (!TryCopyBytes(timeout, out var bytes, out var extent, out var format))
        {
            image = default;
            return false;
        }

        image = new RgbaTextureImage(checked((int)extent.Width), checked((int)extent.Height), bytes, ToColorSpace(format));
        return true;
    }

    public byte[] ReadRgba(ulong presentedFrame)
    {
        if (_capturedPresentedFrame != presentedFrame || !TryCopyBytes(Timeout.InfiniteTimeSpan, out var bytes, out _, out _))
            throw new InvalidOperationException("No readback was recorded for the last successful present.");
        return bytes;
    }

    public void SavePng(string filePath, ulong presentedFrame)
    {
        if (_capturedPresentedFrame != presentedFrame || !TryCopyBytes(Timeout.InfiniteTimeSpan, out var bytes, out var extent, out _))
            throw new InvalidOperationException("No readback was recorded for the last successful present.");

        PngImageWriter.Write(filePath, bytes, checked((int)extent.Width), checked((int)extent.Height));
    }

    private bool TryCopyBytes(TimeSpan timeout, out byte[] bytes, out Extent2D extent, out Format format)
    {
        bytes = [];
        extent = default;
        format = Format.Undefined;

        if (!_hasSubmittedCapture || _buffer.Handle.Handle == 0 || _capturedExtent.Width == 0 || _capturedExtent.Height == 0)
            return false;

        if (!_captureCompletedOnGpu)
        {
            if (host.IsFrameSlotCompleted(_capturedFrameSlot))
            {
                _captureCompletedOnGpu = true;
            }
            else if (timeout <= TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
            {
                return false;
            }
            else
            {
                var timeoutNs = timeout == Timeout.InfiniteTimeSpan
                    ? ulong.MaxValue
                    : checked((ulong)timeout.Ticks * 100UL);
                if (!host.WaitForFrameSlot(_capturedFrameSlot, timeoutNs, "vkWaitForFences(readback)"))
                    return false;
                _captureCompletedOnGpu = true;
            }
        }

        var vk = host.Vk;
        var device = host.Device;
        extent = _capturedExtent;
        format = _capturedSurfaceFormat;
        bytes = new byte[checked((int)extent.Width * (int)extent.Height * 4)];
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

        if (format is Format.B8G8R8A8Srgb or Format.B8G8R8A8Unorm)
        {
            for (var offset = 0; offset < bytes.Length; offset += 4)
                (bytes[offset], bytes[offset + 2]) = (bytes[offset + 2], bytes[offset]);
        }

        return true;
    }

    public void ReleaseBuffer()
    {
        host.DestroyBuffer(in _buffer);
        _buffer = default;
        _recordedCurrentSubmission = false;
        _hasSubmittedCapture = false;
        _captureCompletedOnGpu = false;
        _capturedFrameSlot = 0;
        _capturedPresentedFrame = 0;
        _capturedExtent = default;
        _capturedSurfaceFormat = Format.Undefined;
    }

    private static TextureColorSpace ToColorSpace(Format format) =>
        format is Format.B8G8R8A8Unorm or Format.R8G8B8A8Unorm ? TextureColorSpace.Linear : TextureColorSpace.Srgb;
}
