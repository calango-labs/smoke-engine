using Silk.NET.Core;
using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.EXT;
using Silk.NET.Vulkan.Extensions.KHR;
using System.Runtime.InteropServices;

namespace Smoke.Graphics.Vulkan;

internal readonly record struct VulkanPhysicalDeviceSelection(
    PhysicalDevice PhysicalDevice,
    uint GraphicsQueueFamily,
    uint PresentQueueFamily,
    uint TransferQueueFamily,
    bool HasDedicatedTransferQueue,
    uint TimestampValidBits,
    float TimestampPeriod,
    string DeviceName,
    bool IsDiscrete,
    Version NegotiatedApiVersion,
    PhysicalDeviceMemoryProperties MemoryProperties,
    bool HostWritableDeviceMemory,
    bool AnisotropyEnabled,
    float MaxAnisotropy,
    bool BcCompressionEnabled,
    ulong MinUniformBufferOffsetAlignment,
    bool DemoteToHelperInvocationEnabled,
    bool PipelineCreationCacheControlEnabled,
    bool MultiDrawIndirectEnabled,
    bool ShaderDrawParametersEnabled,
    bool DrawIndirectCountEnabled,
    bool BindlessDescriptorsEnabled,
    bool HostImageCopySupported,
    bool HostImageCopyUseCore14,
    ImageLayout HostImageCopyDstLayout,
    VulkanPipelineCacheIdentity PipelineCacheIdentity);

