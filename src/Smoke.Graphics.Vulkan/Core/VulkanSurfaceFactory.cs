using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.EXT;
using Silk.NET.Vulkan.Extensions.KHR;

namespace Smoke.Graphics.Vulkan;

/// <summary>Creates platform Vulkan presentation surfaces and selects swapchain present modes.</summary>
internal static unsafe class VulkanSurfaceFactory
{
    public static SurfaceKHR CreateSurface(
        VulkanSurfaceTarget target,
        Instance instance,
        KhrWin32Surface? win32SurfaceApi,
        ExtMetalSurface? metalSurfaceApi)
    {
        if (target.Kind == VulkanSurfaceKind.Metal)
        {
            var metalInfo = new MetalSurfaceCreateInfoEXT
            {
                SType = StructureType.MetalSurfaceCreateInfoExt,
                PLayer = (nint*)target.Handle
            };
            VulkanResult.EnsureSuccess(
                metalSurfaceApi!.CreateMetalSurface(instance, &metalInfo, null, out var metalSurface),
                "vkCreateMetalSurfaceEXT");
            return metalSurface;
        }

        var createInfo = new Win32SurfaceCreateInfoKHR
        {
            SType = StructureType.Win32SurfaceCreateInfoKhr,
            Hwnd = target.Handle,
            Hinstance = target.ModuleHandle
        };
        VulkanResult.EnsureSuccess(
            win32SurfaceApi!.CreateWin32Surface(instance, &createInfo, null, out var win32Surface),
            "vkCreateWin32SurfaceKHR");
        return win32Surface;
    }

    public static PresentModeKHR SelectPresentMode(
        KhrSurface surfaceApi,
        PhysicalDevice physicalDevice,
        SurfaceKHR surface,
        bool vsyncEnabled)
    {
        // FIFO is guaranteed by the Vulkan spec and is the only mode that truly paces presentation to VBlank,
        // avoiding unbounded 300+ FPS GPU saturation and Windows DWM composition starvation.
        if (vsyncEnabled)
            return PresentModeKHR.FifoKhr;

        uint count = 0;
        if (surfaceApi.GetPhysicalDeviceSurfacePresentModes(physicalDevice, surface, &count, null) != Result.Success || count == 0)
            return PresentModeKHR.FifoKhr;

        var modes = new PresentModeKHR[count];
        fixed (PresentModeKHR* ptr = modes)
        {
            if (surfaceApi.GetPhysicalDeviceSurfacePresentModes(physicalDevice, surface, &count, ptr) != Result.Success)
                return PresentModeKHR.FifoKhr;
        }

        foreach (var m in modes)
            if (m == PresentModeKHR.ImmediateKhr)
                return m;
        foreach (var m in modes)
            if (m == PresentModeKHR.MailboxKhr)
                return m;
        return PresentModeKHR.FifoKhr;
    }
}
