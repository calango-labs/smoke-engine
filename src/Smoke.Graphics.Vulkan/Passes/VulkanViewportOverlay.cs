using Silk.NET.Vulkan;

namespace Smoke.Graphics.Vulkan;

/// <summary>Vulkan resources exposed to optional render-pass overlays such as the editor diagnostics UI.</summary>
public readonly record struct VulkanViewportResources(
    Vk Vk,
    Device Device,
    PhysicalDevice PhysicalDevice,
    Queue GraphicsQueue,
    CommandPool CommandPool,
    RenderPass RenderPass,
    Format ColorFormat,
    Extent2D Extent,
    SampleCountFlags SampleCount = SampleCountFlags.Count1Bit);

public readonly record struct VulkanViewportFrame(
    float DeltaSeconds,
    string DeviceName,
    Extent2D Extent,
    int SceneDrawCalls,
    string MeshName,
    float CameraYaw,
    float CameraPitch,
    float CameraDistance,
    Version? ApiVersion = null);

/// <summary>Extension point for diagnostics and editor overlays rendered by the Vulkan viewport pass.</summary>
public interface IVulkanViewportOverlay : IDisposable
{
    void OnSwapchainChanging();
    void OnSwapchainCreated(in VulkanViewportResources resources);
    void BeginFrame(in VulkanViewportFrame frame);
    void RecordDrawCommands(CommandBuffer commandBuffer);
}
