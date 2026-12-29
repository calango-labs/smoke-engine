using System.Globalization;
using System.Text;

namespace Smoke.Graphics.Abstractions;

/// <summary>Hardware class of a graphics adapter, ordered from lowest to highest capability.</summary>
public enum GraphicsAdapterType : byte
{
    Other = 0,
    Cpu = 1,
    VirtualGpu = 2,
    IntegratedGpu = 3,
    DiscreteGpu = 4
}

/// <summary>Optional GPU features probed at device selection time.</summary>
[Flags]
public enum GraphicsFeatureFlags : uint
{
    None = 0,
    SamplerAnisotropy = 1u << 0,
    BcTextureCompression = 1u << 1,
    BindlessDescriptors = 1u << 2,
    MultiDrawIndirect = 1u << 3,
    DrawIndirectCount = 1u << 4,
    HostImageCopy = 1u << 5,
    DedicatedTransferQueue = 1u << 6,
    DedicatedComputeQueue = 1u << 7,
    PipelineCacheControl = 1u << 8,
    MemoryBudgetQuery = 1u << 9,
    ShaderDemoteToHelperInvocation = 1u << 10,
    ShaderDrawParameters = 1u << 11
}

/// <summary>Portable snapshot of a graphics adapter's hardware limits and optional features.</summary>
public readonly record struct GraphicsHardwareCapabilities
{
    public GraphicsAdapterType AdapterType { get; init; }
    public ulong DeviceLocalMemoryBytes { get; init; }
    public uint MaxImageDimension2D { get; init; }
    public uint MaxImageDimension3D { get; init; }
    public int MaxMsaaSamples { get; init; }
    public uint MaxBindlessSampledImages { get; init; }
    public float MaxSamplerAnisotropy { get; init; }
    public bool HostWritableDeviceMemory { get; init; }
    public GraphicsFeatureFlags Features { get; init; }

    public bool IsDiscrete => AdapterType == GraphicsAdapterType.DiscreteGpu;
    public double DeviceLocalMemoryGiB => DeviceLocalMemoryBytes / (1024.0 * 1024.0 * 1024.0);
    public bool HasFeature(GraphicsFeatureFlags flag) => (Features & flag) == flag;
}

/// <summary>Category of automatic degradation or clamp applied for hardware resilience.</summary>
public enum GraphicsFeatureFallbackKind : byte
{
    ShadowResolutionClamped = 0,
    ShadowCascadesClamped = 1,
    MsaaSamplesClamped = 2,
    BindlessDisabled = 3,
    BindlessCapacityClamped = 4,
    HostImageCopyUnavailable = 5,
    GpuDrivenCullingDisabled = 6,
    VolumetricCloudsDegraded = 7,
    VolumetricCloudsDisabled = 8,
    VolumetricFogDisabled = 9,
    AnisotropyDisabled = 10,
    BcCompressionUnavailable = 11,
    RenderScaleReduced = 12
}

/// <summary>Diagnostic entry explaining one automatic feature degradation or hardware limit clamp.</summary>
public readonly record struct GraphicsFeatureFallback(GraphicsFeatureFallbackKind Kind, string Reason);

/// <summary>Hardware-safe rendering limits derived from a <see cref="GraphicsHardwareCapabilities"/> snapshot.</summary>
public readonly record struct GraphicsHardwareLimits(
    GraphicsQualityLevel RecommendedTier,
    int MaxShadowMapSize,
    int MaxShadowCascades,
    int MaxMsaaSamples,
    int MaxBindlessTextures,
    bool BindlessEnabled,
    bool HostImageCopyEnabled,
    bool GpuDrivenCullingEnabled,
    bool VolumetricFogAllowed,
    VolumetricCloudQuality? MaxVolumetricCloudQuality,
    float RecommendedRenderScale);

