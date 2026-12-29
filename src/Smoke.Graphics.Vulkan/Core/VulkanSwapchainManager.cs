using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.KHR;
using VkSemaphore = Silk.NET.Vulkan.Semaphore;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Creates and tears down Vulkan swapchains, swapchain image views, per-image render-finished semaphores,
/// and presentation framebuffers.
/// </summary>
internal static unsafe class VulkanSwapchainManager
{
    public static bool TryQuerySurfaceSetup(
        KhrSurface surfaceApi,
        PhysicalDevice physicalDevice,
        SurfaceKHR surface,
        uint requestedWidth,
        uint requestedHeight,
        out SurfaceCapabilitiesKHR capabilities,
        out Extent2D extent,
        out SurfaceFormatKHR selectedFormat)
    {
        capabilities = default;
        extent = default;
        selectedFormat = default;

        VulkanResult.EnsureSuccess(
            surfaceApi.GetPhysicalDeviceSurfaceCapabilities(physicalDevice, surface, out capabilities),
            "vkGetPhysicalDeviceSurfaceCapabilitiesKHR");
        extent = capabilities.CurrentExtent;
        if (extent.Width == uint.MaxValue)
        {
            extent.Width = Math.Clamp(requestedWidth, capabilities.MinImageExtent.Width, capabilities.MaxImageExtent.Width);
            extent.Height = Math.Clamp(requestedHeight, capabilities.MinImageExtent.Height, capabilities.MaxImageExtent.Height);
        }
        if (extent.Width == 0 || extent.Height == 0)
            return false;

        uint formatCount = 0;
        VulkanResult.EnsureSuccess(
            surfaceApi.GetPhysicalDeviceSurfaceFormats(physicalDevice, surface, &formatCount, null),
            "vkGetPhysicalDeviceSurfaceFormatsKHR(count)");
        if (formatCount == 0)
            throw new InvalidOperationException("The Vulkan surface does not report any formats.");
        var formats = stackalloc SurfaceFormatKHR[(int)formatCount];
        VulkanResult.EnsureSuccess(
            surfaceApi.GetPhysicalDeviceSurfaceFormats(physicalDevice, surface, &formatCount, formats),
            "vkGetPhysicalDeviceSurfaceFormatsKHR");
        selectedFormat = formats[0];
        for (var index = 0; index < formatCount; index++)
        {
            if (formats[index].Format == Format.B8G8R8A8Srgb && formats[index].ColorSpace == ColorSpaceKHR.SpaceSrgbNonlinearKhr)
            {
                selectedFormat = formats[index];
                break;
            }
        }
        return true;
    }

    public static bool IsSupportedReadbackFormat(Format format) =>
        format is Format.B8G8R8A8Srgb or Format.B8G8R8A8Unorm or Format.R8G8B8A8Srgb or Format.R8G8B8A8Unorm;

    public static bool SupportsFrameReadback(in SurfaceCapabilitiesKHR capabilities, Format format) =>
        (capabilities.SupportedUsageFlags & ImageUsageFlags.TransferSrcBit) != 0 && IsSupportedReadbackFormat(format);

    public static bool TryQueryReadbackSupport(KhrSurface surfaceApi, PhysicalDevice physicalDevice, SurfaceKHR surface)
    {
        VulkanResult.EnsureSuccess(
            surfaceApi.GetPhysicalDeviceSurfaceCapabilities(physicalDevice, surface, out var capabilities),
            "vkGetPhysicalDeviceSurfaceCapabilitiesKHR");
        uint formatCount = 0;
        VulkanResult.EnsureSuccess(
            surfaceApi.GetPhysicalDeviceSurfaceFormats(physicalDevice, surface, &formatCount, null),
            "vkGetPhysicalDeviceSurfaceFormatsKHR(count)");
        if (formatCount == 0)
            return false;
        var formats = stackalloc SurfaceFormatKHR[(int)formatCount];
        VulkanResult.EnsureSuccess(
            surfaceApi.GetPhysicalDeviceSurfaceFormats(physicalDevice, surface, &formatCount, formats),
            "vkGetPhysicalDeviceSurfaceFormatsKHR");
        var selectedFormat = formats[0];
        for (var index = 0; index < formatCount; index++)
        {
            if (formats[index].Format == Format.B8G8R8A8Srgb && formats[index].ColorSpace == ColorSpaceKHR.SpaceSrgbNonlinearKhr)
            {
                selectedFormat = formats[index];
                break;
            }
        }
        return SupportsFrameReadback(in capabilities, selectedFormat.Format);
    }

