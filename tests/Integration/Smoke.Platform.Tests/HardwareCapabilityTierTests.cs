using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using Smoke.Graphics.Vulkan;
using Smoke.Mathematics;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class HardwareCapabilityTierTests
{
    private const ulong GiB = 1024UL * 1024UL * 1024UL;

    private static GraphicsHardwareCapabilities IntegratedLowVramLaptop() => new()
    {
        AdapterType = GraphicsAdapterType.IntegratedGpu,
        DeviceLocalMemoryBytes = (ulong)(1.5 * GiB),
        MaxImageDimension2D = 8192,
        MaxImageDimension3D = 512,
        MaxMsaaSamples = 2,
        MaxBindlessSampledImages = 0,
        MaxSamplerAnisotropy = 8f,
        HostWritableDeviceMemory = true,
        Features = GraphicsFeatureFlags.SamplerAnisotropy | GraphicsFeatureFlags.BcTextureCompression
    };

    private static GraphicsHardwareCapabilities ModernIntegrated4GiB() => new()
    {
        AdapterType = GraphicsAdapterType.IntegratedGpu,
        DeviceLocalMemoryBytes = 4UL * GiB,
        MaxImageDimension2D = 16384,
        MaxImageDimension3D = 2048,
        MaxMsaaSamples = 4,
        MaxBindlessSampledImages = 1024,
        MaxSamplerAnisotropy = 16f,
        HostWritableDeviceMemory = true,
        Features = GraphicsFeatureFlags.SamplerAnisotropy |
                   GraphicsFeatureFlags.BcTextureCompression |
                   GraphicsFeatureFlags.BindlessDescriptors |
                   GraphicsFeatureFlags.ShaderDrawParameters |
                   GraphicsFeatureFlags.MultiDrawIndirect |
                   GraphicsFeatureFlags.DrawIndirectCount
    };

    private static GraphicsHardwareCapabilities MidRangeDiscrete8GiB() => new()
    {
        AdapterType = GraphicsAdapterType.DiscreteGpu,
        DeviceLocalMemoryBytes = 8UL * GiB,
        MaxImageDimension2D = 16384,
        MaxImageDimension3D = 2048,
        MaxMsaaSamples = 4,
        MaxBindlessSampledImages = 500_000,
        MaxSamplerAnisotropy = 16f,
        HostWritableDeviceMemory = false,
        Features = GraphicsFeatureFlags.SamplerAnisotropy |
                   GraphicsFeatureFlags.BcTextureCompression |
                   GraphicsFeatureFlags.BindlessDescriptors |
                   GraphicsFeatureFlags.ShaderDrawParameters |
                   GraphicsFeatureFlags.MultiDrawIndirect |
                   GraphicsFeatureFlags.DrawIndirectCount |
                   GraphicsFeatureFlags.DedicatedTransferQueue |
                   GraphicsFeatureFlags.DedicatedComputeQueue |
                   GraphicsFeatureFlags.PipelineCacheControl |
                   GraphicsFeatureFlags.MemoryBudgetQuery
    };

    private static GraphicsHardwareCapabilities HighEndDiscrete16GiB() => new()
    {
        AdapterType = GraphicsAdapterType.DiscreteGpu,
        DeviceLocalMemoryBytes = 16UL * GiB,
        MaxImageDimension2D = 32768,
        MaxImageDimension3D = 2048,
        MaxMsaaSamples = 8,
        MaxBindlessSampledImages = 1_000_000,
        MaxSamplerAnisotropy = 16f,
        HostWritableDeviceMemory = false,
        Features = GraphicsFeatureFlags.SamplerAnisotropy |
                   GraphicsFeatureFlags.BcTextureCompression |
                   GraphicsFeatureFlags.BindlessDescriptors |
                   GraphicsFeatureFlags.ShaderDrawParameters |
                   GraphicsFeatureFlags.MultiDrawIndirect |
                   GraphicsFeatureFlags.DrawIndirectCount |
                   GraphicsFeatureFlags.HostImageCopy |
                   GraphicsFeatureFlags.DedicatedTransferQueue |
                   GraphicsFeatureFlags.DedicatedComputeQueue |
                   GraphicsFeatureFlags.PipelineCacheControl |
                   GraphicsFeatureFlags.MemoryBudgetQuery |
                   GraphicsFeatureFlags.ShaderDemoteToHelperInvocation
    };

    private sealed class RecordingVolumetricRenderer : IViewportRenderer, IVolumetricCloudRenderer, IVolumetricFogRenderer
    {
        public GraphicsDeviceInfo? SelectedDevice { get; init; }
        public GraphicsDeviceInfo? GetSelectedDevice() => SelectedDevice;
        public string DeviceName => SelectedDevice?.Name ?? "Simulated GPU";
        public uint Width => 1920;
        public uint Height => 1080;
        public ulong PresentedFrameCount => 0;
        public string MeshName => "Test";
        public bool FrustumCullingEnabled { get; set; } = true;
        public bool GpuInstancingEnabled { get; set; } = true;
        public bool HostImageCopyEnabled { get; set; } = true;
        public bool GpuDrivenCullingEnabled { get; set; } = true;
        public bool ShadowsEnabled { get; set; } = true;
        public int ShadowCascadeCount { get; set; } = 4;
        public int ShadowMapSize { get; set; } = 2048;
        public float ShadowDistance { get; set; } = 160f;
        public int MsaaSampleCount { get; set; } = 4;
        public int ActiveMsaaSampleCount => MsaaSampleCount;
        public bool PostProcessingEnabled { get; set; } = true;
        public bool AmbientOcclusionEnabled { get; set; } = true;
        public bool BloomEnabled { get; set; } = true;
        public ViewportAtmosphere? Atmosphere { get; set; }
        public DirectionalLight Light { get; set; } = DirectionalLight.Default;
        public VolumetricCloudSettings? VolumetricClouds { get; set; }
        public VolumetricCloudDrift VolumetricCloudDrift { get; set; }
        public DirectionalLight? VolumetricCloudSun { get; set; }
        public VolumetricFogSettings? VolumetricFog { get; set; }

        public void SetVolumetricCloudNoise(VolumetricCloudNoise noise) { }
        public void SetVolumetricCloudLights(ReadOnlySpan<VolumetricCloudLight> lights) { }
        public void SetVolumetricCloudEffectors(ReadOnlySpan<VolumetricCloudEffector> effectors) { }
        public void SetLocalLights(ReadOnlySpan<LocalLight> lights) { }
        public void SetMesh(MeshData mesh, ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default) { }
        public void SetMeshInstances(ReadOnlySpan<ViewportMeshInstance> instances, Vector3 boundsMin, Vector3 boundsMax) { }
        public void SetMeshInstance(int index, ViewportMeshInstance instance) { }
        public void SetFollowCamera(Vector3 target, float yaw, float pitch, float distance) { }
        public void SetCamera(in Camera3D camera) { }
        public void ClearCustomCamera() { }
        public MeshBatchHandle AddMeshBatch(MeshData mesh, ReadOnlySpan<ViewportMeshInstance> poses,
            ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default) => default;
        public void SetMeshBatchInstance(MeshBatchHandle batch, int index, ViewportMeshInstance instance) { }
        public bool RemoveMeshBatch(MeshBatchHandle batch) => false;
        public SkinnedBatchHandle AddSkinnedMeshBatch(SkinnedMeshData mesh, ReadOnlySpan<ViewportMeshInstance> poses,
            Vector3 boundsMin, Vector3 boundsMax,
            ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default) => default;
        public void SetSkinnedMeshPalettes(SkinnedBatchHandle batch, ReadOnlySpan<Matrix4x4> palettes) { }
        public void SetSkinnedMeshInstance(SkinnedBatchHandle batch, int index, ViewportMeshInstance instance) { }
        public bool RemoveSkinnedMeshBatch(SkinnedBatchHandle batch) => false;
        public void SetUIFontAtlases(MsdfFontAtlasSet atlases) { }
        public void SetUIDrawList(UIDrawList? drawList) { }
        public void RenderFrame(uint width, uint height) { }
        public void Dispose() { }
    }

    private sealed class AutoDetectGame : Game
    {
        protected override void Update(float deltaTime) { }
    }

    [Fact]
    public void IntegratedLowVramLaptopSelectsLowTierAndRecordsFallbacks()
    {
        var caps = IntegratedLowVramLaptop();
        var assessment = GraphicsHardwareTierEvaluator.Evaluate(in caps);

        Assert.Equal(GraphicsQualityLevel.Low, assessment.RecommendedTier);
        Assert.Contains("Low tier", assessment.TierReason, StringComparison.Ordinal);
        Assert.Equal(1024, assessment.Limits.MaxShadowMapSize);
        Assert.Equal(2, assessment.Limits.MaxShadowCascades);
        Assert.Equal(1, assessment.Limits.MaxMsaaSamples);
        Assert.False(assessment.Limits.BindlessEnabled);
        Assert.Equal(0, assessment.Limits.MaxBindlessTextures);
        Assert.False(assessment.Limits.HostImageCopyEnabled);
        Assert.False(assessment.Limits.GpuDrivenCullingEnabled);
        Assert.False(assessment.Limits.VolumetricFogAllowed);
        Assert.Null(assessment.Limits.MaxVolumetricCloudQuality);
        Assert.Equal(0.75f, assessment.Limits.RecommendedRenderScale);

        Assert.True(assessment.HasFallback(GraphicsFeatureFallbackKind.ShadowResolutionClamped));
        Assert.True(assessment.HasFallback(GraphicsFeatureFallbackKind.ShadowCascadesClamped));
        Assert.True(assessment.HasFallback(GraphicsFeatureFallbackKind.MsaaSamplesClamped));
        Assert.True(assessment.HasFallback(GraphicsFeatureFallbackKind.BindlessDisabled));
        Assert.True(assessment.HasFallback(GraphicsFeatureFallbackKind.HostImageCopyUnavailable));
        Assert.True(assessment.HasFallback(GraphicsFeatureFallbackKind.GpuDrivenCullingDisabled));
        Assert.True(assessment.HasFallback(GraphicsFeatureFallbackKind.VolumetricCloudsDisabled));
        Assert.True(assessment.HasFallback(GraphicsFeatureFallbackKind.VolumetricFogDisabled));
        Assert.True(assessment.HasFallback(GraphicsFeatureFallbackKind.RenderScaleReduced));

        var diagnostics = assessment.FormatDiagnostics();
        Assert.Contains("Hardware tier: Low", diagnostics, StringComparison.Ordinal);
        Assert.Contains("BindlessDisabled", diagnostics, StringComparison.Ordinal);
        Assert.Contains("HostImageCopyUnavailable", diagnostics, StringComparison.Ordinal);
    }

    [Fact]
    public void ModernIntegratedGpuWith4GiBSelectsMediumTierAndClampsBindlessCapacity()
    {
        var caps = ModernIntegrated4GiB();
        var assessment = GraphicsHardwareTierEvaluator.Evaluate(in caps);

        Assert.Equal(GraphicsQualityLevel.Medium, assessment.RecommendedTier);
        Assert.True(assessment.Limits.BindlessEnabled);
        Assert.Equal(1024, assessment.Limits.MaxBindlessTextures);
        Assert.Equal(2, assessment.Limits.MaxMsaaSamples);
        Assert.Equal(1024, assessment.Limits.MaxShadowMapSize);
        Assert.Equal(2, assessment.Limits.MaxShadowCascades);
        Assert.True(assessment.Limits.VolumetricFogAllowed);
        Assert.Equal(VolumetricCloudQuality.Medium, assessment.Limits.MaxVolumetricCloudQuality);
        Assert.Equal(0.9f, assessment.Limits.RecommendedRenderScale);

        Assert.True(assessment.HasFallback(GraphicsFeatureFallbackKind.BindlessCapacityClamped));
        Assert.True(assessment.HasFallback(GraphicsFeatureFallbackKind.VolumetricCloudsDegraded));
        Assert.True(assessment.HasFallback(GraphicsFeatureFallbackKind.HostImageCopyUnavailable));
        Assert.False(assessment.HasFallback(GraphicsFeatureFallbackKind.VolumetricFogDisabled));
    }

    [Fact]
    public void MidRangeDiscrete8GiBGpuSelectsHighTier()
    {
        var caps = MidRangeDiscrete8GiB();
        var assessment = GraphicsHardwareTierEvaluator.Evaluate(in caps);

        Assert.Equal(GraphicsQualityLevel.High, assessment.RecommendedTier);
        Assert.Equal(2048, assessment.Limits.MaxShadowMapSize);
        Assert.Equal(3, assessment.Limits.MaxShadowCascades);
        Assert.Equal(4, assessment.Limits.MaxMsaaSamples);
        Assert.True(assessment.Limits.BindlessEnabled);
        Assert.Equal(GraphicsHardwareTierEvaluator.DefaultMaxBindlessTextures, assessment.Limits.MaxBindlessTextures);
        Assert.False(assessment.Limits.HostImageCopyEnabled);
        Assert.True(assessment.Limits.GpuDrivenCullingEnabled);
        Assert.True(assessment.Limits.VolumetricFogAllowed);
        Assert.Equal(VolumetricCloudQuality.Reference, assessment.Limits.MaxVolumetricCloudQuality);
        Assert.Equal(1.0f, assessment.Limits.RecommendedRenderScale);

        Assert.True(assessment.HasFallback(GraphicsFeatureFallbackKind.HostImageCopyUnavailable));
        Assert.False(assessment.HasFallback(GraphicsFeatureFallbackKind.MsaaSamplesClamped));
        Assert.False(assessment.HasFallback(GraphicsFeatureFallbackKind.ShadowResolutionClamped));
    }

    [Fact]
    public void HighEndDiscrete16GiBGpuSelectsUltraTierWithNoFallbacks()
    {
        var caps = HighEndDiscrete16GiB();
        var assessment = GraphicsHardwareTierEvaluator.Evaluate(in caps);

        Assert.Equal(GraphicsQualityLevel.Ultra, assessment.RecommendedTier);
        Assert.Equal(2048, assessment.Limits.MaxShadowMapSize);
        Assert.Equal(4, assessment.Limits.MaxShadowCascades);
        Assert.Equal(4, assessment.Limits.MaxMsaaSamples);
        Assert.True(assessment.Limits.BindlessEnabled);
        Assert.Equal(GraphicsHardwareTierEvaluator.DefaultMaxBindlessTextures, assessment.Limits.MaxBindlessTextures);
        Assert.True(assessment.Limits.HostImageCopyEnabled);
        Assert.True(assessment.Limits.GpuDrivenCullingEnabled);
        Assert.True(assessment.Limits.VolumetricFogAllowed);
        Assert.Equal(VolumetricCloudQuality.Reference, assessment.Limits.MaxVolumetricCloudQuality);
        Assert.Empty(assessment.Fallbacks);
    }

    [Fact]
    public void CpuRasterizerDegradesToMinimumSafeSettings()
    {
        var caps = new GraphicsHardwareCapabilities
        {
            AdapterType = GraphicsAdapterType.Cpu,
            DeviceLocalMemoryBytes = 2UL * GiB,
            MaxImageDimension2D = 4096,
            MaxImageDimension3D = 256,
            MaxMsaaSamples = 4,
            MaxBindlessSampledImages = 32,
            MaxSamplerAnisotropy = 1f,
            Features = GraphicsFeatureFlags.BindlessDescriptors
        };
        var assessment = GraphicsHardwareTierEvaluator.Evaluate(in caps);

        Assert.Equal(GraphicsQualityLevel.Low, assessment.RecommendedTier);
        Assert.Equal(512, assessment.Limits.MaxShadowMapSize);
        Assert.Equal(1, assessment.Limits.MaxShadowCascades);
        Assert.Equal(1, assessment.Limits.MaxMsaaSamples);
        Assert.False(assessment.Limits.BindlessEnabled);
        Assert.False(assessment.Limits.VolumetricFogAllowed);
        Assert.Null(assessment.Limits.MaxVolumetricCloudQuality);
        Assert.True(assessment.HasFallback(GraphicsFeatureFallbackKind.BindlessDisabled));
        Assert.True(assessment.HasFallback(GraphicsFeatureFallbackKind.AnisotropyDisabled));
        Assert.True(assessment.HasFallback(GraphicsFeatureFallbackKind.BcCompressionUnavailable));
    }

    [Fact]
    public void ApplyFallbacksAndClampSettingsGracefullyDegradeRendererState()
    {
        var lowAssessment = GraphicsHardwareTierEvaluator.Evaluate(IntegratedLowVramLaptop());
        var renderer = new RecordingVolumetricRenderer
        {
            ShadowMapSize = 2048,
            ShadowCascadeCount = 4,
            MsaaSampleCount = 4,
            HostImageCopyEnabled = true,
            GpuDrivenCullingEnabled = true,
            VolumetricClouds = new VolumetricCloudSettings().WithQuality(VolumetricCloudQuality.Reference),
            VolumetricFog = new VolumetricFogSettings()
        };

        GraphicsHardwareTierEvaluator.ApplyFallbacks(renderer, lowAssessment);

        Assert.Equal(1024, renderer.ShadowMapSize);
        Assert.Equal(2, renderer.ShadowCascadeCount);
        Assert.Equal(1, renderer.MsaaSampleCount);
        Assert.False(renderer.HostImageCopyEnabled);
        Assert.False(renderer.GpuDrivenCullingEnabled);
        Assert.Null(renderer.VolumetricClouds);
        Assert.Null(renderer.VolumetricFog);

        var clamped = GraphicsHardwareTierEvaluator.ClampSettings(
            GraphicsQualitySettings.Preset(GraphicsQualityLevel.Ultra),
            lowAssessment);
        Assert.Equal(GraphicsQualityLevel.Medium, clamped.Shadows);
        Assert.Equal(GraphicsQualityLevel.Medium, clamped.AntiAliasing);
        Assert.Equal(GraphicsQualityLevel.Medium, clamped.PostProcess);
        Assert.Equal(GraphicsQualityLevel.Medium, clamped.Water);

        // Medium tier retains volumetric fog and degrades volumetric clouds from Reference -> Medium.
        var mediumAssessment = GraphicsHardwareTierEvaluator.Evaluate(ModernIntegrated4GiB());
        renderer.VolumetricClouds = new VolumetricCloudSettings().WithQuality(VolumetricCloudQuality.Reference);
        renderer.VolumetricFog = new VolumetricFogSettings();
        GraphicsHardwareTierEvaluator.ApplyFallbacks(renderer, mediumAssessment);

        Assert.NotNull(renderer.VolumetricClouds);
        var expectedMediumClouds = new VolumetricCloudSettings().WithQuality(VolumetricCloudQuality.Medium);
        Assert.Equal(expectedMediumClouds.MaxStepCount, renderer.VolumetricClouds.Value.MaxStepCount);
        Assert.Equal(expectedMediumClouds.ResolutionDivisor, renderer.VolumetricClouds.Value.ResolutionDivisor);
        Assert.True(renderer.VolumetricClouds.Value.InterleavedRays);
        Assert.NotNull(renderer.VolumetricFog);
    }

    [Fact]
    public void SuggestPresetAndGameAutoDetectUseHardwareCapabilitiesWhenAvailable()
    {
        var lowDevice = new GraphicsDeviceInfo("Intel UHD Graphics", "1.3.250", IsDiscrete: false)
        {
            Capabilities = IntegratedLowVramLaptop()
        };
        var ultraDevice = new GraphicsDeviceInfo("Desktop Discrete 16GB", "1.4.303", IsDiscrete: true)
        {
            Capabilities = HighEndDiscrete16GiB()
        };

        Assert.Equal(GraphicsQualityLevel.Low, GraphicsQualitySettings.SuggestPreset(lowDevice));
        Assert.Equal(GraphicsQualityLevel.Ultra, GraphicsQualitySettings.SuggestPreset(ultraDevice));

        var options = new GameOptions();
        options.Graphics.AutoDetectPreset = true;
        var game = new AutoDetectGame();
        using var window = new GameWindow(game, options);
        window.Initialize(new RecordingVolumetricRenderer { SelectedDevice = lowDevice });

        Assert.Equal(GraphicsQualityLevel.Low, game.GraphicsQuality.Shadows);
        Assert.Equal(0.75f, game.GraphicsQuality.RenderScale);
    }

    [Fact]
    public void VulkanDeviceScoringRanksDiscreteOverIntegratedAndSkipsNonCompliantAdapters()
    {
        var integrated = new VulkanDeviceCandidate(
            "Modern iGPU",
            new Version(1, 4),
            SupportsRequiredFeatures: true,
            ModernIntegrated4GiB());
        var midDiscrete = new VulkanDeviceCandidate(
            "Mid Discrete 8GB",
            new Version(1, 3),
            SupportsRequiredFeatures: true,
            MidRangeDiscrete8GiB());
        var highDiscrete = new VulkanDeviceCandidate(
            "High Discrete 16GB",
            new Version(1, 4),
            SupportsRequiredFeatures: true,
            HighEndDiscrete16GiB());
        var unsupportedDiscrete = new VulkanDeviceCandidate(
            "Old Discrete Without DynamicRendering",
            new Version(1, 3),
            SupportsRequiredFeatures: false,
            HighEndDiscrete16GiB());
        var belowFloorDiscrete = new VulkanDeviceCandidate(
            "Vulkan 1.2 Discrete",
            new Version(1, 2),
            SupportsRequiredFeatures: true,
            HighEndDiscrete16GiB());

        Assert.Equal(-1L, VulkanPhysicalDeviceSelector.ScoreCandidate(in unsupportedDiscrete));
        Assert.Equal(-1L, VulkanPhysicalDeviceSelector.ScoreCandidate(in belowFloorDiscrete));
        Assert.True(VulkanPhysicalDeviceSelector.ScoreCandidate(in midDiscrete) >
                    VulkanPhysicalDeviceSelector.ScoreCandidate(in integrated));
        Assert.True(VulkanPhysicalDeviceSelector.ScoreCandidate(in highDiscrete) >
                    VulkanPhysicalDeviceSelector.ScoreCandidate(in midDiscrete));

        // When the discrete GPU lacks required Vulkan 1.3 features, selection gracefully picks the compliant iGPU.
        ReadOnlySpan<VulkanDeviceCandidate> hybridLaptop = [unsupportedDiscrete, belowFloorDiscrete, integrated];
        Assert.Equal(2, VulkanPhysicalDeviceSelector.SelectBestCandidateIndex(hybridLaptop));

        // When both discrete GPUs are compliant, the stronger 16 GB Vulkan 1.4 GPU wins.
        ReadOnlySpan<VulkanDeviceCandidate> dualDiscrete = [integrated, midDiscrete, highDiscrete];
        Assert.Equal(2, VulkanPhysicalDeviceSelector.SelectBestCandidateIndex(dualDiscrete));
    }

    [Fact]
    public void VulkanHardwareLimitHelpersExtractMsaaAndLargestDeviceLocalHeap()
    {
        Assert.Equal(1, VulkanPhysicalDeviceSelector.ExtractMaxMsaaSamples(SampleCountFlags.Count1Bit));
        Assert.Equal(2, VulkanPhysicalDeviceSelector.ExtractMaxMsaaSamples(SampleCountFlags.Count1Bit | SampleCountFlags.Count2Bit));
        Assert.Equal(4, VulkanPhysicalDeviceSelector.ExtractMaxMsaaSamples(SampleCountFlags.Count1Bit | SampleCountFlags.Count2Bit | SampleCountFlags.Count4Bit));
        Assert.Equal(8, VulkanPhysicalDeviceSelector.ExtractMaxMsaaSamples(SampleCountFlags.Count1Bit | SampleCountFlags.Count4Bit | SampleCountFlags.Count8Bit));

        // Simulate discrete GPU with 256 MiB BAR heap + 8 GiB main VRAM heap + 32 GiB system RAM heap.
        PhysicalDeviceMemoryProperties memProps = default;
        memProps.MemoryHeapCount = 3;
        memProps.MemoryHeaps[0] = new MemoryHeap { Size = 256UL * 1024UL * 1024UL, Flags = MemoryHeapFlags.DeviceLocalBit };
        memProps.MemoryHeaps[1] = new MemoryHeap { Size = 8UL * GiB, Flags = MemoryHeapFlags.DeviceLocalBit };
        memProps.MemoryHeaps[2] = new MemoryHeap { Size = 32UL * GiB, Flags = MemoryHeapFlags.None };

        Assert.Equal(8UL * GiB, VulkanPhysicalDeviceSelector.ComputeDeviceLocalMemoryBytes(in memProps));
    }

    [Fact]
    public void HasHostWritableMainHeapRejectsSmallSeparateBarWindows()
    {
        const ulong mib = 1024UL * 1024UL;

        // 1. True UMA (single shared 8 GiB DeviceLocal heap used by both DeviceLocal and DeviceLocal|HostVisible).
        PhysicalDeviceMemoryProperties uma = default;
        uma.MemoryHeapCount = 1;
        uma.MemoryHeaps[0] = new MemoryHeap { Size = 8UL * GiB, Flags = MemoryHeapFlags.DeviceLocalBit };
        uma.MemoryTypeCount = 2;
        uma.MemoryTypes[0] = new MemoryType { HeapIndex = 0, PropertyFlags = MemoryPropertyFlags.DeviceLocalBit };
        uma.MemoryTypes[1] = new MemoryType
        {
            HeapIndex = 0,
            PropertyFlags = MemoryPropertyFlags.DeviceLocalBit | MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit
        };
        Assert.True(VulkanPhysicalDeviceSelector.HasHostWritableMainHeap(in uma));

        // 2. Discrete GPU with 8 GiB main VRAM + 256 MiB BAR window.
        PhysicalDeviceMemoryProperties discrete = default;
        discrete.MemoryHeapCount = 3;
        discrete.MemoryHeaps[0] = new MemoryHeap { Size = 8UL * GiB, Flags = MemoryHeapFlags.DeviceLocalBit };
        discrete.MemoryHeaps[1] = new MemoryHeap { Size = 32UL * GiB, Flags = MemoryHeapFlags.None };
        discrete.MemoryHeaps[2] = new MemoryHeap { Size = 256UL * mib, Flags = MemoryHeapFlags.DeviceLocalBit };
        discrete.MemoryTypeCount = 3;
        discrete.MemoryTypes[0] = new MemoryType { HeapIndex = 0, PropertyFlags = MemoryPropertyFlags.DeviceLocalBit };
        discrete.MemoryTypes[1] = new MemoryType { HeapIndex = 1, PropertyFlags = MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit };
        discrete.MemoryTypes[2] = new MemoryType
        {
            HeapIndex = 2,
            PropertyFlags = MemoryPropertyFlags.DeviceLocalBit | MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit
        };
        Assert.False(VulkanPhysicalDeviceSelector.HasHostWritableMainHeap(in discrete));

        // 3. Integrated AMD APU on WDDM: 256 MiB DeviceLocal carveout (heap 0) + 19 GiB RAM (heap 1) + 256 MiB separate BAR (heap 2).
        PhysicalDeviceMemoryProperties amdApu = default;
        amdApu.MemoryHeapCount = 3;
        amdApu.MemoryHeaps[0] = new MemoryHeap { Size = 256UL * mib, Flags = MemoryHeapFlags.DeviceLocalBit };
        amdApu.MemoryHeaps[1] = new MemoryHeap { Size = 19UL * GiB, Flags = MemoryHeapFlags.None };
        amdApu.MemoryHeaps[2] = new MemoryHeap { Size = 256UL * mib, Flags = MemoryHeapFlags.DeviceLocalBit };
        amdApu.MemoryTypeCount = 3;
        amdApu.MemoryTypes[0] = new MemoryType { HeapIndex = 0, PropertyFlags = MemoryPropertyFlags.DeviceLocalBit };
        amdApu.MemoryTypes[1] = new MemoryType { HeapIndex = 1, PropertyFlags = MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit };
        amdApu.MemoryTypes[2] = new MemoryType
        {
            HeapIndex = 2,
            PropertyFlags = MemoryPropertyFlags.DeviceLocalBit | MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit
        };
        Assert.False(VulkanPhysicalDeviceSelector.HasHostWritableMainHeap(in amdApu));
    }
}