/// <summary>Complete hardware tier classification, safe limits, and fallback diagnostics for an adapter.</summary>
public sealed record GraphicsHardwareAssessment(
    GraphicsHardwareCapabilities Capabilities,
    GraphicsQualityLevel RecommendedTier,
    string TierReason,
    GraphicsHardwareLimits Limits,
    IReadOnlyList<GraphicsFeatureFallback> Fallbacks)
{
    public bool HasFallback(GraphicsFeatureFallbackKind kind)
    {
        for (var i = 0; i < Fallbacks.Count; i++)
        {
            if (Fallbacks[i].Kind == kind)
                return true;
        }
        return false;
    }

    /// <summary>Formats a concise multi-line diagnostic summary of the chosen tier, limits, and active fallbacks.</summary>
    public string FormatDiagnostics()
    {
        var sb = new StringBuilder(256);
        sb.Append(CultureInfo.InvariantCulture,
            $"Hardware tier: {RecommendedTier} ({Capabilities.AdapterType}, {Capabilities.DeviceLocalMemoryGiB:F1} GiB device-local, " +
            $"max2D={Capabilities.MaxImageDimension2D}, max3D={Capabilities.MaxImageDimension3D}, MSAA<={Capabilities.MaxMsaaSamples}x)");
        sb.AppendLine();
        sb.Append("Reason: ").AppendLine(TierReason);
        sb.Append(CultureInfo.InvariantCulture,
            $"Limits: shadow<={Limits.MaxShadowMapSize}x{Limits.MaxShadowCascades}, MSAA<={Limits.MaxMsaaSamples}x, " +
            $"bindless={(Limits.BindlessEnabled ? Limits.MaxBindlessTextures.ToString(CultureInfo.InvariantCulture) : "off")}, " +
            $"hostImageCopy={(Limits.HostImageCopyEnabled ? "on" : "off")}, " +
            $"gpuCulling={(Limits.GpuDrivenCullingEnabled ? "on" : "off")}, " +
            $"volumetricFog={(Limits.VolumetricFogAllowed ? "on" : "off")}, " +
            $"volumetricClouds={(Limits.MaxVolumetricCloudQuality?.ToString() ?? "off")}, " +
            $"renderScale={Limits.RecommendedRenderScale:F2}");

        if (Fallbacks.Count > 0)
        {
            sb.AppendLine();
            sb.Append("Fallbacks (").Append(Fallbacks.Count).AppendLine("):");
            for (var i = 0; i < Fallbacks.Count; i++)
                sb.Append("  - [").Append(Fallbacks[i].Kind).Append("] ").AppendLine(Fallbacks[i].Reason);
        }

        return sb.ToString().TrimEnd();
    }
}

/// <summary>
/// Evaluates <see cref="GraphicsHardwareCapabilities"/> into a quality tier, safe feature limits,
/// and graceful degradation rules without hard-coding GPU vendor names.
/// </summary>
public static class GraphicsHardwareTierEvaluator
{
    public const int DefaultMaxBindlessTextures = 2048;
    public const int MinBindlessTextures = 64;
    public const int DefaultMaxShadowMapSize = 2048;
    public const int MinShadowMapSize = 512;
    public const int DefaultMaxShadowCascades = 4;

    private const ulong GiB = 1024UL * 1024UL * 1024UL;
    private const ulong LowVramCeilingBytes = 2UL * GiB;
    private const ulong EntryDiscreteVramBytes = 3UL * GiB;
    private const ulong IntegratedMediumVramBytes = 4UL * GiB;
    private const ulong MidRangeDiscreteVramBytes = 6UL * GiB;
    private const ulong HighEndDiscreteVramBytes = 10UL * GiB;

