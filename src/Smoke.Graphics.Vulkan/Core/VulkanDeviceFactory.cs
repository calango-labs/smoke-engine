using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.EXT;
using Silk.NET.Vulkan.Extensions.KHR;

namespace Smoke.Graphics.Vulkan;

/// <summary>Creates the Vulkan logical device with required extensions, features, and graphics/present queues.</summary>
internal static unsafe class VulkanDeviceFactory
{
    public static Device CreateLogicalDevice(
        Vk vk,
        PhysicalDevice physicalDevice,
        uint graphicsQueueFamily,
        uint presentQueueFamily,
        uint transferQueueFamily,
        bool anisotropyEnabled,
        bool bcCompressionEnabled,
        bool demoteToHelperInvocationEnabled,
        bool pipelineCreationCacheControlEnabled,
        bool multiDrawIndirectEnabled,
        bool shaderDrawParametersEnabled,
        bool drawIndirectCountEnabled,
        bool bindlessDescriptorsEnabled,
        bool hostImageCopySupported,
        bool hostImageCopyUseCore14,
        VulkanMemoryBudgetTracker memoryBudget,
        out Queue graphicsQueue,
        out Queue presentQueue,
        out Queue transferQueue)
    {
        var priorities = stackalloc float[1] { 1f };
        var queueInfos = stackalloc DeviceQueueCreateInfo[3];
        queueInfos[0] = new DeviceQueueCreateInfo
        {
            SType = StructureType.DeviceQueueCreateInfo,
            QueueFamilyIndex = graphicsQueueFamily,
            QueueCount = 1,
            PQueuePriorities = priorities
        };
        var queueCount = 1u;
        if (presentQueueFamily != graphicsQueueFamily)
        {
            queueInfos[queueCount++] = new DeviceQueueCreateInfo
            {
                SType = StructureType.DeviceQueueCreateInfo,
                QueueFamilyIndex = presentQueueFamily,
                QueueCount = 1,
                PQueuePriorities = priorities
            };
        }
        if (transferQueueFamily != graphicsQueueFamily && transferQueueFamily != presentQueueFamily)
        {
            queueInfos[queueCount++] = new DeviceQueueCreateInfo
            {
                SType = StructureType.DeviceQueueCreateInfo,
                QueueFamilyIndex = transferQueueFamily,
                QueueCount = 1,
                PQueuePriorities = priorities
            };
        }

        var enableMemoryBudget = memoryBudget.ShouldEnableOnDevice(vk, physicalDevice);
        List<string> extensionNames = [KhrSwapchain.ExtensionName];
        if (enableMemoryBudget)
            extensionNames.Add(VulkanMemoryBudgetTracker.ExtensionName);
        if (hostImageCopySupported && !hostImageCopyUseCore14)
            extensionNames.Add(ExtHostImageCopy.ExtensionName);
        // Portability implementations such as MoltenVK require the subset extension whenever they expose it.
        if (VulkanInstanceExtensions.IsDeviceExtensionAvailable(vk, physicalDevice, VulkanInstanceExtensions.PortabilitySubset))
            extensionNames.Add(VulkanInstanceExtensions.PortabilitySubset);
        using var extensions = new Utf8NameList(extensionNames);
        var enabledFeatures = new PhysicalDeviceFeatures
        {
            SamplerAnisotropy = anisotropyEnabled,
            TextureCompressionBC = bcCompressionEnabled,
            MultiDrawIndirect = multiDrawIndirectEnabled
        };
        var vulkan14Features = new PhysicalDeviceVulkan14Features
        {
            SType = StructureType.PhysicalDeviceVulkan14Features,
            HostImageCopy = true
        };
        var hostImageCopyExtFeatures = new PhysicalDeviceHostImageCopyFeaturesEXT
        {
            SType = StructureType.PhysicalDeviceHostImageCopyFeaturesExt,
            HostImageCopy = true
        };
        void* vulkan13Next = hostImageCopySupported
            ? hostImageCopyUseCore14 ? &vulkan14Features : &hostImageCopyExtFeatures
            : null;
        var vulkan13Features = new PhysicalDeviceVulkan13Features
        {
            SType = StructureType.PhysicalDeviceVulkan13Features,
            PNext = vulkan13Next,
            ShaderDemoteToHelperInvocation = demoteToHelperInvocationEnabled,
            PipelineCreationCacheControl = pipelineCreationCacheControlEnabled,
            DynamicRendering = true,
            Synchronization2 = true
        };
        var vulkan12Features = new PhysicalDeviceVulkan12Features
        {
            SType = StructureType.PhysicalDeviceVulkan12Features,
            PNext = &vulkan13Features,
            DrawIndirectCount = drawIndirectCountEnabled,
            TimelineSemaphore = true,
            DescriptorIndexing = bindlessDescriptorsEnabled,
            ShaderSampledImageArrayNonUniformIndexing = bindlessDescriptorsEnabled,
            DescriptorBindingSampledImageUpdateAfterBind = bindlessDescriptorsEnabled,
            DescriptorBindingPartiallyBound = bindlessDescriptorsEnabled,
            RuntimeDescriptorArray = bindlessDescriptorsEnabled
        };
        var vulkan11Features = new PhysicalDeviceVulkan11Features
        {
            SType = StructureType.PhysicalDeviceVulkan11Features,
            PNext = &vulkan12Features,
            ShaderDrawParameters = shaderDrawParametersEnabled
        };
        var createInfo = new DeviceCreateInfo
        {
            SType = StructureType.DeviceCreateInfo,
            PNext = &vulkan11Features,
            QueueCreateInfoCount = queueCount,
            PQueueCreateInfos = queueInfos,
            EnabledExtensionCount = extensions.Count,
            PpEnabledExtensionNames = extensions.Pointer,
            PEnabledFeatures = &enabledFeatures
        };
        VulkanResult.EnsureSuccess(vk.CreateDevice(physicalDevice, &createInfo, null, out var device), "vkCreateDevice");
        memoryBudget.MarkEnabled(enableMemoryBudget);
        vk.GetDeviceQueue(device, graphicsQueueFamily, 0, out graphicsQueue);
        vk.GetDeviceQueue(device, presentQueueFamily, 0, out presentQueue);
        vk.GetDeviceQueue(device, transferQueueFamily, 0, out transferQueue);
        return device;
    }
}
