using Silk.NET.Core;
using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.EXT;
using Silk.NET.Vulkan.Extensions.KHR;
using Smoke.Graphics.Abstractions;
using System.Runtime.InteropServices;

namespace Smoke.Graphics.Vulkan;

internal readonly record struct VulkanDeviceCandidate(
    string DeviceName,
    Version NegotiatedApiVersion,
    bool SupportsRequiredFeatures,
    GraphicsHardwareCapabilities Capabilities);

internal readonly record struct VulkanPhysicalDeviceSelection(
    PhysicalDevice PhysicalDevice,
    uint GraphicsQueueFamily,
    uint PresentQueueFamily,
    uint TransferQueueFamily,
    bool HasDedicatedTransferQueue,
    bool HasDedicatedComputeQueue,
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
    int MaxBindlessTextures,
    bool HostImageCopySupported,
    bool HostImageCopyUseCore14,
    ImageLayout HostImageCopyDstLayout,
    VulkanPipelineCacheIdentity PipelineCacheIdentity,
    GraphicsHardwareCapabilities Capabilities,
    GraphicsHardwareAssessment HardwareAssessment);

/// <summary>
/// Enumerates physical devices, negotiates the Vulkan API version floor, scores adapters by class,
/// VRAM, API version, and optional capabilities, and produces a hardware capability assessment.
/// </summary>
internal static unsafe class VulkanPhysicalDeviceSelector
{
    internal readonly record struct ProbedAdapter(
        PhysicalDeviceProperties Properties,
        PhysicalDeviceMemoryProperties MemoryProperties,
        string Name,
        Version NegotiatedApiVersion,
        bool SupportsRequiredFeatures,
        string? MissingRequiredFeature,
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
        bool BindlessFeatureSupported,
        uint MaxBindlessSampledImages,
        bool HostImageCopySupported,
        bool HostImageCopyUseCore14,
        ImageLayout HostImageCopyDstLayout,
        GraphicsHardwareCapabilities Capabilities);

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
        (string Name, string MissingFeature)? bestMissingFeature = null;
        var bestScore = -1L;
        PhysicalDevice selectedDevice = default;
        uint selectedGraphicsFamily = 0;
        uint selectedPresentFamily = 0;
        uint selectedTransferFamily = 0;
        bool selectedDedicatedCompute = false;
        uint selectedTimestampBits = 0;
        float selectedTimestampPeriod = 0f;
        ProbedAdapter selectedProbe = default;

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
            var hasDedicatedCompute = false;
            for (uint familyIndex = 0; familyIndex < familyCount; familyIndex++)
            {
                var qFlags = families[familyIndex].QueueFlags;
                if ((qFlags & QueueFlags.GraphicsBit) != 0)
                    graphicsFamily = familyIndex;
                if ((qFlags & QueueFlags.ComputeBit) != 0 && (qFlags & QueueFlags.GraphicsBit) == 0)
                    hasDedicatedCompute = true;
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
            var hasDedicatedTransfer = transferFamily != graphicsFamily;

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

            var probe = ProbeAdapter(vk, candidate, in deviceProperties, name, negotiated, hasDedicatedTransfer, hasDedicatedCompute);
            if (!probe.SupportsRequiredFeatures)
            {
                bestMissingFeature ??= (name, probe.MissingRequiredFeature ?? "required Vulkan 1.3 features");
                continue;
            }

            var score = ScoreCandidate(new VulkanDeviceCandidate(
                probe.Name,
                probe.NegotiatedApiVersion,
                probe.SupportsRequiredFeatures,
                probe.Capabilities));
            if (score <= bestScore)
                continue;

            bestScore = score;
            selectedDevice = candidate;
            selectedGraphicsFamily = graphicsFamily;
            selectedPresentFamily = presentFamily;
            selectedTransferFamily = transferFamily;
            selectedDedicatedCompute = hasDedicatedCompute;
            selectedTimestampBits = families[graphicsFamily].TimestampValidBits;
            selectedTimestampPeriod = deviceProperties.Limits.TimestampPeriod;
            selectedProbe = probe;
        }