    /// <summary>Classifies an adapter and derives safe limits and degradation diagnostics.</summary>
    public static GraphicsHardwareAssessment Evaluate(in GraphicsHardwareCapabilities capabilities)
    {
        var fallbacks = new List<GraphicsFeatureFallback>();
        var vramBytes = capabilities.DeviceLocalMemoryBytes;
        var vramGiB = capabilities.DeviceLocalMemoryGiB;
        var hwMsaa = NormalizeMsaaSampleCount(capabilities.MaxMsaaSamples);
        var maxTex2D = capabilities.MaxImageDimension2D;
        var maxTex3D = capabilities.MaxImageDimension3D;

        var hasBindlessFeature = capabilities.HasFeature(GraphicsFeatureFlags.BindlessDescriptors) &&
            capabilities.MaxBindlessSampledImages >= MinBindlessTextures;
        var hasBc = capabilities.HasFeature(GraphicsFeatureFlags.BcTextureCompression);
        var hasAniso = capabilities.HasFeature(GraphicsFeatureFlags.SamplerAnisotropy);
        var hasHostImageCopy = capabilities.HasFeature(GraphicsFeatureFlags.HostImageCopy);
        var hasGpuCulling = capabilities.HasFeature(GraphicsFeatureFlags.MultiDrawIndirect) &&
            capabilities.HasFeature(GraphicsFeatureFlags.DrawIndirectCount) &&
            capabilities.HasFeature(GraphicsFeatureFlags.ShaderDrawParameters);
        var hasTransferQueue = capabilities.HasFeature(GraphicsFeatureFlags.DedicatedTransferQueue);

        // 1. Classify quality tier with explicit diagnostic reason.
        GraphicsQualityLevel tier;
        string tierReason;

        if (capabilities.AdapterType is GraphicsAdapterType.Cpu or GraphicsAdapterType.VirtualGpu or GraphicsAdapterType.Other)
        {
            tier = GraphicsQualityLevel.Low;
            tierReason = string.Create(CultureInfo.InvariantCulture,
                $"Adapter class {capabilities.AdapterType} ({vramGiB:F1} GiB device-local) uses Low tier for stability.");
        }
        else if (maxTex2D < 4096)
        {
            tier = GraphicsQualityLevel.Low;
            tierReason = string.Create(CultureInfo.InvariantCulture,
                $"Maximum 2D image dimension ({maxTex2D}) is below 4096; selecting Low tier.");
        }
        else if (!capabilities.IsDiscrete)
        {
            if (vramBytes >= IntegratedMediumVramBytes && hasBindlessFeature && hasBc)
            {
                tier = GraphicsQualityLevel.Medium;
                tierReason = string.Create(CultureInfo.InvariantCulture,
                    $"Integrated GPU with {vramGiB:F1} GiB device-local memory, bindless descriptors, and BC compression qualifies for Medium tier.");
            }
            else
            {
                tier = GraphicsQualityLevel.Low;
                var reasonDetail = vramBytes < IntegratedMediumVramBytes
                    ? string.Create(CultureInfo.InvariantCulture, $"limited device-local memory ({vramGiB:F1} GiB < 4.0 GiB)")
                    : !hasBindlessFeature
                        ? "missing bindless descriptor indexing"
                        : "missing BC texture compression";
                tierReason = $"Integrated GPU with {reasonDetail} selects Low tier.";
            }
        }
        else if (vramBytes < EntryDiscreteVramBytes)
        {
            tier = GraphicsQualityLevel.Low;
            tierReason = string.Create(CultureInfo.InvariantCulture,
                $"Discrete GPU with {vramGiB:F1} GiB VRAM (< 3.0 GiB) selects Low tier.");
        }
        else if (vramBytes < MidRangeDiscreteVramBytes || !hasBindlessFeature || !hasBc)
        {
            tier = GraphicsQualityLevel.Medium;
            var reasonDetail = vramBytes < MidRangeDiscreteVramBytes
                ? string.Create(CultureInfo.InvariantCulture, $"{vramGiB:F1} GiB VRAM (< 6.0 GiB)")
                : !hasBindlessFeature
                    ? "missing bindless descriptor indexing"
                    : "missing BC texture compression";
            tierReason = $"Discrete GPU with {reasonDetail} selects Medium tier.";
        }
        else if (vramBytes >= HighEndDiscreteVramBytes &&
                 hasGpuCulling &&
                 hasTransferQueue &&
                 hwMsaa >= 4 &&
                 maxTex2D >= 16384 &&
                 capabilities.MaxBindlessSampledImages >= DefaultMaxBindlessTextures)
        {
            tier = GraphicsQualityLevel.Ultra;
            tierReason = string.Create(CultureInfo.InvariantCulture,
                $"Discrete GPU with {vramGiB:F1} GiB VRAM, >= 4x MSAA, dedicated transfer queue, GPU culling, and full bindless capacity qualifies for Ultra tier.");
        }
        else
        {
            tier = GraphicsQualityLevel.High;
            tierReason = string.Create(CultureInfo.InvariantCulture,
                $"Discrete GPU with {vramGiB:F1} GiB VRAM and bindless + BC compression qualifies for High tier.");
        }

        // 2. Shadow resolution and cascade clamps.
        var maxShadowByTex = ClampShadowPowerOfTwo(maxTex2D);
        var tierShadowTarget = tier switch
        {
            GraphicsQualityLevel.Low => vramBytes < GiB || capabilities.AdapterType == GraphicsAdapterType.Cpu ? 512 : 1024,
            GraphicsQualityLevel.Medium => 1024,
            _ => DefaultMaxShadowMapSize
        };
        var maxShadowMapSize = Math.Min(tierShadowTarget, maxShadowByTex);
        if (maxShadowMapSize < DefaultMaxShadowMapSize)
        {
            var reason = maxShadowByTex < tierShadowTarget
                ? string.Create(CultureInfo.InvariantCulture,
                    $"Shadow map size clamped to {maxShadowMapSize} due to max 2D texture dimension ({maxTex2D}).")
                : string.Create(CultureInfo.InvariantCulture,
                    $"Shadow map size clamped to {maxShadowMapSize} for {tier} tier ({vramGiB:F1} GiB device-local).");
            fallbacks.Add(new GraphicsFeatureFallback(GraphicsFeatureFallbackKind.ShadowResolutionClamped, reason));
        }

        var maxShadowCascades = tier switch
        {
            GraphicsQualityLevel.Low => vramBytes < GiB || capabilities.AdapterType == GraphicsAdapterType.Cpu ? 1 : 2,
            GraphicsQualityLevel.Medium => capabilities.IsDiscrete && vramBytes >= IntegratedMediumVramBytes ? 3 : 2,
            GraphicsQualityLevel.High => 3,
            _ => DefaultMaxShadowCascades
        };
        if (maxShadowCascades < DefaultMaxShadowCascades)
        {
            fallbacks.Add(new GraphicsFeatureFallback(
                GraphicsFeatureFallbackKind.ShadowCascadesClamped,
                string.Create(CultureInfo.InvariantCulture,
                    $"Shadow cascades clamped to {maxShadowCascades} for {tier} tier.")));
        }

        // 3. MSAA sample count clamp.
        var tierMsaaCap = tier switch
        {
            GraphicsQualityLevel.Low => 1,
            GraphicsQualityLevel.Medium => 2,
            _ => 4
        };
        var maxMsaaSamples = Math.Min(hwMsaa, tierMsaaCap);
        if (maxMsaaSamples < 4)
        {
            var reason = hwMsaa < tierMsaaCap
                ? string.Create(CultureInfo.InvariantCulture,
                    $"MSAA clamped to {maxMsaaSamples}x because the GPU reports maximum {hwMsaa}x framebuffer samples.")
                : string.Create(CultureInfo.InvariantCulture,
                    $"MSAA clamped to {maxMsaaSamples}x for {tier} tier to conserve VRAM and memory bandwidth.");
            fallbacks.Add(new GraphicsFeatureFallback(GraphicsFeatureFallbackKind.MsaaSamplesClamped, reason));
        }

        // 4. Bindless descriptor fallback or capacity clamp.
        bool bindlessEnabled;
        int maxBindlessTextures;
        if (!hasBindlessFeature)
        {
            bindlessEnabled = false;
            maxBindlessTextures = 0;
            var reason = capabilities.HasFeature(GraphicsFeatureFlags.BindlessDescriptors)
                ? string.Create(CultureInfo.InvariantCulture,
                    $"Bindless descriptors disabled: adapter exposes only {capabilities.MaxBindlessSampledImages} update-after-bind sampled images (minimum {MinBindlessTextures}).")
                : "Bindless descriptors disabled: adapter lacks Vulkan 1.2 descriptor indexing features; using per-material descriptor fallback.";
            fallbacks.Add(new GraphicsFeatureFallback(GraphicsFeatureFallbackKind.BindlessDisabled, reason));
        }
        else if (capabilities.MaxBindlessSampledImages < DefaultMaxBindlessTextures)
        {
            bindlessEnabled = true;
            maxBindlessTextures = (int)capabilities.MaxBindlessSampledImages;
            fallbacks.Add(new GraphicsFeatureFallback(
                GraphicsFeatureFallbackKind.BindlessCapacityClamped,
                string.Create(CultureInfo.InvariantCulture,
                    $"Bindless texture table clamped to {maxBindlessTextures} slots (adapter limit {capabilities.MaxBindlessSampledImages} < {DefaultMaxBindlessTextures}).")));
        }
        else
        {
            bindlessEnabled = true;
            maxBindlessTextures = DefaultMaxBindlessTextures;
        }

        // 5. Optional transfer / indirect / sampling / compression fallbacks.
        if (!hasHostImageCopy)
        {
            fallbacks.Add(new GraphicsFeatureFallback(
                GraphicsFeatureFallbackKind.HostImageCopyUnavailable,
                "Host image copy unavailable (no Vulkan 1.4 core or VK_EXT_host_image_copy); falling back to staging buffer uploads."));
        }

        if (!hasGpuCulling)
        {
            fallbacks.Add(new GraphicsFeatureFallback(
                GraphicsFeatureFallbackKind.GpuDrivenCullingDisabled,
                "GPU-driven indirect culling disabled: adapter lacks multiDrawIndirect, drawIndirectCount, or shaderDrawParameters; using CPU frustum culling."));
        }

        if (!hasAniso)
        {
            fallbacks.Add(new GraphicsFeatureFallback(
                GraphicsFeatureFallbackKind.AnisotropyDisabled,
                "Anisotropic texture filtering unavailable; falling back to trilinear filtering."));
        }

        if (!hasBc)
        {
            fallbacks.Add(new GraphicsFeatureFallback(
                GraphicsFeatureFallbackKind.BcCompressionUnavailable,
                "BC block-compressed textures unavailable; falling back to uncompressed RGBA8 textures."));
        }

        // 6. Volumetric clouds & fog degradation.
        VolumetricCloudQuality? maxCloudQuality;
        if (capabilities.AdapterType == GraphicsAdapterType.Cpu || vramBytes < LowVramCeilingBytes || maxTex3D < 128)
        {
            maxCloudQuality = null;
            var reason = maxTex3D < 128
                ? string.Create(CultureInfo.InvariantCulture, $"Volumetric clouds disabled: max 3D image dimension ({maxTex3D}) is below 128.")
                : capabilities.AdapterType == GraphicsAdapterType.Cpu
                    ? "Volumetric clouds disabled on CPU rasterizer."
                    : string.Create(CultureInfo.InvariantCulture, $"Volumetric clouds disabled: device-local memory ({vramGiB:F1} GiB) is below 2.0 GiB.");
            fallbacks.Add(new GraphicsFeatureFallback(GraphicsFeatureFallbackKind.VolumetricCloudsDisabled, reason));
        }
        else if (tier == GraphicsQualityLevel.Low)
        {
            maxCloudQuality = VolumetricCloudQuality.Light;
            fallbacks.Add(new GraphicsFeatureFallback(
                GraphicsFeatureFallbackKind.VolumetricCloudsDegraded,
                "Volumetric clouds capped to Light quality on Low tier."));
        }
        else if (tier == GraphicsQualityLevel.Medium)
        {
            maxCloudQuality = VolumetricCloudQuality.Medium;
            fallbacks.Add(new GraphicsFeatureFallback(
                GraphicsFeatureFallbackKind.VolumetricCloudsDegraded,
                "Volumetric clouds capped to Medium quality on Medium tier."));
        }
        else
        {
            maxCloudQuality = VolumetricCloudQuality.Reference;
        }

        bool volumetricFogAllowed;
        if (capabilities.AdapterType == GraphicsAdapterType.Cpu || vramBytes < LowVramCeilingBytes || maxTex3D < 64)
        {
            volumetricFogAllowed = false;
            var reason = maxTex3D < 64
                ? string.Create(CultureInfo.InvariantCulture, $"Volumetric fog disabled: max 3D image dimension ({maxTex3D}) is below 64.")
                : capabilities.AdapterType == GraphicsAdapterType.Cpu
                    ? "Volumetric fog disabled on CPU rasterizer."
                    : string.Create(CultureInfo.InvariantCulture, $"Volumetric fog disabled: device-local memory ({vramGiB:F1} GiB) is below 2.0 GiB.");
            fallbacks.Add(new GraphicsFeatureFallback(GraphicsFeatureFallbackKind.VolumetricFogDisabled, reason));
        }
        else
        {
            volumetricFogAllowed = true;
        }

        // 7. Recommended render scale.
        var recommendedRenderScale = tier switch
        {
            GraphicsQualityLevel.Low => 0.75f,
            GraphicsQualityLevel.Medium => 0.9f,
            _ => GraphicsQualitySettings.MaxRenderScale
        };
        if (recommendedRenderScale < GraphicsQualitySettings.MaxRenderScale)
        {
            fallbacks.Add(new GraphicsFeatureFallback(
                GraphicsFeatureFallbackKind.RenderScaleReduced,
                string.Create(CultureInfo.InvariantCulture,
                    $"Recommended render scale set to {recommendedRenderScale:F2} for {tier} tier.")));
        }

        var limits = new GraphicsHardwareLimits(
            RecommendedTier: tier,
            MaxShadowMapSize: maxShadowMapSize,
            MaxShadowCascades: maxShadowCascades,
            MaxMsaaSamples: maxMsaaSamples,
            MaxBindlessTextures: maxBindlessTextures,
            BindlessEnabled: bindlessEnabled,
            HostImageCopyEnabled: hasHostImageCopy,
            GpuDrivenCullingEnabled: hasGpuCulling,
            VolumetricFogAllowed: volumetricFogAllowed,
            MaxVolumetricCloudQuality: maxCloudQuality,
            RecommendedRenderScale: recommendedRenderScale);

        return new GraphicsHardwareAssessment(capabilities, tier, tierReason, limits, fallbacks);
    }

