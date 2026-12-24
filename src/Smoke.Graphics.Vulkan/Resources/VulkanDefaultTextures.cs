using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;

namespace Smoke.Graphics.Vulkan;

internal delegate void RecordImageUploadCallback(
    CommandBuffer command,
    in RgbaTextureImage image,
    ref SampledImage target,
    List<GpuBuffer> staging,
    bool arrayView = false);

/// <summary>
/// Owns the four 1x1 fallback PBR textures (white sRGB, white linear, flat normal, black emissive)
/// shared across all scene materials.
/// </summary>
internal sealed unsafe class VulkanDefaultTextures(IVulkanPassHost host)
{
    private SampledImage _whiteSrgb;
    private SampledImage _whiteLinear;
    private SampledImage _flatNormal;
    private SampledImage _black;
    // One-layer 2D-array placeholder bound to the splat array slots of every material that does not use them.
    private SampledImage _array;

    public ImageView WhiteSrgbView => _whiteSrgb.View;
    public ImageView WhiteLinearView => _whiteLinear.View;
    public ImageView FlatNormalView => _flatNormal.View;
    public ImageView BlackView => _black.View;
    public ImageView ArrayView => _array.View;

    public void Create(RecordImageUploadCallback recordImageUpload)
    {
        var vk = host.Vk;
        var device = host.Device;
        var commandPool = host.CommandPool;
        var graphicsQueue = host.GraphicsQueue;
        var staging = new List<GpuBuffer>(4);
        CommandBuffer command = default;
        try
        {
            var allocateInfo = new CommandBufferAllocateInfo
            {
                SType = StructureType.CommandBufferAllocateInfo,
                CommandPool = commandPool,
                Level = CommandBufferLevel.Primary,
                CommandBufferCount = 1
            };
            VulkanResult.EnsureSuccess(
                vk.AllocateCommandBuffers(device, &allocateInfo, out command),
                "vkAllocateCommandBuffers(default textures)");

            var beginInfo = new CommandBufferBeginInfo
            {
                SType = StructureType.CommandBufferBeginInfo,
                Flags = CommandBufferUsageFlags.OneTimeSubmitBit
            };
            VulkanResult.EnsureSuccess(
                vk.BeginCommandBuffer(command, &beginInfo),
                "vkBeginCommandBuffer(default textures)");

            _whiteSrgb.ExcludeFromMeshUsage = true;
            _whiteLinear.ExcludeFromMeshUsage = true;
            _flatNormal.ExcludeFromMeshUsage = true;
            _black.ExcludeFromMeshUsage = true;
            _array.ExcludeFromMeshUsage = true;

            recordImageUpload(command, new RgbaTextureImage(1, 1, new byte[] { 255, 255, 255, 255 }, TextureColorSpace.Srgb), ref _whiteSrgb, staging);
            recordImageUpload(command, new RgbaTextureImage(1, 1, new byte[] { 255, 255, 255, 255 }, TextureColorSpace.Linear), ref _whiteLinear, staging);
            recordImageUpload(command, new RgbaTextureImage(1, 1, new byte[] { 128, 128, 255, 255 }, TextureColorSpace.Linear), ref _flatNormal, staging);
            recordImageUpload(command, new RgbaTextureImage(1, 1, new byte[] { 0, 0, 0, 255 }, TextureColorSpace.Linear), ref _black, staging);
            recordImageUpload(command, new RgbaTextureImage(1, 1, new byte[] { 255, 255, 255, 255 }, TextureColorSpace.Linear), ref _array, staging,
                arrayView: true);

            VulkanResult.EnsureSuccess(vk.EndCommandBuffer(command), "vkEndCommandBuffer(default textures)");
            var submit = new SubmitInfo
            {
                SType = StructureType.SubmitInfo,
                CommandBufferCount = 1,
                PCommandBuffers = &command
            };
            VulkanResult.EnsureSuccess(vk.QueueSubmit(graphicsQueue, 1, &submit, default), "vkQueueSubmit(default textures)");
            VulkanResult.EnsureSuccess(vk.QueueWaitIdle(graphicsQueue), "vkQueueWaitIdle(default textures)");
        }
        finally
        {
            if (command.Handle != 0)
                vk.FreeCommandBuffers(device, commandPool, 1, &command);
            foreach (var buffer in staging)
                host.DestroyBuffer(in buffer);
        }
    }

    public void DestroyAll()
    {
        host.DestroySampledImage(in _whiteSrgb);
        host.DestroySampledImage(in _whiteLinear);
        host.DestroySampledImage(in _flatNormal);
        host.DestroySampledImage(in _black);
        host.DestroySampledImage(in _array);
        _array = default;
        _whiteSrgb = default;
        _whiteLinear = default;
        _flatNormal = default;
        _black = default;
    }
}
