using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Zero-allocation Vulkan 1.3 <c>Synchronization2</c> render-graph barrier batcher backed by
/// <see cref="RenderGraphStateTracker"/>. Maps declarative <see cref="RenderGraphImageUsage"/> transitions
/// to exact <see cref="ImageMemoryBarrier2"/> structs and flushes them in a single <c>vkCmdPipelineBarrier2</c>.
/// </summary>
internal sealed unsafe class VulkanRenderGraph
{
    private readonly struct TrackedImage
    {
        public readonly Image Image;
        public readonly ImageAspectFlags Aspect;
        public readonly uint BaseMipLevel;
        public readonly uint LevelCount;
        public readonly uint BaseArrayLayer;
        public readonly uint LayerCount;

        public TrackedImage(Image image, ImageAspectFlags aspect, uint baseMipLevel, uint levelCount, uint baseArrayLayer, uint layerCount)
        {
            Image = image;
            Aspect = aspect;
            BaseMipLevel = baseMipLevel;
            LevelCount = levelCount;
            BaseArrayLayer = baseArrayLayer;
            LayerCount = layerCount;
        }
    }

    private readonly RenderGraphStateTracker _tracker = new();
    private readonly TrackedImage[] _images = new TrackedImage[RenderGraphStateTracker.DefaultMaxImages];
    private readonly ImageMemoryBarrier2[] _barrierScratch = new ImageMemoryBarrier2[RenderGraphStateTracker.DefaultMaxPendingTransitions];

    public void BeginFrame() => _tracker.BeginFrame();

    public RenderGraphImageHandle RegisterImage(
        Image image,
        ImageAspectFlags aspect,
        RenderGraphImageUsage initialUsage = RenderGraphImageUsage.Undefined,
        uint baseMipLevel = 0,
        uint levelCount = 1,
        uint baseArrayLayer = 0,
        uint layerCount = 1)
    {
        var handle = _tracker.RegisterImage(initialUsage);
        _images[handle.Index] = new TrackedImage(image, aspect, baseMipLevel, levelCount, baseArrayLayer, layerCount);
        return handle;
    }

    public bool DeclareUsage(RenderGraphImageHandle handle, RenderGraphImageUsage nextUsage) =>
        _tracker.DeclareUsage(handle, nextUsage);

    public void FlushBarriers(Vk vk, CommandBuffer cmd)
    {
        var transitions = _tracker.PendingTransitions;
        if (transitions.IsEmpty)
            return;

        for (var i = 0; i < transitions.Length; i++)
        {
            ref readonly var t = ref transitions[i];
            ref readonly var img = ref _images[t.Handle.Index];
            MapUsage(t.Previous, out var srcStage, out var srcAccess, out var oldLayout);
            MapUsage(t.Next, out var dstStage, out var dstAccess, out var newLayout);
            _barrierScratch[i] = new ImageMemoryBarrier2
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
                Image = img.Image,
                SubresourceRange = new ImageSubresourceRange(
                    img.Aspect, img.BaseMipLevel, img.LevelCount, img.BaseArrayLayer, img.LayerCount)
            };
        }

        fixed (ImageMemoryBarrier2* ptr = _barrierScratch)
        {
            var dependency = new DependencyInfo
            {
                SType = StructureType.DependencyInfo,
                ImageMemoryBarrierCount = (uint)transitions.Length,
                PImageMemoryBarriers = ptr
            };
            vk.CmdPipelineBarrier2(cmd, &dependency);
        }

        _tracker.ClearPending();
    }

    private static void MapUsage(
        RenderGraphImageUsage usage,
        out PipelineStageFlags2 stage,
        out AccessFlags2 access,
        out ImageLayout layout)
    {
        switch (usage)
        {
            case RenderGraphImageUsage.Undefined:
                stage = PipelineStageFlags2.ColorAttachmentOutputBit
                    | PipelineStageFlags2.EarlyFragmentTestsBit
                    | PipelineStageFlags2.LateFragmentTestsBit
                    | PipelineStageFlags2.FragmentShaderBit
                    | PipelineStageFlags2.ComputeShaderBit;
                access = AccessFlags2.None;
                layout = ImageLayout.Undefined;
                break;
            case RenderGraphImageUsage.ColorAttachmentWrite:
                stage = PipelineStageFlags2.ColorAttachmentOutputBit;
                // Blending and load operations read the attachment.
                access = AccessFlags2.ColorAttachmentReadBit | AccessFlags2.ColorAttachmentWriteBit;
                layout = ImageLayout.ColorAttachmentOptimal;
                break;
            case RenderGraphImageUsage.DepthStencilWrite:
                stage = PipelineStageFlags2.EarlyFragmentTestsBit | PipelineStageFlags2.LateFragmentTestsBit;
                access = AccessFlags2.DepthStencilAttachmentReadBit | AccessFlags2.DepthStencilAttachmentWriteBit;
                layout = ImageLayout.DepthStencilAttachmentOptimal;
                break;
            case RenderGraphImageUsage.DepthStencilReadOnly:
                stage = PipelineStageFlags2.EarlyFragmentTestsBit | PipelineStageFlags2.LateFragmentTestsBit | PipelineStageFlags2.FragmentShaderBit;
                access = AccessFlags2.DepthStencilAttachmentReadBit | AccessFlags2.ShaderSampledReadBit;
                layout = ImageLayout.DepthStencilReadOnlyOptimal;
                break;
            case RenderGraphImageUsage.FragmentShaderRead:
                stage = PipelineStageFlags2.FragmentShaderBit;
                access = AccessFlags2.ShaderSampledReadBit;
                layout = ImageLayout.ShaderReadOnlyOptimal;
                break;
            case RenderGraphImageUsage.ComputeShaderRead:
                stage = PipelineStageFlags2.ComputeShaderBit;
                access = AccessFlags2.ShaderSampledReadBit;
                layout = ImageLayout.ShaderReadOnlyOptimal;
                break;
            case RenderGraphImageUsage.ComputeShaderWrite:
                stage = PipelineStageFlags2.ComputeShaderBit;
                access = AccessFlags2.ShaderStorageWriteBit;
                layout = ImageLayout.General;
                break;
            case RenderGraphImageUsage.TransferSrc:
                stage = PipelineStageFlags2.TransferBit;
                access = AccessFlags2.TransferReadBit;
                layout = ImageLayout.TransferSrcOptimal;
                break;
            case RenderGraphImageUsage.TransferDst:
                stage = PipelineStageFlags2.TransferBit;
                access = AccessFlags2.TransferWriteBit;
                layout = ImageLayout.TransferDstOptimal;
                break;
            case RenderGraphImageUsage.PresentSrc:
                stage = PipelineStageFlags2.BottomOfPipeBit;
                access = AccessFlags2.None;
                layout = ImageLayout.PresentSrcKhr;
                break;
            case RenderGraphImageUsage.ShaderRead:
                stage = PipelineStageFlags2.FragmentShaderBit | PipelineStageFlags2.ComputeShaderBit;
                access = AccessFlags2.ShaderSampledReadBit;
                layout = ImageLayout.ShaderReadOnlyOptimal;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(usage), usage, null);
        }
    }
}