    /// <summary>Clamps requested quality settings to stay within the assessed hardware limits.</summary>
    public static GraphicsQualitySettings ClampSettings(
        GraphicsQualitySettings requested,
        GraphicsHardwareAssessment assessment)
    {
        ArgumentNullException.ThrowIfNull(assessment);
        requested.Validate();

        var limits = assessment.Limits;
        var maxShadowLevel = limits.MaxShadowMapSize <= 512 || limits.MaxShadowCascades <= 1
            ? GraphicsQualityLevel.Low
            : limits.MaxShadowMapSize <= 1024 || limits.MaxShadowCascades <= 2
                ? GraphicsQualityLevel.Medium
                : limits.MaxShadowCascades <= 3
                    ? GraphicsQualityLevel.High
                    : GraphicsQualityLevel.Ultra;

        var maxAaLevel = limits.MaxMsaaSamples switch
        {
            <= 1 => GraphicsQualityLevel.Medium,
            2 => GraphicsQualityLevel.High,
            _ => GraphicsQualityLevel.Ultra
        };

        var shadows = Min(requested.Shadows, maxShadowLevel);
        var aa = Min(requested.AntiAliasing, maxAaLevel);
        var postProcess = assessment.RecommendedTier == GraphicsQualityLevel.Low
            ? Min(requested.PostProcess, GraphicsQualityLevel.Medium)
            : requested.PostProcess;
        var water = assessment.RecommendedTier == GraphicsQualityLevel.Low
            ? Min(requested.Water, GraphicsQualityLevel.Medium)
            : requested.Water;

        return requested with
        {
            Shadows = shadows,
            AntiAliasing = aa,
            PostProcess = postProcess,
            Water = water
        };
    }