    public static SwapchainKHR CreateSwapchain(
        KhrSwapchain swapchainApi,
        Device device,
        SurfaceKHR surface,
        in SurfaceCapabilitiesKHR capabilities,
        in SurfaceFormatKHR selectedFormat,
        Extent2D extent,
        uint graphicsQueueFamily,
        uint presentQueueFamily,
        PresentModeKHR presentMode,
        bool frameReadbackEnabled,
        out Image[] images)
    {
        var imageCount = capabilities.MinImageCount + 1;
        if (capabilities.MaxImageCount > 0 && imageCount > capabilities.MaxImageCount)
            imageCount = capabilities.MaxImageCount;
        var queueFamilies = stackalloc uint[2] { graphicsQueueFamily, presentQueueFamily };
        var imageUsage = ImageUsageFlags.ColorAttachmentBit;
        if (frameReadbackEnabled)
        {
            if (!SupportsFrameReadback(in capabilities, selectedFormat.Format))
                throw new NotSupportedException("Frame readback requires a transferable RGBA8 or BGRA8 swapchain.");
            imageUsage |= ImageUsageFlags.TransferSrcBit;
        }
        var createInfo = new SwapchainCreateInfoKHR
        {
            SType = StructureType.SwapchainCreateInfoKhr,
            Surface = surface,
            MinImageCount = imageCount,
            ImageFormat = selectedFormat.Format,
            ImageColorSpace = selectedFormat.ColorSpace,
            ImageExtent = extent,
            ImageArrayLayers = 1,
            ImageUsage = imageUsage,
            ImageSharingMode = graphicsQueueFamily == presentQueueFamily ? SharingMode.Exclusive : SharingMode.Concurrent,
            QueueFamilyIndexCount = graphicsQueueFamily == presentQueueFamily ? 0u : 2u,
            PQueueFamilyIndices = graphicsQueueFamily == presentQueueFamily ? null : queueFamilies,
            PreTransform = capabilities.CurrentTransform,
            CompositeAlpha = CompositeAlphaFlagsKHR.OpaqueBitKhr,
            PresentMode = presentMode,
            Clipped = !frameReadbackEnabled
        };
        VulkanResult.EnsureSuccess(swapchainApi.CreateSwapchain(device, &createInfo, null, out var swapchain), "vkCreateSwapchainKHR");
        uint swapchainImageCount = 0;
        VulkanResult.EnsureSuccess(swapchainApi.GetSwapchainImages(device, swapchain, &swapchainImageCount, null), "vkGetSwapchainImagesKHR(count)");
        images = new Image[swapchainImageCount];
        fixed (Image* imagePointer = images)
            VulkanResult.EnsureSuccess(swapchainApi.GetSwapchainImages(device, swapchain, &swapchainImageCount, imagePointer), "vkGetSwapchainImagesKHR");
        return swapchain;
    }

    public static VkSemaphore[] CreateRenderFinishedSemaphores(Vk vk, Device device, int count)
    {
        var semaphores = new VkSemaphore[count];
        var createInfo = new SemaphoreCreateInfo { SType = StructureType.SemaphoreCreateInfo };
        for (var index = 0; index < count; index++)
            VulkanResult.EnsureSuccess(vk.CreateSemaphore(device, &createInfo, null, out semaphores[index]), "vkCreateSemaphore(render finished)");
        return semaphores;
    }

    public static ImageView[] CreateImageViews(Vk vk, Device device, ReadOnlySpan<Image> images, Format surfaceFormat)
    {
        var views = new ImageView[images.Length];
        for (var index = 0; index < images.Length; index++)
        {
            var createInfo = new ImageViewCreateInfo
            {
                SType = StructureType.ImageViewCreateInfo,
                Image = images[index],
                ViewType = ImageViewType.Type2D,
                Format = surfaceFormat,
                Components = new ComponentMapping
                {
                    R = ComponentSwizzle.Identity,
                    G = ComponentSwizzle.Identity,
                    B = ComponentSwizzle.Identity,
                    A = ComponentSwizzle.Identity
                },
                SubresourceRange = new ImageSubresourceRange
                {
                    AspectMask = ImageAspectFlags.ColorBit,
                    BaseMipLevel = 0,
                    LevelCount = 1,
                    BaseArrayLayer = 0,
                    LayerCount = 1
                }
            };
            VulkanResult.EnsureSuccess(vk.CreateImageView(device, &createInfo, null, out views[index]), "vkCreateImageView");
        }
        return views;
    }
}