        if (bestScore >= 0)
        {
            var selectedCapabilities = selectedProbe.Capabilities;
            var selectedProperties = selectedProbe.Properties;
            var assessment = GraphicsHardwareTierEvaluator.Evaluate(in selectedCapabilities);
            var bindlessEnabled = selectedProbe.BindlessFeatureSupported && assessment.Limits.BindlessEnabled;
            var maxBindlessTextures = bindlessEnabled ? assessment.Limits.MaxBindlessTextures : 0;

            return new VulkanPhysicalDeviceSelection(
                selectedDevice,
                selectedGraphicsFamily,
                selectedPresentFamily,
                selectedTransferFamily,
                selectedTransferFamily != selectedGraphicsFamily,
                selectedDedicatedCompute,
                selectedTimestampBits,
                selectedTimestampPeriod,
                selectedProbe.Name,
                selectedCapabilities.IsDiscrete,
                selectedProbe.NegotiatedApiVersion,
                selectedProbe.MemoryProperties,
                selectedProbe.HostWritableDeviceMemory,
                selectedProbe.AnisotropyEnabled,
                selectedProbe.MaxAnisotropy,
                selectedProbe.BcCompressionEnabled,
                selectedProbe.MinUniformBufferOffsetAlignment,
                selectedProbe.DemoteToHelperInvocationEnabled,
                selectedProbe.PipelineCreationCacheControlEnabled,
                selectedProbe.MultiDrawIndirectEnabled,
                selectedProbe.ShaderDrawParametersEnabled,
                selectedProbe.DrawIndirectCountEnabled,
                bindlessEnabled,
                maxBindlessTextures,
                selectedProbe.HostImageCopySupported,
                selectedProbe.HostImageCopyUseCore14,
                selectedProbe.HostImageCopyDstLayout,
                VulkanPipelineCacheIdentity.FromProperties(in selectedProperties),
                selectedCapabilities,
                assessment);
        }

