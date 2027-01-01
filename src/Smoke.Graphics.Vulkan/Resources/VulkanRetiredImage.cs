using Silk.NET.Vulkan;

namespace Smoke.Graphics.Vulkan;

/// <summary>An image that was replaced while submitted frames may still read it. Dispose it once they have completed.</summary>
internal sealed unsafe class VulkanRetiredImage(IVulkanPassHost host, Image image, DeviceMemory memory, ImageView[] views) : IDisposable
{
    public void Dispose()
    {
        foreach (var view in views)
        {
            if (view.Handle != 0)
                host.Vk.DestroyImageView(host.Device, view, null);
        }
        if (image.Handle != 0) host.Vk.DestroyImage(host.Device, image, null);
        if (memory.Handle != 0) host.Vk.FreeMemory(host.Device, memory, null);
        image = default;
        memory = default;
        views = [];
    }
}