/// <summary>
/// Enumerates physical devices, negotiates the Vulkan API version floor, scores discrete over
/// integrated adapters, and probes required hardware capabilities and limits.
/// </summary>
internal static unsafe class VulkanPhysicalDeviceSelector
{
    public static VulkanPhysicalDeviceSelection Select(
        Vk vk,
        Instance instance,
        KhrSurface surfaceApi,
        SurfaceKHR surface,
        Version requestedApiVersion,
        Version loaderApiVersion)
    {
        uint deviceCount = 0;
        VulkanResult.EnsureSuccess(vk.EnumeratePhysicalDevices(instance, &deviceCount, null), "vkEnumeratePhysicalDevices(count)");
        if (deviceCount == 0)
            throw new InvalidOperationException("No Vulkan physical devices were found.");

        var devices = new PhysicalDevice[deviceCount];
        fixed (PhysicalDevice* devicePointer = devices)
            VulkanResult.EnsureSuccess(vk.EnumeratePhysicalDevices(instance, &deviceCount, devicePointer), "vkEnumeratePhysicalDevices");

        (string Name, Version Version)? bestBelowFloor = null;
        var bestScore = -1;
        PhysicalDevice selectedDevice = default;
        uint selectedGraphicsFamily = 0;
        uint selectedPresentFamily = 0;
        uint selectedTransferFamily = 0;
        uint selectedTimestampBits = 0;
        float selectedTimestampPeriod = 0f;
        string selectedName = "";
        Version selectedVersion = VulkanApiVersion.Floor;

        for (var deviceIndex = 0; deviceIndex < deviceCount; deviceIndex++)
        {
            var candidate = devices[deviceIndex];
            uint familyCount = 0;
            vk.GetPhysicalDeviceQueueFamilyProperties(candidate, &familyCount, null);
            if (familyCount == 0)
                continue;

            var families = new QueueFamilyProperties[familyCount];
            fixed (QueueFamilyProperties* familyPointer = families)
                vk.GetPhysicalDeviceQueueFamilyProperties(candidate, &familyCount, familyPointer);

            var graphicsFamily = uint.MaxValue;
            var presentFamily = uint.MaxValue;
            var pureTransferFamily = uint.MaxValue;
            var nonGraphicsTransferFamily = uint.MaxValue;
            for (uint familyIndex = 0; familyIndex < familyCount; familyIndex++)
            {
                var qFlags = families[familyIndex].QueueFlags;
                if ((qFlags & QueueFlags.GraphicsBit) != 0)
                    graphicsFamily = familyIndex;
                if ((qFlags & QueueFlags.TransferBit) != 0 && (qFlags & QueueFlags.GraphicsBit) == 0)
                {
                    if ((qFlags & QueueFlags.ComputeBit) == 0)
                        pureTransferFamily = familyIndex;
                    else
                        nonGraphicsTransferFamily = familyIndex;
                }
                Bool32 supported = default;
                var supportResult = surfaceApi.GetPhysicalDeviceSurfaceSupport(candidate, familyIndex, surface, &supported);
                VulkanResult.EnsureSuccess(supportResult, "vkGetPhysicalDeviceSurfaceSupportKHR");
                if (supported.Value != 0)
                    presentFamily = familyIndex;
            }

            if (graphicsFamily == uint.MaxValue || presentFamily == uint.MaxValue)
                continue;

            var transferFamily = pureTransferFamily != uint.MaxValue
                ? pureTransferFamily
                : nonGraphicsTransferFamily != uint.MaxValue
                    ? nonGraphicsTransferFamily
                    : graphicsFamily;

            var deviceProperties = vk.GetPhysicalDeviceProperties(candidate);
            byte* deviceName = deviceProperties.DeviceName;
            var name = Marshal.PtrToStringUTF8((nint)deviceName) ?? "Unknown Vulkan device";
            var negotiated = VulkanApiVersion.Negotiate(requestedApiVersion, loaderApiVersion,
                VulkanApiVersion.Unpack(deviceProperties.ApiVersion));
            if (negotiated < VulkanApiVersion.Floor)
            {
                if (bestBelowFloor is not { } best || negotiated > best.Version)
                    bestBelowFloor = (name, negotiated);
                continue;
            }

            var score = deviceProperties.DeviceType switch
            {
                PhysicalDeviceType.DiscreteGpu => 4,
                PhysicalDeviceType.IntegratedGpu => 3,
                PhysicalDeviceType.VirtualGpu => 2,
                PhysicalDeviceType.Cpu => 1,
                _ => 0
            };
            if (score <= bestScore)
                continue;

            bestScore = score;
            selectedDevice = candidate;
            selectedGraphicsFamily = graphicsFamily;
            selectedPresentFamily = presentFamily;
            selectedTransferFamily = transferFamily;
            selectedTimestampBits = families[graphicsFamily].TimestampValidBits;
            selectedTimestampPeriod = deviceProperties.Limits.TimestampPeriod;
            selectedName = name;
            selectedVersion = negotiated;
        }

        if (bestScore >= 0)
        {
            PhysicalDeviceMemoryProperties memoryProperties = default;
            vk.GetPhysicalDeviceMemoryProperties(selectedDevice, &memoryProperties);
            var deviceProperties = vk.GetPhysicalDeviceProperties(selectedDevice);
            var hostWritableDeviceMemory = deviceProperties.DeviceType == PhysicalDeviceType.IntegratedGpu &&
                HasHostWritableMainHeap(in memoryProperties);
            var features = vk.GetPhysicalDeviceFeatures(selectedDevice);
            var anisotropyEnabled = features.SamplerAnisotropy.Value != 0;
            var maxAnisotropy = MathF.Max(1f, deviceProperties.Limits.MaxSamplerAnisotropy);
            var bcCompressionEnabled = features.TextureCompressionBC.Value != 0;
            var minUboAlignment = Math.Max(64UL, deviceProperties.Limits.MinUniformBufferOffsetAlignment);

            var useCore14HostImageCopy = selectedVersion >= VulkanApiVersion.Target;
            var hasExtHostImageCopy = !useCore14HostImageCopy &&
                VulkanInstanceExtensions.IsDeviceExtensionAvailable(vk, selectedDevice, ExtHostImageCopy.ExtensionName);

            var vulkan14Features = new PhysicalDeviceVulkan14Features
            {
                SType = StructureType.PhysicalDeviceVulkan14Features
            };
            var hostImageCopyExtFeatures = new PhysicalDeviceHostImageCopyFeaturesEXT
            {
                SType = StructureType.PhysicalDeviceHostImageCopyFeaturesExt
            };
            void* vulkan13Next = useCore14HostImageCopy
                ? &vulkan14Features
                : hasExtHostImageCopy
                    ? &hostImageCopyExtFeatures
                    : null;

            var vulkan13Features = new PhysicalDeviceVulkan13Features
            {
                SType = StructureType.PhysicalDeviceVulkan13Features,
                PNext = vulkan13Next
            };
            var vulkan12Features = new PhysicalDeviceVulkan12Features
            {
                SType = StructureType.PhysicalDeviceVulkan12Features,
                PNext = &vulkan13Features
            };
            var vulkan11Features = new PhysicalDeviceVulkan11Features
            {
                SType = StructureType.PhysicalDeviceVulkan11Features,
                PNext = &vulkan12Features
            };
            var features2 = new PhysicalDeviceFeatures2
            {
                SType = StructureType.PhysicalDeviceFeatures2,
                PNext = &vulkan11Features
            };
            vk.GetPhysicalDeviceFeatures2(selectedDevice, &features2);
            var demoteEnabled = vulkan13Features.ShaderDemoteToHelperInvocation.Value != 0;
            var pipelineCacheControlEnabled = vulkan13Features.PipelineCreationCacheControl.Value != 0;
            var dynamicRenderingEnabled = vulkan13Features.DynamicRendering.Value != 0;
            if (!dynamicRenderingEnabled)
                throw new InvalidOperationException($"Selected Vulkan device '{selectedName}' does not support Vulkan 1.3 dynamicRendering.");
            if (vulkan13Features.Synchronization2.Value == 0)
                throw new InvalidOperationException($"Selected Vulkan device '{selectedName}' does not support Vulkan 1.3 synchronization2.");

            var multiDrawIndirectEnabled = features.MultiDrawIndirect.Value != 0;
            var shaderDrawParametersEnabled = vulkan11Features.ShaderDrawParameters.Value != 0;
            var drawIndirectCountEnabled = vulkan12Features.DrawIndirectCount.Value != 0;
            if (vulkan12Features.TimelineSemaphore.Value == 0)
                throw new InvalidOperationException($"Selected Vulkan device '{selectedName}' does not support Vulkan 1.3 timelineSemaphore.");
            var bindlessDescriptorsEnabled =
                vulkan12Features.DescriptorIndexing.Value != 0 &&
                vulkan12Features.ShaderSampledImageArrayNonUniformIndexing.Value != 0 &&
                vulkan12Features.DescriptorBindingSampledImageUpdateAfterBind.Value != 0 &&
                vulkan12Features.DescriptorBindingPartiallyBound.Value != 0 &&
                vulkan12Features.RuntimeDescriptorArray.Value != 0 &&
                shaderDrawParametersEnabled;

            var hostImageCopyFeatureSupported = useCore14HostImageCopy
                ? vulkan14Features.HostImageCopy.Value != 0
                : hasExtHostImageCopy && hostImageCopyExtFeatures.HostImageCopy.Value != 0;
            var hostImageCopyDstLayout = ImageLayout.Undefined;
            var hostImageCopySupported = false;
            if (hostImageCopyFeatureSupported)
            {
                hostImageCopyDstLayout = QueryHostImageCopyDstLayout(vk, selectedDevice, useCore14HostImageCopy);
                hostImageCopySupported = hostImageCopyDstLayout != ImageLayout.Undefined;
            }

            return new VulkanPhysicalDeviceSelection(
                selectedDevice,
                selectedGraphicsFamily,
                selectedPresentFamily,
                selectedTransferFamily,
                selectedTransferFamily != selectedGraphicsFamily,
                selectedTimestampBits,
                selectedTimestampPeriod,
                selectedName,
                deviceProperties.DeviceType == PhysicalDeviceType.DiscreteGpu,
                selectedVersion,
                memoryProperties,
                hostWritableDeviceMemory,
                anisotropyEnabled,
                maxAnisotropy,
                bcCompressionEnabled,
                minUboAlignment,
                demoteEnabled,
                pipelineCacheControlEnabled,
                multiDrawIndirectEnabled,
                shaderDrawParametersEnabled,
                drawIndirectCountEnabled,
                bindlessDescriptorsEnabled,
                hostImageCopySupported,
                useCore14HostImageCopy,
                hostImageCopyDstLayout,
                VulkanPipelineCacheIdentity.FromProperties(in deviceProperties));
        }

        if (bestBelowFloor is { } bestSeen)
            throw new InvalidOperationException(
                $"Vulkan {VulkanApiVersion.Floor} or newer is required, but the best version negotiated with a device that " +
                $"supports graphics and presentation is {bestSeen.Version} ('{bestSeen.Name}'; requested {requestedApiVersion}, " +
                $"loader {loaderApiVersion}). Update the GPU driver and Vulkan loader.");
        throw new InvalidOperationException("No Vulkan device supports graphics and presentation to the editor viewport.");
    }

