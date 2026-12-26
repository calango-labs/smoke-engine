using Smoke.Graphics.Abstractions;
using Smoke.Mathematics;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class GraphicsQualityTests
{
    private sealed class RecordingRenderSettings : IViewportRenderer
    {
        public GraphicsDeviceInfo? SelectedDevice { get; init; }
        public int DeviceQueries { get; private set; }
        public GraphicsDeviceInfo? GetSelectedDevice()
        {
            DeviceQueries++;
            return SelectedDevice;
        }
        public string DeviceName => "Recording";
        public uint Width => 1280;
        public uint Height => 720;
        public ulong PresentedFrameCount => 0;
        public string MeshName => "Recording";
        public bool FrustumCullingEnabled { get; set; }
        public bool GpuInstancingEnabled { get; set; }
        public bool ShadowsEnabled { get; set; }
        public int ShadowCascadeCount { get; set; }
        public int ShadowMapSize { get; set; } = 2048;
        public float ShadowDistance { get; set; }
        public float ShadowPenumbraDegrees { get; set; }
        public bool UseCoarseDistantTerrainShadows { get; set; }
        public int MsaaSampleCount { get; set; } = 1;
        public int ActiveMsaaSampleCount => MsaaSampleCount;
        public bool TemporalAntiAliasingEnabled { get; set; } = true;
        public bool PostProcessingEnabled { get; set; }
        public bool AmbientOcclusionEnabled { get; set; }
        public bool BloomEnabled { get; set; }
        public bool HdrEnabled { get; set; } = true;
        public bool SpecularLightingEnabled { get; set; } = true;
        public bool SkyIrradianceEnabled { get; set; }
        public bool ScreenSpaceReflectionsEnabled { get; set; }
        public bool SimplifyDistantTerrain { get; set; }
        public float UniversalDitherFadeMeters { get; set; }
        public bool CullUnexpandedGrassCards { get; set; }
        public float RenderScale { get; set; } = 1f;
        public ViewportSwell Swell { get; set; }
        public bool VSyncEnabled { get; set; } = true;
        public ViewportAtmosphere? Atmosphere { get; set; }
        public DirectionalLight Light { get; set; } = DirectionalLight.Default;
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
        public SkinnedBatchHandle AddSkinnedMeshBatch(SkinnedMeshData mesh, ReadOnlySpan<ViewportMeshInstance> poses, Vector3 boundsMin, Vector3 boundsMax,
            ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default) => default;
        public void SetSkinnedMeshPalettes(SkinnedBatchHandle batch, ReadOnlySpan<Matrix4x4> palettes) { }
        public void SetSkinnedMeshInstance(SkinnedBatchHandle batch, int index, ViewportMeshInstance instance) { }
        public bool RemoveSkinnedMeshBatch(SkinnedBatchHandle batch) => false;
        public void SetUIFontAtlases(MsdfFontAtlasSet atlases) { }
        public void SetUIDrawList(UIDrawList? drawList) { }
        public void RenderFrame(uint width, uint height) { }
        public void Dispose() { }
    }

    private sealed class QualityGame : Game
    {
        public bool ObservedShadowsBeforeOverride { get; private set; }
        public bool OverrideShadows { get; set; }

        public GraphicsQualityLevel? LoadPreset { get; init; }

        protected override void Load()
        {
            if (LoadPreset is { } preset)
                SetGraphicsQuality(preset);
        }

        protected override void Update(float deltaTime) { }

        protected override void ConfigureRenderer(IViewportRenderer renderer)
        {
            ObservedShadowsBeforeOverride = renderer.ShadowsEnabled;
            if (OverrideShadows)
                renderer.ShadowsEnabled = false;
        }
    }

    [Fact]
    public void PresetsAndValidationFollowExpectedRanges()
    {
        Assert.Equal(GraphicsQualityLevel.Low, GraphicsQualitySettings.Preset(GraphicsQualityLevel.Low).Shadows);
        Assert.Equal(0.75f, GraphicsQualitySettings.Preset(GraphicsQualityLevel.Low).RenderScale);
        Assert.Equal(0.9f, GraphicsQualitySettings.Preset(GraphicsQualityLevel.Medium).RenderScale);
        Assert.Equal(1.0f, GraphicsQualitySettings.Preset(GraphicsQualityLevel.High).RenderScale);
        Assert.Equal(1.0f, GraphicsQualitySettings.Preset(GraphicsQualityLevel.Ultra).RenderScale);

        Assert.Throws<ArgumentOutOfRangeException>(() => (new GraphicsQualitySettings { RenderScale = 0.4f }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new GraphicsQualitySettings { RenderScale = float.NaN }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new GraphicsQualitySettings { Water = (GraphicsQualityLevel)99 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new GraphicsQualityLock(GraphicsQualityLevel.High, GraphicsQualityLevel.Low));
    }

    [Fact]
    public void SuggestPresetUsesDiscreteFlag()
    {
        Assert.Equal(GraphicsQualityLevel.High, GraphicsQualitySettings.SuggestPreset(new GraphicsDeviceInfo("GPU", "1.3", IsDiscrete: true)));
        Assert.Equal(GraphicsQualityLevel.Medium, GraphicsQualitySettings.SuggestPreset(new GraphicsDeviceInfo("iGPU", "1.3", IsDiscrete: false)));
        Assert.Equal(GraphicsQualityLevel.Medium, GraphicsQualitySettings.SuggestPreset(null));
    }

    [Fact]
    public void ProfileAppliesLocksCustomMappersAndPreservesApplyOrder()
    {
        var profile = new GraphicsQualityProfile();
        profile.Lock(GraphicsQualityGroup.Water, minimum: GraphicsQualityLevel.High);
        profile.Lock(GraphicsQualityGroup.Shadows, maximum: GraphicsQualityLevel.Medium);

        var customWaterLevel = (GraphicsQualityLevel)255;
        profile.Map(GraphicsQualityGroup.Water, (level, settings) =>
        {
            customWaterLevel = level;
            settings.ScreenSpaceReflectionsEnabled = level >= GraphicsQualityLevel.High;
        });

        var renderer = new RecordingRenderSettings();
        var applied = profile.Apply(renderer, GraphicsQualitySettings.Preset(GraphicsQualityLevel.Low) with { Shadows = GraphicsQualityLevel.Ultra });

        Assert.Equal(GraphicsQualityLevel.High, applied.Water);
        Assert.Equal(GraphicsQualityLevel.High, customWaterLevel);
        Assert.True(renderer.ScreenSpaceReflectionsEnabled);
        Assert.Equal(GraphicsQualityLevel.Medium, applied.Shadows);
        Assert.Equal(1024, renderer.ShadowMapSize);
        Assert.False(renderer.HdrEnabled);
        Assert.Equal(0.75f, renderer.RenderScale);

        profile.ClearMap(GraphicsQualityGroup.Water);
        applied = profile.Apply(renderer, GraphicsQualityLevel.Ultra);
        Assert.Equal(GraphicsQualityLevel.Medium, applied.Shadows);
        Assert.Equal(GraphicsQualityLevel.Ultra, applied.Water);
        Assert.True(renderer.Swell.Refraction);
        Assert.True(renderer.HdrEnabled);
        Assert.Equal(4, renderer.MsaaSampleCount);
    }

    [Theory]
    [InlineData(true, GraphicsQualityLevel.High)]
    [InlineData(false, GraphicsQualityLevel.Medium)]
    public void AutoDetectUsesSelectedAdapter(bool discrete, GraphicsQualityLevel expected)
    {
        var options = new GameOptions();
        options.Graphics.DefaultPreset = GraphicsQualityLevel.Low;
        options.Graphics.AutoDetectPreset = true;
        var game = new QualityGame();
        using var window = new GameWindow(game, options);
        var renderer = new RecordingRenderSettings { SelectedDevice = new("GPU", "1.3", discrete) };
        window.Initialize(renderer);
        Assert.Equal(1, renderer.DeviceQueries);
        Assert.Equal(0UL, renderer.PresentedFrameCount);
        Assert.Equal(expected, game.GraphicsQuality.Shadows);
    }

    [Fact]
    public async Task LoadRequestAppliesBeforeRendererConfiguration()
    {
        var game = new QualityGame { LoadPreset = GraphicsQualityLevel.Low };
        await using var window = await GameWindow.CreateAsync(game, cancellationToken: TestContext.Current.CancellationToken);
        window.Initialize(new RecordingRenderSettings());
        Assert.False(game.ObservedShadowsBeforeOverride);
        Assert.Equal(GraphicsQualityLevel.Low, game.GraphicsQuality.Shadows);
    }

    [Fact]
    public void GameOptionsAppliesQualityBeforeConfigureRendererAndQueuesRuntimeChanges()
    {
        var options = new GameOptions();
        options.Graphics.DefaultPreset = GraphicsQualityLevel.High;
        options.Graphics.Lock(GraphicsQualityGroup.Water, minimum: GraphicsQualityLevel.High);
        var game = new QualityGame { OverrideShadows = true };
        using var window = new GameWindow(game, options);

        // Mutating options after constructing GameWindow must not affect the running game.
        options.Graphics.DefaultPreset = GraphicsQualityLevel.Low;
        options.Graphics.Lock(GraphicsQualityGroup.Water, GraphicsQualityLevel.Low);

        var renderer = new RecordingRenderSettings();
        window.Initialize(renderer);

        Assert.Equal(0, renderer.DeviceQueries);
        Assert.True(game.ObservedShadowsBeforeOverride);
        Assert.False(renderer.ShadowsEnabled);
        Assert.Equal(GraphicsQualityLevel.High, game.GraphicsQuality.Water);
        Assert.True(renderer.Swell.Refraction);

        game.SetGraphicsQuality(GraphicsQualityLevel.Low);
        // Deferred until renderer frame.
        Assert.Equal(GraphicsQualityLevel.High, game.GraphicsQuality.Shadows);

        window.Update(renderer, drawable: true);
        Assert.Equal(GraphicsQualityLevel.Low, game.GraphicsQuality.Shadows);
        // Water lock from frozen options still clamps Low -> High.
        Assert.Equal(GraphicsQualityLevel.High, game.GraphicsQuality.Water);
        Assert.True(renderer.Swell.Refraction);
    }
}