        if (bestMissingFeature is { } missing)
            throw new InvalidOperationException(
                $"Selected Vulkan device '{missing.Name}' does not support Vulkan 1.3 {missing.MissingFeature}.");
        if (bestBelowFloor is { } bestSeen)
            throw new InvalidOperationException(
                $"Vulkan {VulkanApiVersion.Floor} or newer is required, but the best version negotiated with a device that " +
                $"supports graphics and presentation is {bestSeen.Version} ('{bestSeen.Name}'; requested {requestedApiVersion}, " +
                $"loader {loaderApiVersion}). Update the GPU driver and Vulkan loader.");
        throw new InvalidOperationException("No Vulkan device supports graphics and presentation to the editor viewport.");
    }

    /// <summary>Probes a physical device for portable <see cref="GraphicsDeviceInfo"/> including capabilities.</summary>
    public static GraphicsDeviceInfo ProbeDeviceInfo(
        Vk vk,
        PhysicalDevice device,
        Version requestedApiVersion,
        Version loaderApiVersion)
    {
        var properties = vk.GetPhysicalDeviceProperties(device);
        byte* namePointer = properties.DeviceName;
        var name = Marshal.PtrToStringUTF8((nint)namePointer) ?? "Unknown Vulkan device";
        var apiMajor = (properties.ApiVersion >> 22) & 0x7f;
        var apiMinor = (properties.ApiVersion >> 12) & 0x3ff;
        var apiPatch = properties.ApiVersion & 0xfff;
        var negotiated = VulkanApiVersion.Negotiate(requestedApiVersion, loaderApiVersion,
            VulkanApiVersion.Unpack(properties.ApiVersion));

        var hasDedicatedTransfer = false;
        var hasDedicatedCompute = false;
        uint familyCount = 0;
        vk.GetPhysicalDeviceQueueFamilyProperties(device, &familyCount, null);
        if (familyCount > 0)
        {
            var families = new QueueFamilyProperties[familyCount];
            fixed (QueueFamilyProperties* familyPointer = families)
                vk.GetPhysicalDeviceQueueFamilyProperties(device, &familyCount, familyPointer);

            for (var i = 0; i < familyCount; i++)
            {
                var qFlags = families[i].QueueFlags;
                if ((qFlags & QueueFlags.GraphicsBit) != 0)
                    continue;
                if ((qFlags & QueueFlags.TransferBit) != 0)
                    hasDedicatedTransfer = true;
                if ((qFlags & QueueFlags.ComputeBit) != 0)
                    hasDedicatedCompute = true;
            }
        }

        GraphicsHardwareCapabilities? capabilities = null;
        if (negotiated >= VulkanApiVersion.Floor)
        {
            var probe = ProbeAdapter(vk, device, in properties, name, negotiated, hasDedicatedTransfer, hasDedicatedCompute);
            capabilities = probe.Capabilities;
        }
        else
        {
            PhysicalDeviceMemoryProperties memoryProperties = default;
            vk.GetPhysicalDeviceMemoryProperties(device, &memoryProperties);
            var features = vk.GetPhysicalDeviceFeatures(device);
            var featureFlags = GraphicsFeatureFlags.None;
            if (features.SamplerAnisotropy.Value != 0) featureFlags |= GraphicsFeatureFlags.SamplerAnisotropy;
            if (features.TextureCompressionBC.Value != 0) featureFlags |= GraphicsFeatureFlags.BcTextureCompression;
            if (features.MultiDrawIndirect.Value != 0) featureFlags |= GraphicsFeatureFlags.MultiDrawIndirect;
            if (hasDedicatedTransfer) featureFlags |= GraphicsFeatureFlags.DedicatedTransferQueue;
            if (hasDedicatedCompute) featureFlags |= GraphicsFeatureFlags.DedicatedComputeQueue;

            capabilities = new GraphicsHardwareCapabilities
            {
                AdapterType = MapAdapterType(properties.DeviceType),
                DeviceLocalMemoryBytes = ComputeDeviceLocalMemoryBytes(in memoryProperties),
                MaxImageDimension2D = properties.Limits.MaxImageDimension2D,
                MaxImageDimension3D = properties.Limits.MaxImageDimension3D,
                MaxMsaaSamples = ExtractMaxMsaaSamples(
                    properties.Limits.FramebufferColorSampleCounts & properties.Limits.FramebufferDepthSampleCounts),
                MaxBindlessSampledImages = 0,
                MaxSamplerAnisotropy = MathF.Max(1f, properties.Limits.MaxSamplerAnisotropy),
                HostWritableDeviceMemory = properties.DeviceType == PhysicalDeviceType.IntegratedGpu &&
                    HasHostWritableMainHeap(in memoryProperties),
                Features = featureFlags
            };
        }

        return new GraphicsDeviceInfo(
            name,
            $"{apiMajor}.{apiMinor}.{apiPatch}",
            properties.DeviceType == PhysicalDeviceType.DiscreteGpu)
        {
            VendorId = properties.VendorID,
            DeviceId = properties.DeviceID,
            DriverVersion = properties.DriverVersion,
            Capabilities = capabilities
        };
    }

    /// <summary>
    /// Scores a candidate Vulkan adapter. Returns -1 when the candidate does not meet the Vulkan 1.3 floor
    /// or required features. Discrete GPUs always outrank integrated GPUs, with VRAM, API version, and
    /// optional capabilities breaking ties within the same adapter class.
    /// </summary>
    internal static long ScoreCandidate(in VulkanDeviceCandidate candidate)
    {
        if (!candidate.SupportsRequiredFeatures || candidate.NegotiatedApiVersion < VulkanApiVersion.Floor)
            return -1L;

        var caps = candidate.Capabilities;
        var baseScore = caps.AdapterType switch
        {
            GraphicsAdapterType.DiscreteGpu => 400_000L,
            GraphicsAdapterType.IntegratedGpu => 300_000L,
            GraphicsAdapterType.VirtualGpu => 200_000L,
            GraphicsAdapterType.Cpu => 100_000L,
            _ => 10_000L
        };

        // Up to 64 GiB (65,536 MiB) capped so VRAM breaks ties within a device class without overriding class rank.
        var vramMiB = caps.DeviceLocalMemoryBytes / (1024UL * 1024UL);
        var vramBonus = (long)Math.Min(65_536UL, vramMiB);

        var apiMinorDelta = Math.Max(0, candidate.NegotiatedApiVersion.Minor - VulkanApiVersion.Floor.Minor);
        var apiBonus = apiMinorDelta * 2_000L;

        var featureBonus = 0L;
        if (caps.HasFeature(GraphicsFeatureFlags.BindlessDescriptors) &&
            caps.MaxBindlessSampledImages >= GraphicsHardwareTierEvaluator.MinBindlessTextures)
            featureBonus += 1_500L;
        if (caps.HasFeature(GraphicsFeatureFlags.MultiDrawIndirect) &&
            caps.HasFeature(GraphicsFeatureFlags.DrawIndirectCount) &&
            caps.HasFeature(GraphicsFeatureFlags.ShaderDrawParameters))
            featureBonus += 1_000L;
        if (caps.HasFeature(GraphicsFeatureFlags.DedicatedTransferQueue))
            featureBonus += 500L;
        if (caps.HasFeature(GraphicsFeatureFlags.DedicatedComputeQueue))
            featureBonus += 500L;
        if (caps.HasFeature(GraphicsFeatureFlags.HostImageCopy))
            featureBonus += 400L;
        if (caps.HasFeature(GraphicsFeatureFlags.BcTextureCompression))
            featureBonus += 300L;
        if (caps.HasFeature(GraphicsFeatureFlags.SamplerAnisotropy))
            featureBonus += 200L;

        return baseScore + vramBonus + apiBonus + featureBonus;
    }

    /// <summary>Returns the index of the highest-scoring eligible candidate, or -1 if none qualify.</summary>
    internal static int SelectBestCandidateIndex(ReadOnlySpan<VulkanDeviceCandidate> candidates)
    {
        var bestIndex = -1;
        var bestScore = -1L;
        for (var i = 0; i < candidates.Length; i++)
        {
            var score = ScoreCandidate(in candidates[i]);
            if (score > bestScore)
            {
                bestScore = score;
                bestIndex = i;
            }
        }
        return bestIndex;
    }

    /// <summary>
    /// Whether host-writable device-local memory comes from a unified main heap rather than a small BAR window.
    /// Integrated adapters (such as AMD APUs on WDDM) can expose a separate 256 MiB host-visible device-local window
    /// alongside a 256 MiB device-local heap; treating that small separate window as a unified main heap would cause
    /// static scene geometry to overflow the BAR heap's budget.
    /// </summary>
    public static bool HasHostWritableMainHeap(in PhysicalDeviceMemoryProperties memoryProperties)
    {
        const MemoryPropertyFlags required =
            MemoryPropertyFlags.DeviceLocalBit | MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit;
        const ulong smallSeparateBarCeilingBytes = 512UL * 1024UL * 1024UL;

        var largestDeviceHeap = ComputeDeviceLocalMemoryBytes(in memoryProperties);
        var deviceLocalOnlyHeapIndex = -1;
        for (var index = 0; index < memoryProperties.MemoryTypeCount; index++)
        {
            var type = memoryProperties.MemoryTypes[index];
            if ((type.PropertyFlags & MemoryPropertyFlags.DeviceLocalBit) != 0 &&
                (type.PropertyFlags & MemoryPropertyFlags.HostVisibleBit) == 0)
            {
                deviceLocalOnlyHeapIndex = (int)type.HeapIndex;
                break;
            }
        }

        for (var index = 0; index < memoryProperties.MemoryTypeCount; index++)
        {
            // Buffer allocation takes the first matching type, so only that type's heap matters.
            var type = memoryProperties.MemoryTypes[index];
            if ((type.PropertyFlags & required) == required)
            {
                var heapIndex = (int)type.HeapIndex;
                var heapSize = memoryProperties.MemoryHeaps[heapIndex].Size;
                if (heapSize < largestDeviceHeap)
                    return false;
                if (deviceLocalOnlyHeapIndex >= 0 && heapIndex != deviceLocalOnlyHeapIndex &&
                    heapSize <= smallSeparateBarCeilingBytes)
                    return false;
                return true;
            }
        }
        return false;
    }

    /// <summary>Returns the size in bytes of the largest device-local memory heap.</summary>
    public static ulong ComputeDeviceLocalMemoryBytes(in PhysicalDeviceMemoryProperties memoryProperties)
    {
        ulong largestDeviceHeap = 0;
        for (var index = 0; index < memoryProperties.MemoryHeapCount; index++)
        {
            var heap = memoryProperties.MemoryHeaps[index];
            if ((heap.Flags & MemoryHeapFlags.DeviceLocalBit) != 0)
                largestDeviceHeap = Math.Max(largestDeviceHeap, heap.Size);
        }
        return largestDeviceHeap;
    }

    internal static int ExtractMaxMsaaSamples(SampleCountFlags supported)
    {
        if ((supported & SampleCountFlags.Count8Bit) != 0)
            return 8;
        if ((supported & SampleCountFlags.Count4Bit) != 0)
            return 4;
        if ((supported & SampleCountFlags.Count2Bit) != 0)
            return 2;
        return 1;
    }

    internal static GraphicsAdapterType MapAdapterType(PhysicalDeviceType deviceType) => deviceType switch
    {
        PhysicalDeviceType.DiscreteGpu => GraphicsAdapterType.DiscreteGpu,
        PhysicalDeviceType.IntegratedGpu => GraphicsAdapterType.IntegratedGpu,
        PhysicalDeviceType.VirtualGpu => GraphicsAdapterType.VirtualGpu,
        PhysicalDeviceType.Cpu => GraphicsAdapterType.Cpu,
        _ => GraphicsAdapterType.Other
    };

    private static ProbedAdapter ProbeAdapter(
        Vk vk,
        PhysicalDevice device,
        in PhysicalDeviceProperties deviceProperties,
        string name,
        Version negotiatedVersion,
        bool hasDedicatedTransferQueue,
        bool hasDedicatedComputeQueue)
    {
        PhysicalDeviceMemoryProperties memoryProperties = default;
        vk.GetPhysicalDeviceMemoryProperties(device, &memoryProperties);
        var hostWritableDeviceMemory = deviceProperties.DeviceType == PhysicalDeviceType.IntegratedGpu &&
            HasHostWritableMainHeap(in memoryProperties);
        var features = vk.GetPhysicalDeviceFeatures(device);
        var anisotropyEnabled = features.SamplerAnisotropy.Value != 0;
        var maxAnisotropy = MathF.Max(1f, deviceProperties.Limits.MaxSamplerAnisotropy);
        var bcCompressionEnabled = features.TextureCompressionBC.Value != 0;
        var minUboAlignment = Math.Max(64UL, deviceProperties.Limits.MinUniformBufferOffsetAlignment);

        var useCore14HostImageCopy = negotiatedVersion >= VulkanApiVersion.Target;
        var hasExtHostImageCopy = !useCore14HostImageCopy &&
            VulkanInstanceExtensions.IsDeviceExtensionAvailable(vk, device, ExtHostImageCopy.ExtensionName);
        var hasMemoryBudget = VulkanInstanceExtensions.IsDeviceExtensionAvailable(vk, device, VulkanMemoryBudgetTracker.ExtensionName);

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
        vk.GetPhysicalDeviceFeatures2(device, &features2);

        string? missingRequired = null;
        if (vulkan13Features.DynamicRendering.Value == 0)
            missingRequired = "dynamicRendering";
        else if (vulkan13Features.Synchronization2.Value == 0)
            missingRequired = "synchronization2";
        else if (vulkan12Features.TimelineSemaphore.Value == 0)
            missingRequired = "timelineSemaphore";

        var demoteEnabled = vulkan13Features.ShaderDemoteToHelperInvocation.Value != 0;
        var pipelineCacheControlEnabled = vulkan13Features.PipelineCreationCacheControl.Value != 0;
        var multiDrawIndirectEnabled = features.MultiDrawIndirect.Value != 0;
        var shaderDrawParametersEnabled = vulkan11Features.ShaderDrawParameters.Value != 0;
        var drawIndirectCountEnabled = vulkan12Features.DrawIndirectCount.Value != 0;

        var bindlessFeatureSupported =
            vulkan12Features.DescriptorIndexing.Value != 0 &&
            vulkan12Features.ShaderSampledImageArrayNonUniformIndexing.Value != 0 &&
            vulkan12Features.DescriptorBindingSampledImageUpdateAfterBind.Value != 0 &&
            vulkan12Features.DescriptorBindingPartiallyBound.Value != 0 &&
            vulkan12Features.RuntimeDescriptorArray.Value != 0 &&
            shaderDrawParametersEnabled;

        uint maxBindlessSampledImages = 0;
        if (bindlessFeatureSupported)
        {
            var vk12Props = new PhysicalDeviceVulkan12Properties
            {
                SType = StructureType.PhysicalDeviceVulkan12Properties
            };
            var props2 = new PhysicalDeviceProperties2
            {
                SType = StructureType.PhysicalDeviceProperties2,
                PNext = &vk12Props
            };
            vk.GetPhysicalDeviceProperties2(device, &props2);
            maxBindlessSampledImages = Math.Min(
                vk12Props.MaxPerStageDescriptorUpdateAfterBindSampledImages,
                vk12Props.MaxDescriptorSetUpdateAfterBindSampledImages);
            // A combined image sampler consumes both descriptor budgets.
            maxBindlessSampledImages = Math.Min(maxBindlessSampledImages, Math.Min(
                vk12Props.MaxPerStageDescriptorUpdateAfterBindSamplers,
                vk12Props.MaxDescriptorSetUpdateAfterBindSamplers));
        }

        var hostImageCopyFeatureSupported = useCore14HostImageCopy
            ? vulkan14Features.HostImageCopy.Value != 0
            : hasExtHostImageCopy && hostImageCopyExtFeatures.HostImageCopy.Value != 0;
        var hostImageCopyDstLayout = ImageLayout.Undefined;
        var hostImageCopySupported = false;
        if (hostImageCopyFeatureSupported)
        {
            hostImageCopyDstLayout = QueryHostImageCopyDstLayout(vk, device, useCore14HostImageCopy);
            hostImageCopySupported = hostImageCopyDstLayout != ImageLayout.Undefined;
        }

        var featureFlags = GraphicsFeatureFlags.None;
        if (anisotropyEnabled) featureFlags |= GraphicsFeatureFlags.SamplerAnisotropy;
        if (bcCompressionEnabled) featureFlags |= GraphicsFeatureFlags.BcTextureCompression;
        if (bindlessFeatureSupported) featureFlags |= GraphicsFeatureFlags.BindlessDescriptors;
        if (multiDrawIndirectEnabled) featureFlags |= GraphicsFeatureFlags.MultiDrawIndirect;
        if (drawIndirectCountEnabled) featureFlags |= GraphicsFeatureFlags.DrawIndirectCount;
        if (hostImageCopySupported) featureFlags |= GraphicsFeatureFlags.HostImageCopy;
        if (hasDedicatedTransferQueue) featureFlags |= GraphicsFeatureFlags.DedicatedTransferQueue;
        if (hasDedicatedComputeQueue) featureFlags |= GraphicsFeatureFlags.DedicatedComputeQueue;
        if (pipelineCacheControlEnabled) featureFlags |= GraphicsFeatureFlags.PipelineCacheControl;
        if (hasMemoryBudget) featureFlags |= GraphicsFeatureFlags.MemoryBudgetQuery;
        if (demoteEnabled) featureFlags |= GraphicsFeatureFlags.ShaderDemoteToHelperInvocation;
        if (shaderDrawParametersEnabled) featureFlags |= GraphicsFeatureFlags.ShaderDrawParameters;

        var capabilities = new GraphicsHardwareCapabilities
        {
            AdapterType = MapAdapterType(deviceProperties.DeviceType),
            DeviceLocalMemoryBytes = ComputeDeviceLocalMemoryBytes(in memoryProperties),
            MaxImageDimension2D = deviceProperties.Limits.MaxImageDimension2D,
            MaxImageDimension3D = deviceProperties.Limits.MaxImageDimension3D,
            MaxMsaaSamples = ExtractMaxMsaaSamples(
                deviceProperties.Limits.FramebufferColorSampleCounts & deviceProperties.Limits.FramebufferDepthSampleCounts),
            MaxBindlessSampledImages = maxBindlessSampledImages,
            MaxSamplerAnisotropy = maxAnisotropy,
            HostWritableDeviceMemory = hostWritableDeviceMemory,
            Features = featureFlags
        };

        return new ProbedAdapter(
            deviceProperties,
            memoryProperties,
            name,
            negotiatedVersion,
            missingRequired is null,
            missingRequired,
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
            bindlessFeatureSupported,
            maxBindlessSampledImages,
            hostImageCopySupported,
            useCore14HostImageCopy,
            hostImageCopyDstLayout,
            capabilities);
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