    /// <summary>
    /// Whether host-writable device-local memory comes from the largest device-local heap. Integrated adapters can instead
    /// expose a small window (commonly 256 MiB) beside the main heap, which scene geometry would exhaust.
    /// </summary>
    public static bool HasHostWritableMainHeap(in PhysicalDeviceMemoryProperties memoryProperties)
    {
        const MemoryPropertyFlags required =
            MemoryPropertyFlags.DeviceLocalBit | MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit;
        ulong largestDeviceHeap = 0;
        for (var index = 0; index < memoryProperties.MemoryHeapCount; index++)
        {
            var heap = memoryProperties.MemoryHeaps[index];
            if ((heap.Flags & MemoryHeapFlags.DeviceLocalBit) != 0)
                largestDeviceHeap = Math.Max(largestDeviceHeap, heap.Size);
        }
        for (var index = 0; index < memoryProperties.MemoryTypeCount; index++)
        {
            // Buffer allocation takes the first matching type, so only that type's heap matters.
            var type = memoryProperties.MemoryTypes[index];
            if ((type.PropertyFlags & required) == required)
                return memoryProperties.MemoryHeaps[(int)type.HeapIndex].Size >= largestDeviceHeap;
        }
        return false;
    }

    private static ImageLayout QueryHostImageCopyDstLayout(Vk vk, PhysicalDevice device, bool useCore14)
    {
        uint dstCount;
        uint srcCount;
        if (useCore14)
        {
            var props14 = new PhysicalDeviceVulkan14Properties { SType = StructureType.PhysicalDeviceVulkan14Properties };
            var props2 = new PhysicalDeviceProperties2 { SType = StructureType.PhysicalDeviceProperties2, PNext = &props14 };
            vk.GetPhysicalDeviceProperties2(device, &props2);
            srcCount = props14.CopySrcLayoutCount;
            dstCount = props14.CopyDstLayoutCount;
            if (dstCount == 0)
                return ImageLayout.Undefined;

            var srcLayouts = srcCount > 0 ? new ImageLayout[srcCount] : [];
            var dstLayouts = new ImageLayout[dstCount];
            fixed (ImageLayout* pSrc = srcLayouts)
            fixed (ImageLayout* pDst = dstLayouts)
            {
                props14.CopySrcLayoutCount = srcCount;
                props14.PCopySrcLayouts = srcCount > 0 ? pSrc : null;
                props14.CopyDstLayoutCount = dstCount;
                props14.PCopyDstLayouts = pDst;
                vk.GetPhysicalDeviceProperties2(device, &props2);
            }
            return SelectDstLayout(dstLayouts);
        }

        var propsExt = new PhysicalDeviceHostImageCopyPropertiesEXT { SType = StructureType.PhysicalDeviceHostImageCopyPropertiesExt };
        var props2Ext = new PhysicalDeviceProperties2 { SType = StructureType.PhysicalDeviceProperties2, PNext = &propsExt };
        vk.GetPhysicalDeviceProperties2(device, &props2Ext);
        srcCount = propsExt.CopySrcLayoutCount;
        dstCount = propsExt.CopyDstLayoutCount;
        if (dstCount == 0)
            return ImageLayout.Undefined;

        var extSrcLayouts = srcCount > 0 ? new ImageLayout[srcCount] : [];
        var extDstLayouts = new ImageLayout[dstCount];
        fixed (ImageLayout* pSrc = extSrcLayouts)
        fixed (ImageLayout* pDst = extDstLayouts)
        {
            propsExt.CopySrcLayoutCount = srcCount;
            propsExt.PCopySrcLayouts = srcCount > 0 ? pSrc : null;
            propsExt.CopyDstLayoutCount = dstCount;
            propsExt.PCopyDstLayouts = pDst;
            vk.GetPhysicalDeviceProperties2(device, &props2Ext);
        }
        return SelectDstLayout(extDstLayouts);

        static ImageLayout SelectDstLayout(ReadOnlySpan<ImageLayout> dstLayouts)
        {
            foreach (var layout in dstLayouts)
            {
                if (layout == ImageLayout.ShaderReadOnlyOptimal)
                    return ImageLayout.ShaderReadOnlyOptimal;
            }
            return ImageLayout.Undefined;
        }
    }
}