    /// <summary>Applies hardware degradation clamps to an active <see cref="IRenderSettings"/> target.</summary>
    public static void ApplyFallbacks(IRenderSettings renderer, GraphicsHardwareAssessment assessment)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentNullException.ThrowIfNull(assessment);

        var limits = assessment.Limits;
        if (renderer.ShadowMapSize > limits.MaxShadowMapSize)
            renderer.ShadowMapSize = limits.MaxShadowMapSize;
        if (renderer.ShadowCascadeCount > limits.MaxShadowCascades)
            renderer.ShadowCascadeCount = limits.MaxShadowCascades;
        if (renderer.MsaaSampleCount > limits.MaxMsaaSamples)
            renderer.MsaaSampleCount = limits.MaxMsaaSamples;
        if (!limits.HostImageCopyEnabled && renderer.HostImageCopyEnabled)
            renderer.HostImageCopyEnabled = false;
        if (!limits.GpuDrivenCullingEnabled && renderer.GpuDrivenCullingEnabled)
            renderer.GpuDrivenCullingEnabled = false;

        if (renderer is IVolumetricCloudRenderer cloudRenderer)
            cloudRenderer.VolumetricClouds = ClampVolumetricClouds(cloudRenderer.VolumetricClouds, assessment);
        if (renderer is IVolumetricFogRenderer fogRenderer)
            fogRenderer.VolumetricFog = ClampVolumetricFog(fogRenderer.VolumetricFog, assessment);
    }

    /// <summary>Clamps or disables volumetric cloud settings based on the hardware assessment.</summary>
    public static VolumetricCloudSettings? ClampVolumetricClouds(
        VolumetricCloudSettings? requested,
        GraphicsHardwareAssessment assessment)
    {
        ArgumentNullException.ThrowIfNull(assessment);
        if (requested is not { } settings)
            return null;
        if (assessment.Limits.MaxVolumetricCloudQuality is not { } maxQuality)
            return null;
        if (maxQuality == VolumetricCloudQuality.Reference)
            return settings;

        var ceiling = settings.WithQuality(maxQuality);
        var exceedsCost = settings.MaxStepCount > ceiling.MaxStepCount ||
                          settings.MaxLightingSteps > ceiling.MaxLightingSteps ||
                          settings.ResolutionDivisor < ceiling.ResolutionDivisor ||
                          (!settings.InterleavedRays && ceiling.InterleavedRays);
        return exceedsCost ? ceiling : settings;
    }

    /// <summary>Disables volumetric fog when the hardware assessment does not permit it.</summary>
    public static VolumetricFogSettings? ClampVolumetricFog(
        VolumetricFogSettings? requested,
        GraphicsHardwareAssessment assessment)
    {
        ArgumentNullException.ThrowIfNull(assessment);
        return assessment.Limits.VolumetricFogAllowed ? requested : null;
    }

    private static int NormalizeMsaaSampleCount(int samples) => samples switch
    {
        >= 8 => 8,
        >= 4 => 4,
        >= 2 => 2,
        _ => 1
    };

    private static int ClampShadowPowerOfTwo(uint maxImageDimension2D)
    {
        if (maxImageDimension2D >= DefaultMaxShadowMapSize)
            return DefaultMaxShadowMapSize;
        if (maxImageDimension2D >= 1024)
            return 1024;
        return MinShadowMapSize;
    }

    private static GraphicsQualityLevel Min(GraphicsQualityLevel left, GraphicsQualityLevel right) =>
        left <= right ? left : right;
}
